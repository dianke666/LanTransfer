using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LanTransfer.App.Services;
using LanTransfer.Domain;
using LanTransfer.Engine;
using LanTransfer.Engine.Ports;
using LanTransfer.Protocol;

namespace LanTransfer.App.ViewModels;

/// <summary>会话界面 ViewModel（设计 C8.2）：文字收发、复制/粘贴/发送剪贴板、文件待发送与拖放、实时传输卡片。</summary>
public sealed partial class ConversationViewModel : ObservableObject, IDisposable
{
    private readonly AppController _app;
    private readonly Action<string> _showToast;
    private readonly Func<string, Task<bool>> _confirmSendAsTxt;
    private readonly Func<Task<bool>> _confirmReplaceSurrogate;
    private readonly Action<OpenFailure, DeviceId?> _handleOpenFailure;
    private readonly Action<LocateResult, StoredFileRef?, DirRef?> _handleLocateResult;

    /// <summary>会话界面最多显示的历史文件任务数。</summary>
    private const int StoredTasksLimit = 500;

    /// <summary>引擎移出任务后重新读取 TaskStore 的延迟，合并短时间内的多次移出（D6）。</summary>
    private static readonly TimeSpan StoredReloadDelay = TimeSpan.FromMilliseconds(300);

    private readonly Dictionary<TextKey, TextBubbleVm> _bubbleCache = new();
    private readonly List<IDisposable> _subs = [];
    private readonly List<IDisposable> _engineSubs = [];
    private readonly DispatcherTimer _storedReloadTimer;

    /// <summary>TaskStore 中与该对端的任务（含上次运行已结束的），与引擎内存中的任务合并后显示。</summary>
    private IReadOnlyList<TransferTaskView> _storedTasks = [];
    private ValueList<TransferTaskView> _liveTasks = ValueList<TransferTaskView>.Empty;

    /// <summary>上一次引擎列表中属于该对端的任务。</summary>
    private Dictionary<TransferId, TransferTaskView> _lastLiveForPeer = new();

    /// <summary>已被引擎移出、但重新读取 TaskStore 之前仍按最后状态显示的任务，避免卡片在重新读取完成前消失。</summary>
    private readonly Dictionary<TransferId, TransferTaskView> _leftEngine = new();
    private EngineServices? _boundServices;
    private int _storedVersion;
    private bool _disposed;

    // 引擎每 250 ms 推送一次任务快照、每次状态变化推送一次会话：只保留最新快照，界面线程上最多排队一次
    private readonly CoalescingDispatcher<ValueList<TransferTaskView>> _taskUpdates;
    private readonly CoalescingDispatcher<ValueList<TextItem>> _messageUpdates;

    // 待发送文件的元数据缓存（按 SourceRef）：列表增删时只读取新加入的文件
    private readonly Dictionary<SourceRef, SourceMeta?> _pendingMeta = new();
    private int _pendingVersion;

    public ConversationViewModel(
        AppController app,
        DeviceId peerId,
        string peerName,
        DeviceType peerType,
        string peerIp,
        Action<string> showToast,
        Func<string, Task<bool>> confirmSendAsTxt,
        Func<Task<bool>> confirmReplaceSurrogate,
        Action<OpenFailure, DeviceId?> handleOpenFailure,
        Action<LocateResult, StoredFileRef?, DirRef?> handleLocateResult)
    {
        _app = app;
        PeerId = peerId;
        _peerName = peerName;
        _peerType = peerType;
        _peerIp = peerIp;
        _showToast = showToast;
        _confirmSendAsTxt = confirmSendAsTxt;
        _confirmReplaceSurrogate = confirmReplaceSurrogate;
        _handleOpenFailure = handleOpenFailure;
        _handleLocateResult = handleLocateResult;
        _taskUpdates = new CoalescingDispatcher<ValueList<TransferTaskView>>(SyncTasks, DispatcherPriority.Background);
        _messageUpdates = new CoalescingDispatcher<ValueList<TextItem>>(SyncMessages, DispatcherPriority.Normal);

        _storedReloadTimer = new DispatcherTimer { Interval = StoredReloadDelay };
        _storedReloadTimer.Tick += (_, _) =>
        {
            _storedReloadTimer.Stop();
            ReloadStoredTasks();
        };

        ReloadPendingFiles();
        BindEngine();
        ReloadStoredTasks();
    }

    public DeviceId PeerId { get; }

    [ObservableProperty]
    private string _peerName;

    [ObservableProperty]
    private DeviceType _peerType;

    [ObservableProperty]
    private string _peerIp;

    [ObservableProperty]
    private bool _isConnected;

    [ObservableProperty]
    private bool _hasNetwork = true;

    [ObservableProperty]
    private string _inputText = string.Empty;

    [ObservableProperty]
    private bool _isDragOver;

    public ObservableCollection<TextBubbleVm> Messages { get; } = [];

    public ObservableCollection<TransferTaskCardVm> Tasks { get; } = [];

    public ObservableCollection<PendingFileVm> PendingFiles { get; } = [];

    public bool HasMessages => Messages.Count > 0;

    public bool HasTasks => Tasks.Count > 0;

    public bool HasPendingFiles => PendingFiles.Count > 0;

    public bool IsEmpty => !HasMessages && !HasTasks;

    public bool CanSendText => HasNetwork && InputText.Length > 0;

    public string PendingSummary => UiText.LabelPendingFiles(PendingFiles.Count);

    public string ConnectionBadge => IsConnected ? UiText.LabelConnectedBadge : UiText.LabelTrustedBadge;

    public string PeerTypeLabel => UiTextMapper.DeviceTypeLabel(PeerType);

    public event Action<string>? InsertIntoInputRequested;

    partial void OnInputTextChanged(string value) => OnPropertyChanged(nameof(CanSendText));

    partial void OnHasNetworkChanged(bool value) => OnPropertyChanged(nameof(CanSendText));

    partial void OnIsConnectedChanged(bool value) => OnPropertyChanged(nameof(ConnectionBadge));

    private void BindEngine()
    {
        _subs.Add(_app.Network.Interfaces.Subscribe(ifaces =>
            Dispatch(() => HasNetwork = ifaces.Count > 0)));

        // 服务可能在会话打开之后才创建（身份载入较慢或重试启动）：服务出现时再绑定
        BindServices(_app.Services);
        _subs.Add(_app.Host.Services.Subscribe(svc => Dispatch(() => BindServices(svc))));
    }

    private void BindServices(EngineServices? svc)
    {
        if (_disposed || svc is null || ReferenceEquals(svc, _boundServices))
        {
            return;
        }

        _boundServices = svc;
        foreach (var sub in _engineSubs)
        {
            sub.Dispose();
        }

        _engineSubs.Clear();
        _engineSubs.Add(svc.Sessions.Sessions.Subscribe(map =>
            Dispatch(() => IsConnected = map.ContainsKey(PeerId))));

        _engineSubs.Add(svc.Text.Conversation(PeerId).Subscribe(_messageUpdates.Post));

        _engineSubs.Add(svc.Files.Tasks.Subscribe(_taskUpdates.Post));
    }

    /// <summary>增量同步文字气泡：已有气泡沿用原实例（状态经 INPC 更新），只插入、删除或移动有变化的项。</summary>
    private void SyncMessages(ValueList<TextItem> items)
    {
        if (_disposed)
        {
            return;
        }

        CollectionSync.Sync(Messages, items, i => i.Key, b => b.Key, GetOrCreateBubble);
        for (var i = 0; i < items.Count; i++)
        {
            Messages[i].Status = items[i].Status;
        }

        // 同步后缓存包含全部当前条目；数量更多说明有已移除的条目需要清理
        if (_bubbleCache.Count > items.Count)
        {
            var seen = new HashSet<TextKey>(items.Select(i => i.Key));
            foreach (var stale in _bubbleCache.Keys.Where(k => !seen.Contains(k)).ToList())
            {
                _bubbleCache.Remove(stale);
            }
        }

        OnPropertyChanged(nameof(HasMessages));
        OnPropertyChanged(nameof(IsEmpty));
    }

    private TextBubbleVm GetOrCreateBubble(TextItem item)
    {
        if (_bubbleCache.TryGetValue(item.Key, out var existing))
        {
            return existing;
        }

        var full = TextDisplayMapper.Map(item.Body);
        DisplayText? collapsed = TextRules.Collapse(item.Body) is Collapse.Collapsed c
            ? TextDisplayMapper.Map(item.Body[..c.PrefixEnd])
            : null;
        var vm = new TextBubbleVm
        {
            Key = item.Key,
            Direction = item.Direction,
            RawText = item.Body,
            FullDisplay = full,
            CollapsedDisplay = collapsed,
            TimeText = UiTextMapper.FormatRecordTime(item.RecordedAt),
            Status = item.Status,
        };
        _bubbleCache[item.Key] = vm;
        return vm;
    }

    /// <summary>重新读取 TaskStore 中与该对端的任务（打开会话、删除或清空记录后、引擎移出任务后调用）；较早发起的读取结果被丢弃。</summary>
    public void ReloadStoredTasks()
    {
        var peer = PeerId;
        var version = ++_storedVersion;
        // 读取开始前已离开引擎的任务：读取结果中已包含它们写入 TaskStore 的最终状态
        var leftBeforeRead = _leftEngine.Keys.ToList();
        _ = Task.Run(() =>
        {
            var views = _app.TaskStore.RecentForPeer(peer, StoredTasksLimit).Select(TransferTaskView.Settled).ToList();
            Dispatch(() =>
            {
                if (_disposed || version != _storedVersion)
                {
                    return;
                }

                _storedTasks = views;
                foreach (var id in leftBeforeRead)
                {
                    _leftEngine.Remove(id);
                }

                SyncTasks(_liveTasks);
            });
        });
    }

    /// <summary>
    /// 引擎中的任务与 TaskStore 中的历史任务合并后显示（D6）；按 TransferId 复用任务卡片并就地更新，
    /// 只在任务集合或顺序变化时增删、移动卡片。
    /// </summary>
    private void SyncTasks(ValueList<TransferTaskView> all)
    {
        if (_disposed)
        {
            return;
        }

        _liveTasks = all;
        var live = all.Where(t => t.Task.Peer == PeerId).ToList();
        var liveById = live.ToDictionary(t => t.Id);

        // D6：引擎可能移出已结束的任务；该对端的任务从引擎列表中消失时，先按最后状态保留卡片，再延迟重新读取 TaskStore
        var anyLeft = false;
        foreach (var (id, last) in _lastLiveForPeer)
        {
            if (!liveById.ContainsKey(id))
            {
                _leftEngine[id] = TransferTaskView.Settled(last.Task);
                anyLeft = true;
            }
        }

        foreach (var id in liveById.Keys)
        {
            _leftEngine.Remove(id);
        }

        _lastLiveForPeer = liveById;
        if (anyLeft)
        {
            _storedReloadTimer.Stop();
            _storedReloadTimer.Start();
        }

        var shownIds = liveById.Keys.ToHashSet();
        var merged = new List<TransferTaskView>(live);
        foreach (var left in _leftEngine.Values)
        {
            if (shownIds.Add(left.Id))
            {
                merged.Add(left);
            }
        }

        foreach (var stored in _storedTasks)
        {
            if (shownIds.Add(stored.Id))
            {
                merged.Add(stored);
            }
        }

        merged = [.. merged.OrderByDescending(t => t.Task.RecordedAt.UtcMs)];
        CollectionSync.Sync(Tasks, merged, tv => tv.Id, card => card.Id, CreateCard);
        for (var i = 0; i < merged.Count; i++)
        {
            UpdateCard(Tasks[i], merged[i]);
        }

        OnPropertyChanged(nameof(HasTasks));
        OnPropertyChanged(nameof(IsEmpty));
    }

    private static TransferTaskCardVm CreateCard(TransferTaskView tv)
    {
        // 加入集合之前先填好全部文件行，界面一次生成整张卡片
        var card = new TransferTaskCardVm { Id = tv.Id, Direction = tv.Task.Direction };
        UpdateCard(card, tv);
        return card;
    }

    private static void UpdateCard(TransferTaskCardVm card, TransferTaskView tv)
    {
        // 快照与上次应用的相同（例如已结束的任务、未变化的历史任务）时直接跳过
        if (Equals(card.LastView, tv))
        {
            return;
        }

        card.LastView = tv;
        var t = tv.Task;
        CollectionSync.Sync(card.Files, t.Files, f => f.Index, row => row.Index, f => new TransferFileRowVm { Index = f.Index });
        for (var i = 0; i < t.Files.Count; i++)
        {
            var f = t.Files[i];
            var fp = i < tv.Files.Count ? tv.Files[i] : new Progress(f.State == FileState.Completed ? 100 : 0, f.Persisted, f.Size, 0, null);
            var row = card.Files[i];
            row.Name = FileNameSanitizer.DisplayName(f.FinalName ?? f.OriginalName);
            row.SizeText = SizeFormatter.Format(f.Size);
            row.StatusText = UiTextMapper.FileDisplayStatus(f.State, t.State, t.Direction, t.Interrupt);
            row.Percent = fp.Percent;
            row.CanOpen = t.Direction == Direction.Receive && f.State == FileState.Completed && f.StoredRef is not null;
            row.StoredRef = f.StoredRef;
            row.Mime = f.Mime;
            row.FullPath = f.FullPath;
        }

        var dirLabel = t.Direction == Direction.Send ? UiText.LabelDirectionSend : UiText.LabelDirectionReceive;
        var totalSize = t.Files.Sum(f => f.Size);
        card.State = t.State;
        card.HeaderText = $"{dirLabel} · {UiText.LabelFileCount(t.Files.Count)}";
        card.StatusText = UiTextMapper.TaskStateLabel(t.State, t.Direction, t.Interrupt, tv.CheckingPrefix);
        card.ProgressSummary = $"{SizeFormatter.Format(tv.Progress.Transferred)} / {SizeFormatter.Format(tv.Progress.Total)} ({tv.Progress.Percent}%)";
        card.SpeedEtaText = t.State == TaskState.Running
            ? $"{UiText.LabelSpeed(UiTextMapper.FormatSpeed(tv.Progress.BytesPerSec))} · {UiText.LabelEta(UiTextMapper.FormatEta(tv.Progress.EtaSec))}"
            : UiText.LabelTotalSize(SizeFormatter.Format(totalSize));
        card.Percent = tv.Progress.Percent;
        card.CanCancel = t.State is TaskState.Offering or TaskState.Running or TaskState.Resuming or TaskState.Interrupted;
        card.CanResume = t.State == TaskState.Interrupted;
    }

    [RelayCommand]
    private async Task SendTextAsync()
    {
        if (!CanSendText)
        {
            return;
        }

        var text = InputText;
        if (await SendTextCoreAsync(text, clearInputOnSuccess: true))
        {
            InputText = string.Empty;
        }
    }

    [RelayCommand]
    private async Task PasteAsync()
    {
        var read = await _app.Clipboard.ReadTextAsync();
        switch (read)
        {
            case ClipRead.Text t:
                InsertIntoInputRequested?.Invoke(t.Body);
                break;
            case ClipRead.NoText:
                _showToast(UiText.ToastClipboardEmpty);
                break;
            default:
                _showToast(UiText.ToastClipboardFailed);
                break;
        }
    }

    [RelayCommand]
    private async Task SendClipboardAsync()
    {
        if (!HasNetwork)
        {
            return;
        }

        var read = await _app.Clipboard.ReadTextAsync();
        switch (read)
        {
            case ClipRead.Text t:
                await SendTextCoreAsync(t.Body, clearInputOnSuccess: false);
                break;
            case ClipRead.NoText:
                _showToast(UiText.ToastClipboardEmpty);
                break;
            default:
                _showToast(UiText.ToastClipboardFailed);
                break;
        }
    }

    private async Task<bool> SendTextCoreAsync(string text, bool clearInputOnSuccess)
    {
        if (_app.Services is not { } svc)
        {
            return false;
        }

        var res = await svc.Text.SendAsync(PeerId, text);
        switch (res)
        {
            case SendCheck.Sent:
                return true;
            case SendCheck.HasUnpairedSurrogate:
                if (await _confirmReplaceSurrogate())
                {
                    var replaced = TextRules.ReplaceUnpaired(text);
                    var retry = await svc.Text.SendAsync(PeerId, replaced);
                    if (retry is SendCheck.TooLong)
                    {
                        return await HandleTooLongAsync(replaced, clearInputOnSuccess);
                    }

                    return retry is SendCheck.Sent;
                }

                return false;
            case SendCheck.TooLong:
                return await HandleTooLongAsync(text, clearInputOnSuccess);
            default:
                return false;
        }
    }

    private async Task<bool> HandleTooLongAsync(string text, bool clearInput)
    {
        if (_app.Services is not { } svc)
        {
            return false;
        }

        if (!await _confirmSendAsTxt(UiText.DialogTextTooLong))
        {
            return false;
        }

        if (svc.Text.WriteTextFile(text) is not WriteResult<SourceRef>.Ok ok)
        {
            _showToast(UiText.StatusFileWriteFailed);
            return false;
        }

        var send = await svc.Files.SendAsync(PeerId, [ok.Value]);
        if (send is SendOfferResult.ConnectFailed cf)
        {
            _handleOpenFailure(cf.Failure, PeerId);
            return false;
        }

        return clearInput && send is SendOfferResult.Sent;
    }

    [RelayCommand]
    private void RetryText(TextBubbleVm? bubble)
    {
        if (bubble is not null)
        {
            _app.Services?.Text.Retry(bubble.Key.MessageId);
        }
    }

    [RelayCommand]
    private void ToggleExpand(TextBubbleVm? bubble)
    {
        if (bubble is not null)
        {
            bubble.IsExpanded = !bubble.IsExpanded;
        }
    }

    [RelayCommand]
    private async Task CopyBubbleAsync(TextBubbleVm? bubble)
    {
        if (bubble is null)
        {
            return;
        }

        await CopyRawTextAsync(bubble.RawText);
    }

    public async Task CopyRawTextAsync(string rawText)
    {
        var r = await _app.Clipboard.WriteTextAsync(rawText);
        if (r is ClipWrite.Ok)
        {
            _showToast(rawText.Contains('\0') ? UiText.ToastCopiedWithNul : UiText.ToastCopied);
        }
        else
        {
            _showToast(UiText.ToastClipboardFailed);
        }
    }

    [RelayCommand]
    private void PickFiles()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Multiselect = true,
            Title = UiText.BtnSendFiles,
        };
        if (dlg.ShowDialog() == true && dlg.FileNames.Length > 0)
        {
            AddFilePaths(dlg.FileNames);
        }
    }

    public void AddFilePaths(IEnumerable<string> paths) => _ = AddFilePathsAsync([.. paths]);

    private async Task AddFilePathsAsync(List<string> paths)
    {
        // 目录判断需要访问文件系统（网络共享上可能很慢），放到后台线程
        var incoming = await Task.Run(() => paths.Select(p => new PickedItem(new SourceRef(p), Directory.Exists(p))).ToList());
        var current = _app.GetPendingFiles(PeerId);
        var outcome = PendingListRules.Add(current, incoming);
        if (outcome.FoldersSkipped)
        {
            _showToast(UiText.ErrorFoldersNotSupported);
        }

        if (outcome.TooMany)
        {
            _showToast(UiText.ErrorTooManyFiles);
            return;
        }

        _app.SetPendingFiles(PeerId, outcome.List);
        ReloadPendingFiles();
    }

    [RelayCommand]
    private void RemovePendingFile(PendingFileVm? item)
    {
        if (item is null)
        {
            return;
        }

        var list = _app.GetPendingFiles(PeerId).Where(r => r != item.Ref).ToList();
        _app.SetPendingFiles(PeerId, list);
        ReloadPendingFiles();
    }

    [RelayCommand]
    private void ClearPendingFiles()
    {
        _app.SetPendingFiles(PeerId, []);
        ReloadPendingFiles();
    }

    [RelayCommand]
    private async Task SendPendingFilesAsync()
    {
        if (!HasNetwork || _app.Services is not { } svc)
        {
            return;
        }

        var refs = _app.GetPendingFiles(PeerId);
        if (refs.Count == 0)
        {
            return;
        }

        // SendAsync 在第一次 await 之前会同步读取每个文件的元数据，整体放到后台线程；结果仍在界面线程处理
        var result = await Task.Run(() => svc.Files.SendAsync(PeerId, refs));
        switch (result)
        {
            case SendOfferResult.Sent:
                _app.SetPendingFiles(PeerId, []);
                ReloadPendingFiles();
                break;
            case SendOfferResult.ConnectFailed cf:
                _handleOpenFailure(cf.Failure, PeerId);
                break;
            case SendOfferResult.TooMany:
                _showToast(UiText.ErrorTooManyFiles);
                break;
            case SendOfferResult.Unreadable:
                _showToast(UiText.ErrorFileSizeUnknown);
                break;
        }
    }

    [RelayCommand]
    private void CancelTask(TransferTaskCardVm? card)
    {
        if (card is not null)
        {
            _app.Services?.Files.Cancel(card.Id);
        }
    }

    [RelayCommand]
    private async Task ResumeTaskAsync(TransferTaskCardVm? card)
    {
        if (card is null || _app.Services is not { } svc)
        {
            return;
        }

        var res = await svc.Files.ResumeAsync(card.Id);
        if (res is ResumeResult.ConnectFailed cf)
        {
            _handleOpenFailure(cf.Failure, PeerId);
        }
    }

    [RelayCommand]
    private void OpenFile(TransferFileRowVm? row)
    {
        if (row?.StoredRef is not { } sf)
        {
            return;
        }

        var r = _app.FileLocator.OpenFile(sf, row.Mime);
        _handleLocateResult(r, sf, null);
    }

    [RelayCommand]
    private void RevealFile(TransferFileRowVm? row)
    {
        if (row?.StoredRef is not { } sf)
        {
            return;
        }

        var r = _app.FileLocator.RevealInFolder(sf);
        _handleLocateResult(r, sf, null);
    }

    /// <summary>刷新待发送托盘：只为新加入的文件读取元数据（后台线程），已有条目沿用原实例。</summary>
    private void ReloadPendingFiles()
    {
        var refs = _app.GetPendingFiles(PeerId);
        var version = ++_pendingVersion;
        var missing = refs.Where(r => !_pendingMeta.ContainsKey(r)).Distinct().ToList();
        if (missing.Count == 0)
        {
            ApplyPendingFiles(refs);
            return;
        }

        _ = DescribePendingAsync(version, missing);
    }

    private async Task DescribePendingAsync(int version, List<SourceRef> missing)
    {
        // FileInfo 与注册表 MIME 查询在后台线程进行，大量文件或网络共享路径不再卡住界面
        var sources = _app.SourceFiles;
        var described = await Task.Run(() => missing.Select(r => (Ref: r, Meta: sources.Describe(r))).ToList());
        foreach (var (r, meta) in described)
        {
            _pendingMeta[r] = meta;
        }

        // 读取期间列表又有变化时，由较新的一次刷新负责显示
        if (version == _pendingVersion)
        {
            ApplyPendingFiles(_app.GetPendingFiles(PeerId));
        }
    }

    private void ApplyPendingFiles(List<SourceRef> refs)
    {
        CollectionSync.Sync(PendingFiles, refs, r => r, vm => vm.Ref, sr =>
        {
            var meta = _pendingMeta.GetValueOrDefault(sr);
            return new PendingFileVm
            {
                Ref = sr,
                Name = meta?.Name ?? Path.GetFileName(sr.Value),
                SizeText = meta is not null ? SizeFormatter.Format(meta.Size) : UiText.LabelEtaUnknown,
            };
        });

        // 已移出列表的文件不再缓存，重新加入时重新读取元数据
        var keep = new HashSet<SourceRef>(refs);
        foreach (var stale in _pendingMeta.Keys.Where(k => !keep.Contains(k)).ToList())
        {
            _pendingMeta.Remove(stale);
        }

        OnPropertyChanged(nameof(HasPendingFiles));
        OnPropertyChanged(nameof(PendingSummary));
    }

    private static void Dispatch(Action a) => Application.Current?.Dispatcher.BeginInvoke(a);

    public void Dispose()
    {
        _disposed = true;
        _storedReloadTimer.Stop();
        foreach (var s in _subs.Concat(_engineSubs))
        {
            s.Dispose();
        }

        _subs.Clear();
        _engineSubs.Clear();
    }
}
