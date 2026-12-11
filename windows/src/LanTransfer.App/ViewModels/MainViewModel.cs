using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LanTransfer.App.Services;
using LanTransfer.App.Themes;
using LanTransfer.Domain;
using LanTransfer.Engine;
using LanTransfer.Engine.Ports;
using LanTransfer.Platform.Windows.SystemServices;
using LanTransfer.Protocol;
using AppThemeMode = LanTransfer.Platform.Windows.Settings.ThemeMode;

namespace LanTransfer.App.ViewModels;

/// <summary>主窗口 ViewModel（设计 C8.2）：左侧设备列表、本机地址卡片、横幅提示、页面路由与全局事件转发。</summary>
public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly AppController _app;
    private readonly DispatcherTimer _toastTimer;
    private readonly List<IDisposable> _subs = [];
    private readonly CoalescingDispatcher<object> _deviceListUpdates;
    private EngineServices? _boundServices;
    private string? _lastToastKey;

    // 已信任设备列表缓存：只在信任数据变化时于后台线程重新读取，设备列表重建时不再访问 SQLite
    private IReadOnlyList<TrustedDevice> _trusted;
    private int _trustedVersion;

    public MainViewModel(
        AppController app,
        Func<string, Task<bool>> confirmSendAsTxt,
        Func<Task<bool>> confirmReplaceSurrogate,
        Func<HistoryItemVm, bool, Task<DeleteFileChoice>> confirmDeleteFile,
        Func<int, Task<bool>> confirmClearAll,
        Func<string, Task<bool>> confirmUnpair,
        Func<string, Task<bool>> confirmDeleteConversation,
        Action<OpenFailure, DeviceId?> handleOpenFailure,
        Action<LocateResult, StoredFileRef?, DirRef?> handleLocateResult)
    {
        _app = app;
        _confirmSendAsTxt = confirmSendAsTxt;
        _confirmReplaceSurrogate = confirmReplaceSurrogate;
        _confirmDeleteConversation = confirmDeleteConversation;
        _handleOpenFailure = handleOpenFailure;
        _handleLocateResult = handleLocateResult;

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.4) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            ToastMessage = string.Empty;
            _lastToastKey = null;
        };

        _deviceListUpdates = new CoalescingDispatcher<object>(_ => RebuildDeviceList(), DispatcherPriority.Background);
        _trusted = app.TrustStore.All();

        History = new HistoryViewModel(app, ShowToast, confirmDeleteFile, confirmClearAll, handleLocateResult, () => HistoryStoreFailed = true);
        Settings = new SettingsViewModel(app, ShowToast, confirmUnpair, handleLocateResult, RefreshFirewallStatus, () => HistoryStoreFailed = true);
        LocalDeviceName = app.IdentityStore.DisplayName();

        BindStreams();
        RefreshFirewallStatus();
    }

    private readonly Func<string, Task<bool>> _confirmSendAsTxt;
    private readonly Func<Task<bool>> _confirmReplaceSurrogate;
    private readonly Func<string, Task<bool>> _confirmDeleteConversation;
    private readonly Action<OpenFailure, DeviceId?> _handleOpenFailure;
    private readonly Action<LocateResult, StoredFileRef?, DirRef?> _handleLocateResult;

    public ObservableCollection<DeviceListItemVm> Devices { get; } = [];

    public HistoryViewModel History { get; }

    public SettingsViewModel Settings { get; }

    [ObservableProperty]
    private NavPage _currentPage = NavPage.Overview;

    [ObservableProperty]
    private ConversationViewModel? _activeConversation;

    [ObservableProperty]
    private string _localDeviceName = string.Empty;

    [ObservableProperty]
    private string _localAddressSummary = UiText.LabelNotListening;

    [ObservableProperty]
    private string _localPortText = UiText.LabelNotListening;

    [ObservableProperty]
    private bool _hasNetwork = true;

    [ObservableProperty]
    private bool _discoveryUnavailable;

    [ObservableProperty]
    private bool _listenFailed;

    [ObservableProperty]
    private bool _identityReset;

    [ObservableProperty]
    private bool _identitySaveFailed;

    [ObservableProperty]
    private bool _notificationsOff;

    [ObservableProperty]
    private bool _firewallWarning;

    [ObservableProperty]
    private bool _historyStoreFailed;

    [ObservableProperty]
    private string _toastMessage = string.Empty;

    [ObservableProperty]
    private int _unfinishedCount;

    public bool HasDevices => Devices.Count > 0;

    public bool IsOverviewPage => CurrentPage == NavPage.Overview;

    public bool IsConversationPage => CurrentPage == NavPage.Conversation;

    public bool IsHistoryPage => CurrentPage == NavPage.History;

    public bool IsSettingsPage => CurrentPage == NavPage.Settings;

    public bool HasToast => !string.IsNullOrEmpty(ToastMessage);

    public bool HasUnfinished => UnfinishedCount > 0;

    public event Action? OpenQrDialogRequested;

    public event Action? OpenManualConnectRequested;

    public event Action<PairingUiState>? PairingUiStateChanged;

    public event Action<TransferTaskView>? IncomingOfferArrived;

    public event Action<TransferId>? IncomingOfferEnded;

    partial void OnCurrentPageChanged(NavPage value)
    {
        OnPropertyChanged(nameof(IsOverviewPage));
        OnPropertyChanged(nameof(IsConversationPage));
        OnPropertyChanged(nameof(IsHistoryPage));
        OnPropertyChanged(nameof(IsSettingsPage));
        History.IsPageActive = value == NavPage.History;
        if (value == NavPage.History)
        {
            History.Reload();
        }
    }

    partial void OnToastMessageChanged(string value) => OnPropertyChanged(nameof(HasToast));

    partial void OnUnfinishedCountChanged(int value) => OnPropertyChanged(nameof(HasUnfinished));

    public void ShowToast(string message)
    {
        Dispatch(() =>
        {
            if (string.Equals(_lastToastKey, message, StringComparison.Ordinal))
            {
                _toastTimer.Stop();
                _toastTimer.Start();
                return;
            }

            _lastToastKey = message;
            ToastMessage = message;
            _toastTimer.Stop();
            _toastTimer.Start();
        });
    }

    /// <summary>订阅引擎服务的各个状态流；同一组服务只订阅一次（启动、重试启动与 Host.Services 推送都会调用）。</summary>
    public void BindEngineServices()
    {
        if (_app.Services is not { } svc || ReferenceEquals(svc, _boundServices))
        {
            return;
        }

        _boundServices = svc;

        // 每收到一次广播（LastSeen 变化）都会推送设备列表：合并推送，重建时直接读取当前值
        _subs.Add(svc.Discovery.Devices.Subscribe(_deviceListUpdates.Post));
        _subs.Add(svc.Discovery.Status.Subscribe(st => Dispatch(() => DiscoveryUnavailable = st is DiscoveryStatus.Unavailable)));
        _subs.Add(svc.Sessions.Sessions.Subscribe(_deviceListUpdates.Post));
        _subs.Add(svc.Sessions.InboundFailures.Subscribe(f => Dispatch(() => _handleOpenFailure(f.Failure, f.Peer))));
        _subs.Add(svc.Pairing.State.Subscribe(st => Dispatch(() => PairingUiStateChanged?.Invoke(st))));
        _subs.Add(svc.Pairing.Notices.Subscribe(n =>
        {
            if (n is PairingNotice.Finished fin)
            {
                Dispatch(() =>
                {
                    var peerName = _app.TrustStore.Get(fin.Done.Peer)?.DisplayName
                        ?? _app.Services?.Discovery.Devices.Value.FirstOrDefault(d => d.DeviceId == fin.Done.Peer)?.Announcement.DisplayName;
                    ShowToast(UiTextMapper.PairingResultMessage(fin.Done.Result, peerName, fin.Failure));
                });
            }
        }));
        _subs.Add(svc.Text.Notices.Subscribe(n => Dispatch(() =>
        {
            switch (n)
            {
                case TextNotice.ConnectFailed cf:
                    _handleOpenFailure(cf.Failure, cf.Peer);
                    break;
                case TextNotice.StoreFailed:
                    HistoryStoreFailed = true;
                    break;
                case TextNotice.AutoCopyFailed:
                    ShowToast(UiText.ToastClipboardFailed);
                    break;
            }
        })));
        _subs.Add(svc.Files.UnfinishedCount.Subscribe(c => Dispatch(() => UnfinishedCount = c)));

        var knownAwaiting = new HashSet<TransferId>();
        _subs.Add(svc.Files.Tasks.Subscribe(tasks => Dispatch(() =>
        {
            var currentAwaiting = new HashSet<TransferId>();
            foreach (var tv in tasks)
            {
                if (tv.Task.Direction == Direction.Receive && tv.Task.State == TaskState.AwaitingUser)
                {
                    currentAwaiting.Add(tv.Id);
                    if (knownAwaiting.Add(tv.Id))
                    {
                        IncomingOfferArrived?.Invoke(tv);
                    }
                }
            }

            foreach (var old in knownAwaiting.Where(id => !currentAwaiting.Contains(id)).ToList())
            {
                knownAwaiting.Remove(old);
                IncomingOfferEnded?.Invoke(old);
            }
        })));

        _subs.Add(svc.Files.Notices.Subscribe(n => Dispatch(() =>
        {
            switch (n)
            {
                case TransferNotice.StoreFailed:
                    HistoryStoreFailed = true;
                    break;
                case TransferNotice.PendingCancelNotSaved:
                    ShowToast(UiText.ToastPendingCancelFailed);
                    break;
            }
        })));

        Dispatch(() =>
        {
            RebuildDeviceList();
            UpdateLocalSummary();
        });
    }

    private void BindStreams()
    {
        _subs.Add(_app.Network.Interfaces.Subscribe(_ => Dispatch(UpdateLocalSummary)));
        _subs.Add(_app.Host.Networking.Subscribe(r => Dispatch(() =>
        {
            ListenFailed = r is StartResult.ListenFailed;
            IdentitySaveFailed = r is StartResult.IdentityNotSaved;
            UpdateLocalSummary();
        })));
        _subs.Add(_app.Host.Identity.Subscribe(id => Dispatch(() =>
        {
            IdentityReset = id is IdentityLoad.ResetCorrupted;
            IdentitySaveFailed = id is IdentityLoad.SaveFailed;
            LocalDeviceName = _app.IdentityStore.DisplayName();
        })));
        _subs.Add(_app.Notifier.Enabled.Subscribe(on => Dispatch(() => NotificationsOff = !on)));
        // 服务在身份载入后才创建；监听失败时服务也已存在，仍需订阅文字、任务与配对通知
        _subs.Add(_app.Host.Services.Subscribe(svc =>
        {
            if (svc is not null)
            {
                Dispatch(BindEngineServices);
            }
        }));
        _subs.Add(_app.TrustStore.Changes.Subscribe(_ => RefreshTrustedCache()));
        _subs.Add(_app.SettingsStore.Changes.Subscribe(_ => Dispatch(() => LocalDeviceName = _app.IdentityStore.DisplayName())));
    }

    public void RefreshFirewallStatus()
    {
        _ = Task.Run(() =>
        {
            var st = _app.Firewall.CheckStatus();
            Dispatch(() =>
            {
                FirewallWarning = st == FirewallStatus.NeedsRepair;
                Settings.FirewallNeedsRepair = FirewallWarning;
            });
        });
    }

    private void UpdateLocalSummary()
    {
        LocalDeviceName = _app.IdentityStore.DisplayName();
        var ifaces = _app.Network.Interfaces.Value;
        HasNetwork = ifaces.Count > 0;
        var port = _app.Host.ListenPort;
        LocalPortText = port is { } p ? UiText.LabelListenPort(p) : UiText.LabelNotListening;
        if (ifaces.Count == 0)
        {
            LocalAddressSummary = UiText.BannerNoNetwork;
        }
        else
        {
            var first = ifaces[0].Address.ToString();
            LocalAddressSummary = port is { } lp ? $"{first}:{lp}" : first;
        }
    }

    /// <summary>信任数据变化后在后台线程重新读取已信任设备，再回到界面线程重建设备列表。</summary>
    private void RefreshTrustedCache()
    {
        var version = Interlocked.Increment(ref _trustedVersion);
        _ = Task.Run(() =>
        {
            var list = _app.TrustStore.All();
            Dispatch(() =>
            {
                // 期间又有变化时以较新的一次读取为准
                if (version != Volatile.Read(ref _trustedVersion))
                {
                    return;
                }

                _trusted = list;
                RebuildDeviceList();
            });
        });
    }

    /// <summary>按 DeviceId 就地更新设备项，只在设备集合或顺序变化时增删、移动，避免替换鼠标下的按钮导致点击丢失。</summary>
    private void RebuildDeviceList()
    {
        var discovered = _app.Services?.Discovery.Devices.Value ?? ValueList<DeviceEntry>.Empty;
        var trusted = _trusted;
        var sessions = _app.Services?.Sessions.Sessions.Value ?? ValueMap<DeviceId, SessionInfo>.Empty;
        var selectedId = ActiveConversation?.PeerId;

        var list = new List<DeviceRow>();
        var added = new HashSet<DeviceId>();

        foreach (var d in discovered)
        {
            added.Add(d.DeviceId);
            list.Add(new DeviceRow(
                d.DeviceId,
                d.Announcement.DisplayName,
                d.Announcement.DeviceType,
                $"{d.Ip}:{d.Announcement.Port}",
                IsTrusted: d.Trusted,
                IsConnected: sessions.ContainsKey(d.DeviceId),
                IsOnline: true,
                IsSelected: selectedId == d.DeviceId && CurrentPage == NavPage.Conversation));
        }

        // 已信任但暂未收到广播的设备也列在下方，方便直连（9.2）
        foreach (var t in trusted)
        {
            if (added.Contains(t.DeviceId))
            {
                continue;
            }

            list.Add(new DeviceRow(
                t.DeviceId,
                t.DisplayName,
                t.DeviceType,
                t.LastAddress is { } ip && t.LastPort is { } p ? $"{ip}:{p}" : UiText.LabelTrustedBadge,
                IsTrusted: true,
                IsConnected: sessions.ContainsKey(t.DeviceId),
                IsOnline: false,
                IsSelected: selectedId == t.DeviceId && CurrentPage == NavPage.Conversation));
        }

        // 只有 LastSeen 变化时以下赋值都与原值相同，不产生任何界面更新
        CollectionSync.Sync(Devices, list, r => r.DeviceId, vm => vm.DeviceId, r => new DeviceListItemVm { DeviceId = r.DeviceId });
        for (var i = 0; i < list.Count; i++)
        {
            var r = list[i];
            var vm = Devices[i];
            vm.DisplayName = r.DisplayName;
            vm.DeviceType = r.DeviceType;
            vm.IpText = r.IpText;
            vm.IsTrusted = r.IsTrusted;
            vm.IsConnected = r.IsConnected;
            vm.IsOnline = r.IsOnline;
            vm.IsSelected = r.IsSelected;
        }

        OnPropertyChanged(nameof(HasDevices));
    }

    private readonly record struct DeviceRow(
        DeviceId DeviceId,
        string DisplayName,
        DeviceType DeviceType,
        string IpText,
        bool IsTrusted,
        bool IsConnected,
        bool IsOnline,
        bool IsSelected);

    [RelayCommand]
    private async Task SelectDeviceAsync(DeviceListItemVm? item)
    {
        if (item is null || _app.Services is not { } svc)
        {
            return;
        }

        if (item.IsTrusted)
        {
            OpenConversation(item.DeviceId, item.DisplayName, item.DeviceType, item.IpText);
            return;
        }

        var outcome = await svc.Pairing.PairAsync(new Target.Device(item.DeviceId));
        switch (outcome)
        {
            case PairingOutcome.AlreadyTrusted at:
                OpenConversation(at.Session.Peer.DeviceId, at.Session.Peer.DisplayName, at.Session.Peer.DeviceType, item.IpText);
                break;
            case PairingOutcome.Done { Result: PairingResult.Success }:
                OpenConversation(item.DeviceId, item.DisplayName, item.DeviceType, item.IpText);
                break;
            case PairingOutcome.Done { Result: PairingResult.ConnectFailed, Failure: { } f }:
                _handleOpenFailure(f, item.DeviceId);
                break;
        }
    }

    public void OpenConversation(DeviceId peerId, string? name = null, DeviceType? type = null, string? ipText = null)
    {
        var trusted = _app.TrustStore.Get(peerId);
        var disc = _app.Services?.Discovery.Devices.Value.FirstOrDefault(d => d.DeviceId == peerId);
        var resolvedName = name ?? trusted?.DisplayName ?? disc?.Announcement.DisplayName ?? peerId.Value.ToHex()[..8];
        var resolvedType = type ?? trusted?.DeviceType ?? disc?.Announcement.DeviceType ?? DeviceType.Android;
        var resolvedIp = ipText ?? (disc is not null ? $"{disc.Ip}:{disc.Announcement.Port}" : trusted?.LastAddress?.ToString() ?? string.Empty);

        if (ActiveConversation?.PeerId != peerId)
        {
            ActiveConversation?.Dispose();
            ActiveConversation = new ConversationViewModel(
                _app,
                peerId,
                resolvedName,
                resolvedType,
                resolvedIp,
                ShowToast,
                _confirmSendAsTxt,
                _confirmReplaceSurrogate,
                _handleOpenFailure,
                _handleLocateResult);
        }
        else
        {
            // 记录可能已在“传输记录”页被删除或清空：回到会话时重新读取历史文件任务
            ActiveConversation.ReloadStoredTasks();
        }

        CurrentPage = NavPage.Conversation;
        foreach (var d in Devices)
        {
            d.IsSelected = d.DeviceId == peerId;
        }
    }

    /// <summary>
    /// 删除会话：解除配对（取消进行中的传输并关闭 Session），把该对端的任务移出引擎，删除与其的全部文字和文件记录，
    /// 并清空待发送列表。已接收的文件保留在磁盘上。
    /// </summary>
    [RelayCommand]
    private async Task DeleteConversationAsync(DeviceListItemVm? item)
    {
        if (item is null || !item.IsTrusted || !await _confirmDeleteConversation(item.DisplayName))
        {
            return;
        }

        // D8 顺序：解除配对 → 引擎移出任务 → 清除文字内存状态 → 删除记录（含 pending_cancel）→ 清空待发送列表与安全警告去重
        var peer = item.DeviceId;
        var svc = _app.Services;
        var unpaired = svc is not null
            ? await svc.Pairing.UnpairAsync(peer)
            : await Task.Run(() => _app.TrustStore.Delete(peer));
        if (unpaired is StoreResult.Failed)
        {
            // 信任记录未能删除（写库失败）时对方仍可自动重连：显示存储失败横幅，不删除记录，不提示“已删除”（R3）
            HistoryStoreFailed = true;
            return;
        }

        if (svc is not null)
        {
            await svc.Files.ForgetPeerAsync(peer);
            await svc.Text.ForgetPeerAsync(peer);
        }

        var result = await Task.Run(() => _app.HistoryStore.DeletePeerRecords(peer));
        _app.SetPendingFiles(peer, []);
        _app.ClearSecurityWarnings(peer);
        if (CurrentPage == NavPage.History)
        {
            // 设备列表在每个页面都可见：在“传输记录”页删除会话时立即刷新，不等页面切换
            History.Reload();
        }
        if (ActiveConversation?.PeerId == peer)
        {
            ActiveConversation.Dispose();
            ActiveConversation = null;
            if (CurrentPage == NavPage.Conversation)
            {
                CurrentPage = NavPage.Overview;
            }
        }

        if (result is StoreResult.Failed)
        {
            HistoryStoreFailed = true;
        }
        else
        {
            ShowToast(UiText.ToastConversationDeleted);
        }
    }

    [RelayCommand]
    private void OpenHistory()
    {
        CurrentPage = NavPage.History;
        foreach (var d in Devices)
        {
            d.IsSelected = false;
        }
    }

    [RelayCommand]
    private void OpenSettings()
    {
        CurrentPage = NavPage.Settings;
        foreach (var d in Devices)
        {
            d.IsSelected = false;
        }
    }

    [RelayCommand]
    private void OpenQrPairing() => OpenQrDialogRequested?.Invoke();

    [RelayCommand]
    private void OpenManualConnect() => OpenManualConnectRequested?.Invoke();

    [RelayCommand]
    private async Task CopyLocalAddressAsync()
    {
        if (!HasNetwork)
        {
            return;
        }

        var r = await _app.Clipboard.WriteTextAsync(LocalAddressSummary);
        _showToast(r is ClipWrite.Ok ? UiText.ToastCopied : UiText.ToastClipboardFailed);
    }

    private void _showToast(string s) => ShowToast(s);

    [RelayCommand]
    private void ToggleQuickTheme()
    {
        Settings.ThemeMode = ThemeManager.IsDark ? AppThemeMode.Light : AppThemeMode.Dark;
    }

    [RelayCommand]
    private async Task RepairFirewallAsync()
    {
        await _app.Firewall.LaunchElevatedRepairAsync();
        RefreshFirewallStatus();
    }

    [RelayCommand]
    private void OpenNotificationSettings()
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ms-settings:notifications") { UseShellExecute = true });
        }
        catch
        {
        }
    }

    [RelayCommand]
    private async Task RetryStartNetworkingAsync()
    {
        var r = await _app.StartAsync();
        if (r is StartResult.Running)
        {
            BindEngineServices();
        }
    }

    private static void Dispatch(Action a) => Application.Current?.Dispatcher.BeginInvoke(a);

    public void Dispose()
    {
        _toastTimer.Stop();
        ActiveConversation?.Dispose();
        History.Dispose();
        Settings.Dispose();
        foreach (var s in _subs)
        {
            s.Dispose();
        }

        _subs.Clear();
    }
}
