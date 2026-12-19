using System.Security;
using System.Text;
using LanTransfer.Domain;
using LanTransfer.Engine;
using LanTransfer.Engine.Ports;
using LanTransfer.Protocol;
using Microsoft.Windows.AppLifecycle;
using Microsoft.Windows.AppNotifications;

namespace LanTransfer.Platform.Windows.SystemServices;

/// <summary>通知按钮或主体被点击时的激活回调载荷（设计 C7.2）。</summary>
public sealed record NotificationAction(string Kind, string? PeerHex, string? IdHex, int? FileIndex);

/// <summary>
/// 通知平台接口（RC-1）：生产环境为 <see cref="AppNotificationPlatform"/>，测试中替换为可控实现。
/// </summary>
internal interface INotificationPlatform
{
    /// <summary>订阅点击回调并注册激活；失败时抛出异常。</summary>
    void Register(string displayName, Action<string> onInvoked);

    void Unregister();

    bool IsEnabled();

    void Show(string xml, string tag, string group);

    void Remove(string tag, string group);

    /// <summary>本进程由点击通知启动时的通知参数，否则为 null。</summary>
    string? LaunchArgument();
}

/// <summary>Windows App SDK 的 <see cref="AppNotificationManager"/>。</summary>
internal sealed class AppNotificationPlatform : INotificationPlatform
{
    private Action<string>? _onInvoked;

    public void Register(string displayName, Action<string> onInvoked)
    {
        _onInvoked = onInvoked;
        AppNotificationManager.Default.NotificationInvoked += OnInvoked;
        AppNotificationManager.Default.Register(displayName, null);
    }

    public void Unregister()
    {
        AppNotificationManager.Default.NotificationInvoked -= OnInvoked;
        AppNotificationManager.Default.Unregister();
    }

    public bool IsEnabled() => AppNotificationManager.Default.Setting == AppNotificationSetting.Enabled;

    public void Show(string xml, string tag, string group) =>
        AppNotificationManager.Default.Show(new AppNotification(xml) { Tag = tag, Group = group });

    public void Remove(string tag, string group) =>
        _ = AppNotificationManager.Default.RemoveByTagAndGroupAsync(tag, group);

    public string? LaunchArgument()
    {
        var args = AppInstance.GetCurrent().GetActivatedEventArgs();
        return args.Kind == ExtendedActivationKind.AppNotification && args.Data is AppNotificationActivatedEventArgs n ? n.Argument : null;
    }

    private void OnInvoked(AppNotificationManager sender, AppNotificationActivatedEventArgs args) => _onInvoked?.Invoke(args.Argument);
}

/// <summary>
/// Windows App SDK 系统通知适配（设计 C7.2、需求 21.6–21.11）：
/// 非打包自包含运行，在注册前订阅 NotificationInvoked，退出时仅调用 Unregister() 保留通知中心交互。
/// RC-1：注册激活失败（例如依赖库缺少资源文件）只影响点击回调，通知照常显示并写入日志；显示本身失败时停止尝试，
/// 并把“通知已开启”置为 false，界面显示通知未开启的横幅。
/// </summary>
public sealed class AppNotificationNotifier : INotifier, IDisposable
{
    private readonly ObservableState<bool> _enabled = new(true);
    private readonly Action<NotificationAction> _onAction;
    private readonly Func<string, string> _statusText;
    private readonly INotificationPlatform _platform;
    private readonly RollingFileLog? _log;
    private bool _registered;
    private volatile bool _usable = true;
    private NotificationAction? _launchAction;

    /// <param name="statusText">异常通知的状态代码（READ_FAILED、INTERRUPTED:PEER_UNRESPONSIVE 等）转为界面文字（AU-D15）。</param>
    /// <param name="log">注册或显示失败时写入的诊断日志（RC-1）。</param>
    public AppNotificationNotifier(Action<NotificationAction> onAction, Func<string, string>? statusText = null, RollingFileLog? log = null)
        : this(new AppNotificationPlatform(), onAction, statusText, log)
    {
    }

    internal AppNotificationNotifier(INotificationPlatform platform, Action<NotificationAction> onAction, Func<string, string>? statusText, RollingFileLog? log)
    {
        _platform = platform;
        _onAction = onAction;
        _statusText = statusText ?? (s => s);
        _log = log;
        TryRegister();
    }

    public IObservableState<bool> Enabled => _enabled;

    /// <summary>
    /// 本进程由点击通知启动时的操作，只取一次（AU-D9）。程序未运行时点击通知，系统启动新进程并把参数放在
    /// 启动激活参数中，不触发 NotificationInvoked；调用方在引擎启动后取出并处理（“复制”需要引擎中的原文）。
    /// </summary>
    public NotificationAction? TakeLaunchAction()
    {
        var a = _launchAction;
        _launchAction = null;
        return a;
    }

    public void RefreshEnabled()
    {
        if (!_usable)
        {
            return;
        }

        try
        {
            _enabled.Value = _platform.IsEnabled();
        }
        catch
        {
        }
    }

    public void Text(NotifyKey key, string peerName, string preview)
    {
        if (key is not NotifyKey.Text tk)
        {
            return;
        }

        var xml = $"""
            <toast launch="action=open_peer&amp;peer={tk.Peer.Value.ToHex()}">
              <visual>
                <binding template="ToastGeneric">
                  <text>来自“{Esc(peerName)}”的新文字</text>
                  <text>{Esc(preview)}</text>
                </binding>
              </visual>
              <actions>
                <action content="复制" arguments="action=copy_text&amp;peer={tk.Peer.Value.ToHex()}&amp;id={tk.MessageId.Value.ToHex()}" activationType="foreground"/>
              </actions>
            </toast>
            """;
        ShowToast(xml, key);
    }

    public void FileCompleted(NotifyKey key, string peerName, string fileName, StoredFileRef file)
    {
        var (tidHex, idx) = key is NotifyKey.File fk ? (fk.TransferId.Value.ToHex(), fk.Index) : (string.Empty, 0);
        var xml = $"""
            <toast launch="action=open_history">
              <visual>
                <binding template="ToastGeneric">
                  <text>已接收来自“{Esc(peerName)}”的文件</text>
                  <text>{Esc(FileNameSanitizer.DisplayName(fileName))}</text>
                </binding>
              </visual>
              <actions>
                <action content="打开文件" arguments="action=open_file&amp;id={tidHex}&amp;idx={idx}" activationType="foreground"/>
                <action content="打开所在位置" arguments="action=reveal_file&amp;id={tidHex}&amp;idx={idx}" activationType="foreground"/>
              </actions>
            </toast>
            """;
        ShowToast(xml, key);
    }

    public void Request(NotifyKey key, string peerName, RequestKind kind, int? fileCount)
    {
        var (title, body, launch) = kind == RequestKind.Pairing
            ? ("收到配对请求", $"“{peerName}”请求与本机配对，点击查看", $"action=pair_req&amp;peer={(key is NotifyKey.PairingRequest pr ? pr.Peer.Value.ToHex() : string.Empty)}")
            : ("收到文件传输请求", $"“{peerName}”想发送 {fileCount ?? 1} 个文件，点击确认", $"action=file_req&amp;id={(key is NotifyKey.Transfer tr ? tr.TransferId.Value.ToHex() : string.Empty)}");

        var xml = $"""
            <toast launch="{launch}">
              <visual>
                <binding template="ToastGeneric">
                  <text>{Esc(title)}</text>
                  <text>{Esc(body)}</text>
                </binding>
              </visual>
            </toast>
            """;
        ShowToast(xml, key);
    }

    public void Problem(NotifyKey key, DeviceId peer, string peerName, string? fileName, string status)
    {
        // 正文显示状态的中文说明，点击后打开与对方的会话（21.10，AU-D15）
        var text = _statusText(status);
        var body = string.IsNullOrEmpty(fileName) ? text : $"{FileNameSanitizer.DisplayName(fileName)}：{text}";
        var xml = $"""
            <toast launch="action=open_peer&amp;peer={peer.Value.ToHex()}">
              <visual>
                <binding template="ToastGeneric">
                  <text>传输异常（{Esc(peerName)}）</text>
                  <text>{Esc(body)}</text>
                </binding>
              </visual>
            </toast>
            """;
        ShowToast(xml, key);
    }

    public void Progress(TransferId task, string peerName, string fileName, int percent)
    {
        // Android 前台服务专用；Windows 端不在通知中心刷屏（C5.4）
    }

    public void Cancel(NotifyKey key)
    {
        if (!_usable)
        {
            return;
        }

        try
        {
            var (tag, group) = TagGroupOf(key);
            _platform.Remove(tag, group);
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        if (!_registered)
        {
            return;
        }

        try
        {
            _platform.Unregister();
        }
        catch
        {
        }

        _registered = false;
    }

    private void TryRegister()
    {
        try
        {
            _platform.Register("局域网传输", OnInvoked);
            _registered = true;
            CaptureLaunchAction();
        }
        catch (Exception e)
        {
            // 只影响点击通知后的回调，通知本身仍可显示（RC-1）
            _registered = false;
            _log?.Write("notify", "注册通知激活失败，点击通知不会回到程序", e);
        }

        RefreshEnabled();
    }

    /// <summary>Windows App SDK 的做法：Register 之后读取启动激活参数，类型为通知激活时记下其中的操作。</summary>
    private void CaptureLaunchAction()
    {
        try
        {
            if (_platform.LaunchArgument() is { } argument)
            {
                _launchAction = ActionOf(argument);
            }
        }
        catch
        {
        }
    }

    private void OnInvoked(string argument)
    {
        try
        {
            if (ActionOf(argument) is { } action)
            {
                _onAction(action);
            }
        }
        catch
        {
        }
    }

    /// <summary>通知参数（action=…&amp;peer=…&amp;id=…&amp;idx=…）转为操作；没有 action 时返回 null。</summary>
    internal static NotificationAction? ActionOf(string argument)
    {
        var map = ParseArgs(argument);
        if (!map.TryGetValue("action", out var kind))
        {
            return null;
        }

        map.TryGetValue("peer", out var peer);
        map.TryGetValue("id", out var id);
        int? idx = map.TryGetValue("idx", out var idxStr) && int.TryParse(idxStr, out var i) ? i : null;
        return new NotificationAction(kind, peer, id, idx);
    }

    private void ShowToast(string xml, NotifyKey key)
    {
        if (!_usable)
        {
            return;
        }

        try
        {
            var (tag, group) = TagGroupOf(key);
            _platform.Show(xml, tag, group);
        }
        catch (Exception e)
        {
            // 系统通知不可用：不再尝试，界面显示通知未开启的横幅（RC-1）
            _usable = false;
            _enabled.Value = false;
            _log?.Write("notify", "显示系统通知失败，之后不再显示通知", e);
        }
    }

    private static (string Tag, string Group) TagGroupOf(NotifyKey key) => key switch
    {
        NotifyKey.Text t => (t.MessageId.Value.ToHex()[..16], "text"),
        NotifyKey.PairingRequest p => (p.Peer.Value.ToHex()[..16], "pair"),
        NotifyKey.Transfer tr => (tr.TransferId.Value.ToHex()[..16], "xfer"),
        NotifyKey.File f => ($"{f.TransferId.Value.ToHex()[..12]}_{f.Index}", "file"),
        _ => ("default", "general"),
    };

    private static Dictionary<string, string> ParseArgs(string raw)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in raw.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            if (eq > 0)
            {
                d[part[..eq]] = Uri.UnescapeDataString(part[(eq + 1)..]);
            }
        }

        return d;
    }

    private static string Esc(string s) => SecurityElement.Escape(XmlSafe(s)) ?? string.Empty;

    /// <summary>
    /// 去掉 XML 1.0 不允许的字符（AU-D8）：控制字符（制表、换行、回车除外）、孤立代理项、U+FFFE、U+FFFF。
    /// 通知内容是 XML，含这些字符时解析失败，通知会被静默丢弃。
    /// </summary>
    internal static string XmlSafe(string s)
    {
        StringBuilder? sb = null;
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
            {
                sb?.Append(c).Append(s[i + 1]);
                i++;
                continue;
            }

            var ok = c is '\t' or '\n' or '\r' || (c >= 0x20 && !char.IsSurrogate(c) && c != '\uFFFE' && c != '\uFFFF');
            if (!ok)
            {
                sb ??= new StringBuilder(s, 0, i, s.Length);
                continue;
            }

            sb?.Append(c);
        }

        return sb?.ToString() ?? s;
    }
}
