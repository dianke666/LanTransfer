using System.Security.Cryptography;
using LanTransfer.Domain;
using LanTransfer.Engine;
using LanTransfer.Engine.Ports;
using LanTransfer.Protocol;

namespace LanTransfer.PeerCli;

// 系统服务端口的命令行实现：剪贴板只在内存中，通知只写日志，应用始终在前台。

internal sealed class SecureRng : IRng
{
    public static SecureRng Instance { get; } = new();

    public byte[] NextBytes(int n) => RandomNumberGenerator.GetBytes(n);
}

internal sealed class MemoryClipboard : IClipboard
{
    private volatile string? _content;

    public Task<ClipRead> ReadTextAsync(CancellationToken ct = default) =>
        Task.FromResult<ClipRead>(_content is { } s ? new ClipRead.Text(s) : new ClipRead.NoText());

    public Task<ClipWrite> WriteTextAsync(string s, CancellationToken ct = default)
    {
        _content = s;
        return Task.FromResult<ClipWrite>(new ClipWrite.Ok());
    }
}

internal sealed class LoggingNotifier(Action<string> log) : INotifier
{
    private readonly ObservableState<bool> _enabled = new(true);

    public IObservableState<bool> Enabled => _enabled;

    public void Text(NotifyKey key, string peerName, string preview) => log($"notify text {key}");

    public void FileCompleted(NotifyKey key, string peerName, string fileName, StoredFileRef file) => log($"notify file completed {key}");

    public void Request(NotifyKey key, string peerName, RequestKind kind, int? fileCount) => log($"notify request {kind} {key}");

    public void Problem(NotifyKey key, DeviceId peer, string peerName, string? fileName, string status) => log($"notify problem {key} status={status}");

    public void Progress(TransferId task, string peerName, string fileName, int percent)
    {
    }

    public void Cancel(NotifyKey key)
    {
    }
}

internal sealed class ForegroundLifecycle : IAppLifecycle
{
    private readonly ObservableState<bool> _background = new(false);

    public IObservableState<bool> Background => _background;
}
