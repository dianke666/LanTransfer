using System.Globalization;
using System.Text;

namespace LanTransfer.Platform.Windows.SystemServices;

/// <summary>
/// 追加写入的诊断日志（默认 <c>%LOCALAPPDATA%\LanTransfer\logs\app.log</c>），记录未处理异常等。
/// 文件超过 <see cref="MaxBytes"/> 时改名为 <c>app.log.1</c>（覆盖上一份）后重新开始，最多占用约两倍上限的空间。
/// 写日志本身的任何失败都被忽略，不能影响调用方。日志不记录文字消息正文。
/// </summary>
public sealed class RollingFileLog
{
    public const long DefaultMaxBytes = 1024 * 1024;

    private readonly Lock _gate = new();

    public RollingFileLog(string path, long maxBytes = DefaultMaxBytes)
    {
        FilePath = Path.GetFullPath(path);
        MaxBytes = Math.Max(maxBytes, 1024);
    }

    public string FilePath { get; }

    public long MaxBytes { get; }

    /// <summary>默认位置的应用日志。</summary>
    public static RollingFileLog CreateDefault() =>
        new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LanTransfer", "logs", "app.log"));

    public void Write(string category, string message, Exception? error = null)
    {
        var sb = new StringBuilder();
        sb.Append(DateTimeOffset.Now.ToString("yyyy-MM-dd'T'HH:mm:ss.fffzzz", CultureInfo.InvariantCulture))
            .Append(" [").Append(category).Append("] ").Append(message);
        if (error is not null)
        {
            sb.Append('\n').Append(error);
        }

        sb.Append('\n');
        var bytes = Encoding.UTF8.GetBytes(sb.ToString());

        lock (_gate)
        {
            try
            {
                var dir = Path.GetDirectoryName(FilePath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                var info = new FileInfo(FilePath);
                if (info.Exists && info.Length + bytes.Length > MaxBytes)
                {
                    File.Move(FilePath, FilePath + ".1", overwrite: true);
                }

                using var fs = new FileStream(FilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                fs.Write(bytes, 0, bytes.Length);
            }
            catch
            {
                // 日志写入失败不影响程序运行
            }
        }
    }
}
