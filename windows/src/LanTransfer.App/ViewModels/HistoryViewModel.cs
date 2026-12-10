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

    private readonly List<HistoryItemVm> _all = [];
    private readonly List<IDisposable> _subs = [];
    private readonly DispatcherTimer _liveReloadTimer;
    private IDisposable? _tasksSub;
    private EngineServices? _boundServices;
    private Dictionary<TransferId, TaskState> _liveStates = new();
    private HashSet<(TransferId Id, TaskState State, string Files)> _liveSignature = [];
    private int _reloadVersion;
    private bool _disposed;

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

    public ObservableCollection<HistoryItemVm> Items { get; } = [];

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

    partial void OnSearchQueryChanged(string value) => ApplyFilter();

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

    /// <summary>在后台线程读取最新的 10,000 条记录，读完后在界面线程替换列表；较早发起的读取结果被丢弃。</summary>
    public void Reload()
    {
        var version = ++_reloadVersion;
        _ = Task.Run(() =>
        {
            var result = _app.HistoryStore.List(10_000);
            Dispatch(() =>
            {
                if (_disposed || version != _reloadVersion)
                {
                    return;
                }

                ApplyRecords(result);
            });
        });
    }

    private void ApplyRecords(ListResult<HistoryRecord> result)
    {
        _all.Clear();
        switch (result)
        {
            case ListResult<HistoryRecord>.Failed:
                HasStoreError = true;
                _onStoreFailed();
                break;
            case ListResult<HistoryRecord>.Ok ok:
                HasStoreError = false;
                // 列表内最新置顶更利于桌面端浏览，或保留顺序（需求 20.2：存储按从早到晚返回，此处保留原始顺序）
                foreach (var rec in ok.Items)
                {
                    if (rec is HistoryRecord.Text tr)
                    {
                        var body = StrictUtf8.Decode(tr.Record.TextUtf8.Span) ?? string.Empty;
                        _all.Add(new HistoryItemVm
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
                            CanOpenFile = false,
                            CanDelete = true,
                            IsInterruptedTask = false,
                            IsReceivedCompleted = false,
                        });
                    }
                    else if (rec is HistoryRecord.File fr)
                    {
                        var f = fr.Record.File;
                        var liveState = _liveStates.TryGetValue(f.TransferId, out var ls) ? ls : fr.Record.TaskState;
                        var blockedDelete = liveState is TaskState.Offering or TaskState.AwaitingUser or TaskState.Running or TaskState.Resuming;
                        var receivedCompleted = fr.Record.Direction == Direction.Receive && f.State == FileState.Completed && f.StoredRef is not null;
                        _all.Add(new HistoryItemVm
                        {
                            IsText = false,
                            TransferId = f.TransferId,
                            FileIndex = f.Index,
                            TimeText = UiTextMapper.FormatRecordTime(fr.Record.RecordedAt),
                            PeerName = fr.Record.PeerName,
                            DirectionText = fr.Record.Direction == Direction.Send ? UiText.LabelDirectionSend : UiText.LabelDirectionReceive,
                            StatusText = UiTextMapper.FileDisplayStatus(f.State, liveState, fr.Record.Direction, fr.Record.Interrupt),
                            TitleText = f.OriginalName,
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

                break;
        }

        ApplyFilter();
    }

    private void ApplyFilter()
    {
        Items.Clear();
        var q = SearchQuery.Trim();
        foreach (var item in _all)
        {
            if (Filter == HistoryFilter.Text && !item.IsText)
            {
                continue;
            }

            if (Filter == HistoryFilter.File && item.IsText)
            {
                continue;
            }

            if (q.Length > 0 &&
                !item.TitleText.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !item.PeerName.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !(item.FullText?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false))
            {
                continue;
            }

            Items.Add(item);
        }

        OnPropertyChanged(nameof(IsEmpty));
    }

    [RelayCommand]
    private async Task CopyTextAsync(HistoryItemVm? item)
    {
        if (item?.FullText is null)
        {
            return;
        }

        var r = await _app.Clipboard.WriteTextAsync(item.FullText);
        if (r is ClipWrite.Ok)
        {
            _showToast(item.FullText.Contains('\0') ? UiText.ToastCopiedWithNul : UiText.ToastCopied);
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
            choice = await _confirmDeleteFile(item, localFileExists);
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
        foreach (var s in _subs)
        {
            s.Dispose();
        }

        _subs.Clear();
    }
}
