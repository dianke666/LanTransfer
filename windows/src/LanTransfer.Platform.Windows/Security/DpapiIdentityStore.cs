using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using LanTransfer.Domain;
using LanTransfer.Engine.Ports;
using LanTransfer.Protocol;

namespace LanTransfer.Platform.Windows.Security;

/// <summary>
/// Windows DPAPI 身份存储（设计 C5.3、C7.1、M4）：
/// <c>identity.bin</c> 格式：<c>version:u8(1) ‖ device_id[16] ‖ public_key[32] ‖ DPAPI(CurrentUser, private_key[32])</c>。
/// 显示名称存放在 JsonSettingsStore 中，身份损坏重置时自动保留名称与可信设备列表（4.6）。
/// 只有文件格式错误或 DPAPI 明确报告数据无效时才视为损坏并重置（先把原文件备份为 <c>identity.bin.bak</c>）；
/// 文件被占用、无权访问等暂时性错误返回 <see cref="IdentityLoad.SaveFailed"/>（Corrupted = false），界面显示错误与“重试”（D4）。
/// </summary>
public sealed class DpapiIdentityStore : IIdentityStore
{
    private const byte FormatVersion = 1;
    private const int HeaderSize = 1 + 16 + 32;

    private readonly string _identityPath;
    private readonly Settings.JsonSettingsStore _settings;
    private readonly IRng _rng;
    private readonly Lock _gate = new();
    private DeviceIdentity? _cached;

    public DpapiIdentityStore(string identityPath, Settings.JsonSettingsStore settings, IRng rng)
    {
        _identityPath = identityPath;
        _settings = settings;
        _rng = rng;
    }

    public IdentityLoad LoadOrCreate()
    {
        lock (_gate)
        {
            var name = EnsureDisplayName();
            if (_cached is not null)
            {
                return new IdentityLoad.Loaded(new DeviceIdentity(_cached.DeviceId, _cached.KeyPair, name));
            }

            var existed = File.Exists(_identityPath);
            if (existed)
            {
                switch (ReadIdentity(_identityPath, name))
                {
                    case ReadOutcome.Ok ok:
                        _cached = ok.Identity;
                        return new IdentityLoad.Loaded(ok.Identity);
                    case ReadOutcome.Transient t:
                        // 暂时无法读取：保留原文件，不生成新身份
                        return new IdentityLoad.SaveFailed(t.Detail, Corrupted: false);
                }

                // 确认损坏：覆盖前保留一份备份（覆盖上一次的备份）
                try
                {
                    File.Copy(_identityPath, BackupPath(_identityPath), overwrite: true);
                }
                catch (Exception ex)
                {
                    return new IdentityLoad.SaveFailed(ex.Message, Corrupted: true);
                }
            }

            // 首次创建或损坏重置
            var id = new DeviceId(Bytes16.Of(_rng.NextBytes(16)));
            var keyPair = X25519KeyPair.FromPrivateKey(_rng.NextBytes(32));
            var created = new DeviceIdentity(id, keyPair, name);
            var err = TrySaveIdentity(_identityPath, created);
            if (err is not null)
            {
                return new IdentityLoad.SaveFailed(err, existed);
            }

            _cached = created;
            return existed ? new IdentityLoad.ResetCorrupted(created) : new IdentityLoad.Created(created);
        }
    }

    public string DisplayName()
    {
        lock (_gate)
        {
            return EnsureDisplayName();
        }
    }

    public StoreResult SetDisplayName(string name)
    {
        lock (_gate)
        {
            var r = _settings.SetDisplayName(name);
            if (r is StoreResult.Ok && _cached is not null)
            {
                _cached = new DeviceIdentity(_cached.DeviceId, _cached.KeyPair, name);
            }

            return r;
        }
    }

    private string EnsureDisplayName()
    {
        if (_settings.GetDisplayName() is { Length: > 0 } saved)
        {
            return saved;
        }

        var host = GetPhysicalDnsHostname() ?? Environment.MachineName;
        var def = DisplayNameRules.DefaultName(host, DeviceType.Windows);
        _settings.SetDisplayName(def);
        return def;
    }

    /// <summary>损坏身份文件的备份路径。</summary>
    internal static string BackupPath(string identityPath) => identityPath + ".bak";

    private static ReadOutcome ReadIdentity(string path, string displayName)
    {
        byte[] data;
        try
        {
            // 被杀毒或备份软件短暂占用时稍等重试
            data = Settings.JsonSettingsStore.ReadAllBytesWithRetry(path);
        }
        catch (Exception ex)
        {
            // 共享冲突、文件被锁定、无权访问等：不是数据损坏，不能生成新身份覆盖原密钥（否则全部配对失效）
            return new ReadOutcome.Transient(ex.Message);
        }

        if (data.Length <= HeaderSize || data[0] != FormatVersion)
        {
            return ReadOutcome.Corrupt.Instance;
        }

        byte[] privKey;
        try
        {
            privKey = ProtectedData.Unprotect(data[HeaderSize..], optionalEntropy: null, DataProtectionScope.CurrentUser);
        }
        catch (CryptographicException ex) when (IsInvalidDataError(ex.HResult))
        {
            return ReadOutcome.Corrupt.Instance;
        }
        catch (Exception ex)
        {
            // 其他 DPAPI 失败（例如用户配置文件暂未加载）按暂时性错误处理
            return new ReadOutcome.Transient(ex.Message);
        }

        if (privKey.Length != 32)
        {
            return ReadOutcome.Corrupt.Instance;
        }

        try
        {
            var kp = X25519KeyPair.FromPrivateKey(privKey);
            if (!kp.PublicKey.Span.SequenceEqual(data.AsSpan(17, 32)))
            {
                return ReadOutcome.Corrupt.Instance;
            }

            var devId = new DeviceId(Bytes16.Of(data.AsSpan(1, 16)));
            return new ReadOutcome.Ok(new DeviceIdentity(devId, kp, displayName));
        }
        catch
        {
            return ReadOutcome.Corrupt.Instance;
        }
    }

    /// <summary>
    /// DPAPI 明确表示数据本身无法解密的错误码：ERROR_INVALID_DATA（13）与 NTE_BAD_DATA。
    /// NTE_BAD_KEY_STATE（0x8009000B）不在其中：域账户在域控制器不可达、漫游配置文件尚未同步时主密钥会暂时无法解密，
    /// 之后可以恢复，按暂时性错误处理（D4），由用户重试。
    /// </summary>
    internal static bool IsInvalidDataError(int hresult) =>
        hresult is 13 or unchecked((int)0x8007000D) or unchecked((int)0x80090005);

    private static string? TrySaveIdentity(string path, DeviceIdentity identity)
    {
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var protectedPriv = ProtectedData.Protect(identity.KeyPair.PrivateKeyBytes(), optionalEntropy: null, DataProtectionScope.CurrentUser);
            var buf = new byte[HeaderSize + protectedPriv.Length];
            buf[0] = FormatVersion;
            identity.DeviceId.Value.ToArray().CopyTo(buf.AsSpan(1, 16));
            identity.KeyPair.PublicKey.Span.CopyTo(buf.AsSpan(17, 32));
            protectedPriv.CopyTo(buf, HeaderSize);

            var tmp = path + ".tmp";
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.Write(buf, 0, buf.Length);
                fs.Flush(true);
            }

            if (File.Exists(path))
            {
                File.Replace(tmp, path, destinationBackupFileName: null);
            }
            else
            {
                File.Move(tmp, path);
            }

            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    private static string? GetPhysicalDnsHostname()
    {
        var sb = new StringBuilder(128);
        var len = sb.Capacity;
        return GetComputerNameExW(4 /* ComputerNamePhysicalDnsHostname */, sb, ref len) && len > 0
            ? sb.ToString()
            : null;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetComputerNameExW(int nameType, StringBuilder lpBuffer, ref int nSize);

    /// <summary>读取 identity.bin 的结果：成功、确认损坏、暂时无法读取。</summary>
    private abstract record ReadOutcome
    {
        private ReadOutcome()
        {
        }

        public sealed record Ok(DeviceIdentity Identity) : ReadOutcome;

        public sealed record Corrupt : ReadOutcome
        {
            public static Corrupt Instance { get; } = new();
        }

        public sealed record Transient(string Detail) : ReadOutcome;
    }
}
