using System.Text.Encodings.Web;
using System.Text.Json;
using LanTransfer.Domain;
using LanTransfer.Engine;
using LanTransfer.Engine.Ports;

namespace LanTransfer.Platform.Windows.Settings;

/// <summary>界面主题模式（支持浅色 / 深色 / 跟随系统）。</summary>
public enum ThemeMode
{
    System,
    Light,
    Dark,
}

/// <summary>
/// Windows JSON 设置存储（设计 C7.1、M5）：原子替换 settings.json，未知键忽略，非法值回退默认。
/// 同时持久化设备显示名称（M5 display_name）与界面主题模式（theme_mode）。
/// </summary>
public sealed class JsonSettingsStore : ISettingsStore
{
    // 中文等非 ASCII 字符按 UTF-8 原样写出（默认会转义成 \uXXXX，用户打开文件时看起来像乱码）；
    // 文件只在本机读写、不嵌入 HTML，放宽转义没有注入风险
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly string _path;
    private readonly Lock _gate = new();
    private readonly ObservableState<Domain.Settings> _changes;
    private readonly ObservableState<ThemeMode> _themeMode;
    private string? _displayName;

    // 启动时 settings.json 存在但暂时读不出（被占用、无权限）：本次运行使用默认值，但不写文件，避免用默认值覆盖用户的设置
    private readonly string? _readError;

    public JsonSettingsStore(string settingsPath)
    {
        _path = settingsPath;
        var (settings, name, theme, readError) = LoadFromDisk(settingsPath);
        _readError = readError;
        _displayName = name;
        _changes = new ObservableState<Domain.Settings>(settings);
        _themeMode = new ObservableState<ThemeMode>(theme);
    }

    public IObservableState<Domain.Settings> Changes => _changes;

    public IObservableState<ThemeMode> Theme => _themeMode;

    public Domain.Settings Current() => _changes.Value;

    public StoreResult Update(Func<Domain.Settings, Domain.Settings> transform)
    {
        lock (_gate)
        {
            var next = transform(_changes.Value);
            var err = SaveToDisk(next, _displayName, _themeMode.Value);
            if (err is not null)
            {
                return new StoreResult.Failed(err);
            }

            _changes.Value = next;
            return new StoreResult.Ok();
        }
    }

    public string? GetDisplayName()
    {
        lock (_gate)
        {
            return _displayName;
        }
    }

    public StoreResult SetDisplayName(string name)
    {
        lock (_gate)
        {
            var err = SaveToDisk(_changes.Value, name, _themeMode.Value);
            if (err is not null)
            {
                return new StoreResult.Failed(err);
            }

            _displayName = name;
            return new StoreResult.Ok();
        }
    }

    public StoreResult SetTheme(ThemeMode mode)
    {
        lock (_gate)
        {
            var err = SaveToDisk(_changes.Value, _displayName, mode);
            if (err is not null)
            {
                return new StoreResult.Failed(err);
            }

            _themeMode.Value = mode;
            return new StoreResult.Ok();
        }
    }

    /// <summary>读取设置；ReadError 非空表示文件存在但读不出（此时其余各项为默认值）。内容不是合法 JSON 时按默认值处理，之后可以覆盖。</summary>
    private static (Domain.Settings Settings, string? DisplayName, ThemeMode Theme, string? ReadError) LoadFromDisk(string path)
    {
        var def = new Domain.Settings();
        if (!File.Exists(path))
        {
            return (def, null, ThemeMode.System, null);
        }

        byte[] bytes;
        try
        {
            bytes = ReadAllBytesWithRetry(path);
        }
        catch (Exception ex)
        {
            return (def, null, ThemeMode.System, ex.Message);
        }

        try
        {
            using var doc = JsonDocument.Parse(bytes);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return (def, null, ThemeMode.System, null);
            }

            var root = doc.RootElement;
            DirRef dir = DirRef.Default.Instance;
            if (root.TryGetProperty("receive_directory", out var rdProp) && rdProp.ValueKind == JsonValueKind.String)
            {
                dir = DirRef.Parse(rdProp.GetString() ?? "default") ?? DirRef.Default.Instance;
            }

            var autoCopy = root.TryGetProperty("auto_copy", out var acProp) && acProp.ValueKind == JsonValueKind.True;
            var name = root.TryGetProperty("display_name", out var dnProp) && dnProp.ValueKind == JsonValueKind.String
                ? dnProp.GetString()
                : null;
            if (name is not null && DisplayNameRules.ValidateUserInput(name) is not NameCheck.Ok)
            {
                name = null;
            }

            var theme = ThemeMode.System;
            if (root.TryGetProperty("theme_mode", out var tmProp) && tmProp.ValueKind == JsonValueKind.String &&
                Enum.TryParse<ThemeMode>(tmProp.GetString(), ignoreCase: true, out var parsedTheme))
            {
                theme = parsedTheme;
            }

            return (new Domain.Settings(dir, autoCopy, BackgroundReceive: false), name, theme, null);
        }
        catch
        {
            return (def, null, ThemeMode.System, null);
        }
    }

    /// <summary>读取整个文件；被占用、无权限等 I/O 错误时短暂等待后重试，仍失败则抛出最后一次的异常。</summary>
    internal static byte[] ReadAllBytesWithRetry(string path)
    {
        const int attempts = 3;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return File.ReadAllBytes(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && ex is not FileNotFoundException and not DirectoryNotFoundException && attempt < attempts)
            {
                Thread.Sleep(100);
            }
        }
    }

    private string? SaveToDisk(Domain.Settings s, string? displayName, ThemeMode theme)
    {
        if (_readError is { } readError)
        {
            return $"settings file could not be read at startup: {readError}";
        }

        try
        {
            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var payload = new Dictionary<string, object?>
            {
                ["display_name"] = displayName,
                ["receive_directory"] = s.ReceiveDirectory.Serialize(),
                ["auto_copy"] = s.AutoCopy,
                ["theme_mode"] = theme.ToString().ToLowerInvariant(),
            };
            var json = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOpts);
            var tmp = _path + ".tmp";
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.Write(json, 0, json.Length);
                fs.Flush(true);
            }

            if (File.Exists(_path))
            {
                File.Replace(tmp, _path, destinationBackupFileName: null);
            }
            else
            {
                File.Move(tmp, _path);
            }

            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }
}
