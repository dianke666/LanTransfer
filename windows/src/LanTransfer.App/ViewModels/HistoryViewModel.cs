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

public enum HistoryFilter
{
    All,
    Text,
    File,
}

/// <summary>删除文件记录的用户选择（需求 20.4、20.10）。</summary>
public enum DeleteFileChoice
{
    Cancel,
    RecordOnly,
    RecordAndLocalFile,
}

/// <summary>传输记录 ViewModel（设计 C8.2、需求 20）。</summary>
public sealed partial class HistoryViewModel : ObservableObject, IDisposable
{
    private readonly AppController _app;
    private readonly Action<string> _showToast;
    private readonly Func<HistoryItemVm, bool, Task<DeleteFileChoice>> _confirmDeleteFile;
    private readonly Func<int, Task<bool>> _confirmClearAll;
    private readonly Action<LocateResult, StoredFileRef?, DirRef?> _handleLocateResult;
    private readonly Action _onStoreFailed;

    /// <summary>引擎任务列表变化后延迟重新读取记录的时间，合并短时间内的多次变化。</summary>
    private static readonly TimeSpan LiveReloadDelay = TimeSpan.FromMilliseconds(300);

    /// <summary>传输记录页读取的文字正文前缀字节数（RV-M4）；标题只用前 100 个码点，这里足够。</summary>
    internal const int TextPrefixBytes = 1024;

    /// <summary>搜索完整正文时每次读取的记录数与字节数上限（RV-M4）。</summary>
    private const int SearchBatchItems = 200;

    private const long SearchBatchBytes = 2L * 1024 * 1024;

    private readonly List<IDisposable> _subs = [];
    private readonly DispatcherTimer _liveReloadTimer;
    private readonly DispatcherTimer _searchDebounce;
    private IDisposable? _tasksSub;
    private EngineServices? _boundServices;
    private Dictionary<TransferId, TaskState> _liveStates = new();
    private HashSet<(TransferId Id, TaskState State, string Files)> _liveSignature = [];
    private bool _disposed;

    // 全部记录（整体替换、不就地修改，可安全交给后台线程筛选）
    private IReadOnlyList<HistoryItemVm> _all = [];

    // 加载与筛选都在后台线程完成；序号用于丢弃先发起、后完成的旧结果（仅在界面线程读写）
    private int _loadVersion;
    private int _filterVersion;

    public HistoryViewModel(
        AppController app,
        Action<string> showToast,
        Func<HistoryItemVm, bool, Task<DeleteFileChoice>> confirmDeleteFile,
        Func<int, Task<bool>> confirmClearAll,
        Action<LocateResult, StoredFileRef?, DirRef?> handleLocateResult,
        Action onStoreFailed)
    {
        _app = app;
        _showToast = showToast;
        _confirmDeleteFile = confirmDeleteFile;
        _confirmClearAll = confirmClearAll;
        _handleLocateResult = handleLocateResult;
        _onStoreFailed = onStoreFailed;

        _liveReloadTimer = new DispatcherTimer { Interval = LiveReloadDelay };
        _liveReloadTimer.Tick += (_, _) =>
        {
            _liveReloadTimer.Stop();
            Reload();
        };

        // 搜索去抖：停止输入 250 ms 后再筛选
        _searchDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _searchDebounce.Tick += (_, _) =>
        {
            _searchDebounce.Stop();
            ApplyFilter();
        };

        // 引擎服务在身份载入后才创建（构造时通常还是 null）：订阅 Host.Services，服务出现后再订阅任务列表
        _subs.Add(_app.Host.Services.Subscribe(svc => Dispatch(() => BindTasks(svc))));

        Reload();
    }

    private void BindTasks(EngineServices? svc)
    {
        if (_disposed || ReferenceEquals(svc, _boundServices))
        {
            return;
        }

        _boundServices = svc;
        _tasksSub?.Dispose();
        _tasksSub = svc?.Files.Tasks.Subscribe(tasks => Dispatch(() => OnLiveTasks(tasks)));
    }

    /// <summary>
    /// 任务状态或文件状态变化时才重新读取记录（进度刷新每秒数次，只改变已传输字节数，不影响记录页显示），
    /// 并合并短时间内的多次变化。
    /// </summary>
    private void OnLiveTasks(ValueList<TransferTaskView> tasks)
    {
        if (_disposed)
        {
            return;
        }

        var signature = tasks
            .Select(t => (t.Id, t.Task.State, string.Join(",", t.Task.Files.Select(f => (int)f.State))))
            .ToHashSet();
        _liveStates = tasks.ToDictionary(t => t.Id, t => t.Task.State);
        if (signature.SetEquals(_liveSignature))
        {
            return;
        }

        _liveSignature = signature;
        if (!IsPageActive)
        {
            return;
        }

        // 节流而不是去抖：计时器已在运行时不重新计时，频繁变化（例如多文件传输中逐个完成）时仍每 300 ms 刷新一次
        if (!_liveReloadTimer.IsEnabled)
        {
            _liveReloadTimer.Start();
        }
    }

    /// <summary>筛选结果；每次筛选整体替换一次，避免逐条 Clear / Add 产生上万次集合通知。</summary>
    [ObservableProperty]
    private ObservableCollection<HistoryItemVm> _items = [];

    /// <summary>“传输记录”页当前是否可见。不可见时只记下任务变化，切换到该页时由 MainViewModel 调用 Reload。</summary>
    public bool IsPageActive { get; set; }

    [ObservableProperty]
    private HistoryFilter _filter = HistoryFilter.All;

    [ObservableProperty]
    private string _searchQuery = string.Empty;

    [ObservableProperty]
    private bool _hasStoreError;

    public bool IsEmpty => Items.Count == 0;

    public bool IsFilterAll => Filter == HistoryFilter.All;

    public bool IsFilterText => Filter == HistoryFilter.Text;

    public bool IsFilterFile => Filter == HistoryFilter.File;

    partial void OnFilterChanged(HistoryFilter value)
    {
        OnPropertyChanged(nameof(IsFilterAll));
        OnPropertyChanged(nameof(IsFilterText));
        OnPropertyChanged(nameof(IsFilterFile));
        ApplyFilter();
    }

    partial void OnSearchQueryChanged(string value)
    {
        _searchDebounce.Stop();
        _searchDebounce.Start();
    }

    partial void OnItemsChanged(ObservableCollection<HistoryItemVm> value) => OnPropertyChanged(nameof(IsEmpty));

    [RelayCommand]
    private void SetFilter(string name)
    {
        Filter = name switch
        {
            "text" => HistoryFilter.Text,
            "file" => HistoryFilter.File,
            _ => HistoryFilter.All,
        };
    }

    /// <summary>重新加载记录：查询（最多 10,000 条、每条文字最长 1 MiB）与构建条目在后台线程进行，完成后在界面线程一次性替换。</summary>
    public void Reload() => _ = ReloadAsync();

    private async Task ReloadAsync()
    {
        var version = ++_loadVersion;
        var liveStates = _liveStates;
        var loaded = await Task.Run(() => LoadItems(liveStates));

        // 已有更新的加载在进行或已完成，丢弃本次结果
        if (_disposed || version != _loadVersion)
        {
            return;
        }

        HasStoreError = loaded is null;
        if (loaded is null)
        {
            _onStoreFailed();
        }

        _all = loaded ?? [];
        ApplyFilter();
    }

    /// <summary>在后台线程调用；读取失败返回 null。</summary>
    private List<HistoryItemVm>? LoadItems(Dictionary<TransferId, TaskState> liveStates)
    {
        // RV-M4：只读每条文字的正文前缀（标题与搜索用），以前一次读入并解码全部正文，大量长文字时会耗尽内存
        if (_app.HistoryStore.List(10_000, TextPrefixBytes) is not ListResult<HistoryRecord>.Ok ok)
        {
            return null;
        }

        var items = new List<HistoryItemVm>();

        // 列表内最新置顶更利于桌面端浏览，或保留顺序（需求 20.2：存储按从早到晚返回，此处保留原始顺序）
        foreach (var rec in ok.Items)
        {
            if (rec is HistoryRecord.Text tr)
            {
                // 前缀可能截断在多字节字符中间：去掉末尾不完整的字符再解码
                var utf8 = tr.Record.TextUtf8.Span;
                var body = StrictUtf8.Decode(tr.TruncatedFrom is null ? utf8 : utf8[..TextRules.Utf8CompletePrefix(utf8)]) ?? string.Empty;
                items.Add(new HistoryItemVm
                {
                    IsText = true,
                    TextRecordId = new RecordId(tr.Record.Seq),
                    TextKey = new TextKey(tr.Record.Peer, tr.Record.MessageId),
                    TimeText = UiTextMapper.FormatRecordTime(tr.Record.RecordedAt),
                    PeerName = tr.Record.PeerName,
                    DirectionText = tr.Record.Direction == Direction.Send ? UiText.LabelDirectionSend : UiText.LabelDirectionReceive,
                    StatusText = UiTextMapper.TextStatusLabel(tr.Record.Status),
                    TitleText = TextRules.NotificationPreview(body),
                    FullText = body,
                    TextTruncatedFrom = tr.TruncatedFrom,
                    CanOpenFile = false,
                    CanDelete = true,
                    IsInterruptedTask = false,
                    IsReceivedCompleted = false,
                });
            }
            else if (rec is HistoryRecord.File fr)
            {
                var f = fr.Record.File;
                var liveState = liveStates.TryGetValue(f.TransferId, out var ls) ? ls : fr.Record.TaskState;
                var blockedDelete = liveState is TaskState.Offering or TaskState.AwaitingUser or TaskState.Running or TaskState.Resuming;
                var receivedCompleted = fr.Record.Direction == Direction.Receive && f.State == FileState.Completed && f.StoredRef is not null;
                items.Add(new HistoryItemVm
                {
                    IsText = false,
                    TransferId = f.TransferId,
                    FileIndex = f.Index,
                    TimeText = UiTextMapper.FormatRecordTime(fr.Record.RecordedAt),
                    PeerName = fr.Record.PeerName,
                    DirectionText = fr.Record.Direction == Direction.Send ? UiText.LabelDirectionSend : UiText.LabelDirectionReceive,
                    StatusText = UiTextMapper.FileDisplayStatus(f.State, liveState, fr.Record.Direction, fr.Record.Interrupt),
                    TitleText = FileNameSanitizer.DisplayName(f.OriginalName),
                    SizeText = SizeFormatter.Format(f.Size),
                    FullPath = receivedCompleted ? f.FullPath : null,
                    StoredRef = f.StoredRef,
                    Mime = f.Mime,
                    CanOpenFile = receivedCompleted,
                    CanDelete = !blockedDelete,
                    IsInterruptedTask = liveState == TaskState.Interrupted,
                    IsReceivedCompleted = receivedCompleted,
                });
            }
        }

        return items;
    }

    /// <summary>按当前分类与搜索词筛选：在全部完整文字中查找放到后台线程，结果回到界面线程一次性替换列表。</summary>
    private void ApplyFilter() => _ = ApplyFilterAsync();

    private async Task ApplyFilterAsync()
    {
        var version = ++_filterVersion;
        var all = _all;
        var filter = Filter;
        var q = SearchQuery.Trim();
        var matched = await Task.Run(() => Match(all, filter, q, () => version != _filterVersion));

        // 期间又发起了新的筛选（或重新加载），丢弃本次结果
        if (version != _filterVersion)
        {
            return;
        }

        Items = new ObservableCollection<HistoryItemVm>(matched);
    }

    private List<HistoryItemVm> Match(IReadOnlyList<HistoryItemVm> all, HistoryFilter filter, string q, Func<bool> stale)
    {
        var result = new List<HistoryItemVm>();

        // 正文前缀里没有搜索词的长文字：再查完整正文（RV-M4），保持“搜索文字内容”覆盖全文
        var unresolved = new List<HistoryItemVm>();
        foreach (var item in all)
        {
            if (filter == HistoryFilter.Text && !item.IsText)
            {
                continue;
            }

            if (filter == HistoryFilter.File && item.IsText)
            {
                continue;
            }

            if (q.Length > 0 &&
                !item.TitleText.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !item.PeerName.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !(item.FullText?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false))
            {
                if (item.IsText && item.TextTruncatedFrom is not null && item.TextRecordId is not null)
                {
                    result.Add(item);
                    unresolved.Add(item);
                }

                continue;
            }

            result.Add(item);
        }

        if (unresolved.Count == 0)
        {
            return result;
        }

        var found = SearchFullTexts(unresolved, q, stale);
        var pending = unresolved.ToHashSet();
        return result.Where(i => !pending.Contains(i) || found.Contains(i.TextRecordId!.Value.Seq)).ToList();
    }

    /// <summary>
    /// 在完整正文中查找搜索词（RV-M4）：按记录分批读取，逐条解码、查找后即丢弃，不在内存中同时保留全部长文字。
    /// 读取失败的批次按不匹配处理；发起了新的筛选时提前结束（结果随即被丢弃）。
    /// </summary>
    private HashSet<long> SearchFullTexts(List<HistoryItemVm> items, string q, Func<bool> stale)
    {
        var found = new HashSet<long>();
        var next = 0;
        while (next < items.Count && !stale())
        {
            var batch = new List<long>();
            long bytes = 0;
            while (next < items.Count && batch.Count < SearchBatchItems && (batch.Count == 0 || bytes + items[next].TextTruncatedFrom!.Value <= SearchBatchBytes))
            {
                bytes += items[next].TextTruncatedFrom!.Value;
                batch.Add(items[next].TextRecordId!.Value.Seq);
                next++;
            }

            if (_app.HistoryStore.LoadTexts(batch) is not ListResult<TextRecord>.Ok loaded)
            {
                continue;
            }

            foreach (var r in loaded.Items)
            {
                if (StrictUtf8.Decode(r.TextUtf8.Span) is { } body && body.Contains(q, StringComparison.OrdinalIgnoreCase))
                {
                    found.Add(r.Seq);
                }
            }
        }

        return found;
    }

    [RelayCommand]
    private async Task CopyTextAsync(HistoryItemVm? item)
    {
        if (item?.FullText is null)
        {
            return;
        }

        // 正文较长时记录页只有前缀，先从存储读出完整原文再复制（13.1、RV-M4）
        var text = item.FullText;
        if (item.TextTruncatedFrom is not null && item.TextRecordId is { } rid)
        {
            var loaded = await Task.Run(() => _app.HistoryStore.LoadTexts([rid.Seq]));
            if (loaded is not ListResult<TextRecord>.Ok { Items: [var rec, ..] } || StrictUtf8.Decode(rec.TextUtf8.Span) is not { } full)
            {
                _onStoreFailed();
                _showToast(UiText.ToastClipboardFailed);
                return;
            }

            text = full;
        }

        var r = await _app.Clipboard.WriteTextAsync(text);
        if (r is ClipWrite.Ok)
        {
            _showToast(text.Contains('\0') ? UiText.ToastCopiedWithNul : UiText.ToastCopied);
        }
        else
        {
            _showToast(UiText.ToastClipboardFailed);
        }
    }

    [RelayCommand]
    private async Task CopyPathAsync(HistoryItemVm? item)
    {
        if (item?.FullPath is null)
        {
            return;
        }

        var r = await _app.Clipboard.WriteTextAsync(item.FullPath);
        _showToast(r is ClipWrite.Ok ? UiText.ToastCopied : UiText.ToastClipboardFailed);
    }

    [RelayCommand]
    private void OpenFile(HistoryItemVm? item)
    {
        if (item?.StoredRef is not { } sf)
        {
            return;
        }

        var r = _app.FileLocator.OpenFile(sf, item.Mime);
        _handleLocateResult(r, sf, null);
    }

    [RelayCommand]
    private void RevealFile(HistoryItemVm? item)
    {
        if (item?.StoredRef is not { } sf)
        {
            return;
        }

        var r = _app.FileLocator.RevealInFolder(sf);
        _handleLocateResult(r, sf, null);
    }

    [RelayCommand]
    private async Task DeleteItemAsync(HistoryItemVm? item)
    {
        if (item is null || !item.CanDelete)
        {
            return;
        }

        if (item.IsText && item.TextRecordId is { } rid)
        {
            ReportIfFailed(await Task.Run(() => _app.HistoryStore.Delete(rid)));
            if (item.TextKey is { } key && _app.Services is { } svc)
            {
                await svc.Text.ForgetAsync(new HashSet<TextKey> { key });
            }

            Reload();
            return;
        }

        if (item.TransferId is not { } tid)
        {
            return;
        }

        var localFileExists = item.IsReceivedCompleted && !string.IsNullOrEmpty(item.FullPath) && File.Exists(item.FullPath);
        DeleteFileChoice choice;
        if (item.IsInterruptedTask || localFileExists)
        {
            // 参数是“是否已中断”（AU-D5：以前误传了 localFileExists，两种情况都弹出了错误的对话框）
            choice = await _confirmDeleteFile(item, item.IsInterruptedTask);
            if (choice == DeleteFileChoice.Cancel)
            {
                return;
            }
        }
        else
        {
            choice = DeleteFileChoice.RecordOnly;
        }

        // 20.10：已中断任务先放弃整个任务
        if (item.IsInterruptedTask && _app.Services is { } fsvc)
        {
            await fsvc.Files.AbandonAsync(tid);
        }

        if (choice == DeleteFileChoice.RecordAndLocalFile && !string.IsNullOrEmpty(item.FullPath))
        {
            try
            {
                if (File.Exists(item.FullPath))
                {
                    File.Delete(item.FullPath);
                }
            }
            catch
            {
                // 20.4：本地文件删除失败时保留该记录
                _showToast(UiText.ToastDeleteLocalFailed);
                Reload();
                return;
            }
        }

        ReportIfFailed(await Task.Run(() => _app.HistoryStore.DeleteFileRecord(tid, item.FileIndex)));
        Reload();
    }

    [RelayCommand]
    private async Task ClearAllAsync()
    {
        var unfinished = _app.Services?.Files.UnfinishedCount.Value ?? 0;
        if (!await _confirmClearAll(unfinished))
        {
            return;
        }

        if (_app.Services is { } svc)
        {
            await svc.Files.AbandonAllAsync();
            ReportIfFailed(await Task.Run(_app.HistoryStore.ClearAll));
            await svc.Text.ForgetAllAsync();
        }
        else
        {
            ReportIfFailed(await Task.Run(_app.HistoryStore.ClearAll));
        }

        Reload();
    }

    /// <summary>删除或清空记录失败时显示“记录读写失败”横幅（20.8）。</summary>
    private void ReportIfFailed(StoreResult result)
    {
        if (result is StoreResult.Failed)
        {
            _onStoreFailed();
        }
    }

    private static void Dispatch(Action a) => Application.Current?.Dispatcher.BeginInvoke(a);

    public void Dispose()
    {
        _disposed = true;
        _liveReloadTimer.Stop();
        _tasksSub?.Dispose();
        _tasksSub = null;
        _searchDebounce.Stop();
        foreach (var s in _subs)
        {
            s.Dispose();
        }

        _subs.Clear();
    }
}
