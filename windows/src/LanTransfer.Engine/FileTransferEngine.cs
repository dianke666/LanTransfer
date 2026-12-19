using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Threading.Channels;
using LanTransfer.Domain;
using LanTransfer.Engine.Ports;
using LanTransfer.Protocol;

namespace LanTransfer.Engine;

// 文件传输引擎（设计 C4.5、C1.13），与 Kotlin 侧 FileTransferEngine.kt 同名镜像：执行 TransferReducer 的 effects。
//
// - 一个 actor 任务持有全部任务（TransferTask + 运行期状态）；收到的消息由分发器经 OnMessage 交进来。
// - FileSender：每个发送任务一个读盘任务，把 FILE_CHUNK / FILE_END 放进容量为 2 的 IChunkSource（P2），保证未确认数据 ≤ 4 MiB。
//   FILE_END 与数据块走同一个源，保证它排在该文件的全部数据块之后。
// - FileReceiver：每个接收任务一个写盘任务，按到达顺序处理该任务的 FILE_CHUNK / FILE_END / FILE_READ_FAILED 与校验、提交、删除。
//   actor 在入队前检查 offset 连续性与 4 MiB 窗口（违反时按 PROTOCOL_ERROR 关闭连接，E3）；写盘结果按顺序回到 actor 再交给归约器。
// - 读写盘在线程池上运行；计时一律用 IClock.Time。
// - dispatcherReportsClose 为 true 时（EngineHost）不直接订阅 SessionEvent.Closed，由分发器在该 Session 已收到的消息全部
//   交给 OnMessage 之后调用 OnSessionClosed：关闭不会越过它之前收到的 FILE_END、FILE_RESULT 等消息（S3）。
// - 内存中只保留全部未结束的任务与最近结束的 TransferTimings.SettledKept 个任务；更早结束的任务移出 Tasks，界面从 TaskStore 读取。

public sealed class FileTransferEngine : IDisposable
{
    /// <summary>收到 FILE_CHUNK 时的检查结果（RC-18）。</summary>
    internal enum ChunkVerdict
    {
        Accept,
        OffsetMismatch,
        WindowExceeded,
        BeyondSize,
    }

    /// <summary>
    /// FILE_CHUNK 的检查顺序与 Kotlin 侧 <c>checkChunk</c> 相同（RC-18）：offset 不连续、超出流控窗口都是协议错误，先于“超过 size”判断；
    /// 以前 Windows 先判断超过 size，同时违反两条时回复 CHECKSUM_FAILED 并继续，Android 则按协议错误断开。
    /// </summary>
    internal static ChunkVerdict CheckChunk(long offset, long expected, long queued, long n, long window, long size)
    {
        if (offset != expected)
        {
            return ChunkVerdict.OffsetMismatch;
        }

        if (queued + n > window)
        {
            return ChunkVerdict.WindowExceeded;
        }

        return expected + n > size ? ChunkVerdict.BeyondSize : ChunkVerdict.Accept;
    }

    /// <summary>FileSender 的缓冲容量（C4.5）。</summary>
    private const int BufferCapacity = 2;

    /// <summary>每个对端记下的通知键数上限（R7）。</summary>
    internal const int NotifiedKeysPerPeer = 500;

    /// <summary>同一对端未结束（等待确认、传输中、已中断、续传中）的接收任务数上限（AU-M4、RV-M2）。</summary>
    internal const int MaxUnfinishedReceivesPerPeer = 16;

    /// <summary>同一对端在 <see cref="NewReceiveWindowMs"/> 内最多新建的接收任务数（RV-M2）。</summary>
    internal const int MaxNewReceivesPerWindow = 30;

    /// <summary>新建接收任务的计数窗口（RV-M2）。</summary>
    internal const long NewReceiveWindowMs = 60_000;

    /// <summary>续传时空间不足的写入失败说明（AU-L20），显示为“写入失败：存储空间不足”。</summary>
    internal const string ResumeNoSpace = "存储空间不足";

    /// <summary>提交时换名称重试的次数上限（AU-D17），与平台实现的不覆盖改名一致。</summary>
    internal const int MaxCommitAttempts = 256;

    /// <summary>同一对端、同一拒绝原因两次记录“预检拒绝”任务之间的最短间隔（AU-M4）。</summary>
    internal const long PrecheckRecordIntervalMs = 60_000;

    private readonly SessionManager _sessions;
    private readonly IReceiveStorage _storage;
    private readonly ISourceFiles _sources;
    private readonly ITaskStore _store;
    private readonly ITrustStore _trust;
    private readonly INotifier _notifier;
    private readonly ISettingsStore _settings;
    private readonly IAppLifecycle _lifecycle;
    private readonly IOutgoingTextCache _textCache;
    private readonly IClock _clock;
    private readonly IRng _rng;
    private readonly FsProfile _profile;
    private readonly TransferTimings _timings;
    private readonly Channel<Cmd> _inbox = Channel.CreateUnbounded<Cmd>(new UnboundedChannelOptions { SingleReader = true });
    private readonly ObservableState<ValueList<TransferTaskView>> _tasks = new(ValueList<TransferTaskView>.Empty);
    private readonly ObservableState<int> _unfinished = new(0);
    private readonly Subject<TransferNotice> _notices = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly IDisposable _sessionEvents;

    // ---- 只在 actor 中访问 ----

    /// <summary>按创建顺序。</summary>
    private readonly OrderedDictionary<TransferId, Entry> _entries = new();

    /// <summary>已结束的任务，按结束的先后顺序（T6：超过 SettledKept 时移出最早结束的）。</summary>
    private readonly OrderedDictionary<TransferId, bool> _settled = new();

    /// <summary>每个对端、每种拒绝原因最近一次记录“预检拒绝”任务的时刻（AU-M4），只在 actor 内访问。</summary>
    private readonly Dictionary<(DeviceId Peer, OfferDecision Reply), long> _lastPrecheckRecord = new();

    /// <summary>每个对端最近 <see cref="NewReceiveWindowMs"/> 内新建接收任务的时刻（RV-M2），按时间先后，只在 actor 内访问。</summary>
    private readonly Dictionary<DeviceId, Queue<long>> _recentReceiveCreations = new();

    /// <summary>每个对端最近发出过的任务 / 文件通知（R7）：任务移出内存时不清除，删除会话时全部撤销。</summary>
    private readonly Dictionary<DeviceId, OrderedDictionary<NotifyKey, bool>> _notifiedKeys = new();
    private bool _publishScheduled;
    private bool _janitorStarted;

    public FileTransferEngine(
        SessionManager sessions,
        IReceiveStorage storage,
        ISourceFiles sources,
        ITaskStore store,
        ITrustStore trust,
        INotifier notifier,
        ISettingsStore settings,
        IAppLifecycle lifecycle,
        IOutgoingTextCache textCache,
        IClock clock,
        IRng rng,
        FsProfile profile,
        TransferTimings? timings = null,
        bool dispatcherReportsClose = false)
    {
        _sessions = sessions;
        _storage = storage;
        _sources = sources;
        _store = store;
        _trust = trust;
        _notifier = notifier;
        _settings = settings;
        _lifecycle = lifecycle;
        _textCache = textCache;
        _clock = clock;
        _rng = rng;
        _profile = profile;
        _timings = timings ?? TransferTimings.Default;
        var ct = _cts.Token;
        _ = Task.Run(() => ActorAsync(ct), CancellationToken.None);
        _sessionEvents = sessions.Events.Subscribe(e =>
        {
            switch (e)
            {
                case SessionEvent.Opened o:
                    Post(new Cmd.SessionOpened(o.Session));
                    break;
                case SessionEvent.Closed c when !dispatcherReportsClose:
                    Post(new Cmd.SessionClosed(c.Session, c.Reason));
                    break;
            }
        });
    }

    public IObservableState<ValueList<TransferTaskView>> Tasks => _tasks;

    public IObservable<TransferNotice> Notices => _notices;

    /// <summary>Offering、AwaitingUser、Running、Resuming、Interrupted 的任务数（20.11）。</summary>
    public IObservableState<int> UnfinishedCount => _unfinished;

    public void Dispose()
    {
        _sessionEvents.Dispose();
        _cts.Cancel();
    }

    /// <summary>点击“发送”（14.4、14.10）：读取元数据，10 s 内建立 Session，然后创建任务并发出 FILE_OFFER。无法建立 Session 时不发送 Offer。</summary>
    public async Task<SendOfferResult> SendAsync(DeviceId peer, IReadOnlyList<SourceRef> files)
    {
        if (files.Count == 0)
        {
            return new SendOfferResult.Empty();
        }

        if (files.Count > ProtocolConstants.MaxFilesPerOffer)
        {
            return new SendOfferResult.TooMany();
        }

        var metas = files.Select(f => (Ref: f, Meta: _sources.Describe(f))).ToList();
        var bad = metas.Where(m => m.Meta is null || m.Meta.IsDirectory || (ulong)m.Meta.Size > ProtocolConstants.MaxFileSize).Select(m => m.Ref).ToList();
        if (bad.Count > 0)
        {
            return new SendOfferResult.Unreadable(new ValueList<SourceRef>(bad));
        }

        Session session;
        switch (await _sessions.OpenAsync(new Target.Device(peer)).ConfigureAwait(false))
        {
            case OpenResult.Ok ok:
                session = ok.Session;
                break;
            case OpenResult.Failed f:
                return new SendOfferResult.ConnectFailed(f.Failure);
            case OpenResult.Pairing p:
                p.Connection.Close();
                return new SendOfferResult.ConnectFailed(new OpenFailure.NotTrusted());
            default:
                throw new InvalidOperationException();
        }

        var done = new TaskCompletionSource<TransferId>(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(new Cmd.StartSend(session, [.. metas.Select(m => (m.Ref, m.Meta!))], done));
        try
        {
            return new SendOfferResult.Sent(await done.Task.ConfigureAwait(false));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // 创建任务时出现未预期的异常（已发出 StoreFailed 提示）：按未发出 Offer 处理，调用方保留待发送列表（T8）
            return new SendOfferResult.ConnectFailed(new OpenFailure.ProtocolError());
        }
    }

    /// <summary>接收方点击“接收”（15.6）：固定当前接收目录（16.3），写第一个字节之前创建目录（16.14）。</summary>
    public void Accept(TransferId id) => Post(new Cmd.Accept(id));

    /// <summary>接收方点击“拒绝”（15.3）。</summary>
    public void Reject(TransferId id) => Post(new Cmd.Reject(id));

    /// <summary>取消（18.2、18.3、18.9）。</summary>
    public void Cancel(TransferId id) => Post(new Cmd.Cancel(id));

    /// <summary>
    /// “继续”（17.4、17.10）：10 s 内重新建立 Session，之后交换 RESUME_STATE / RESUME_PLAN（接收方重算临时文件哈希不计入 10 s）。
    /// Session 建立后返回 Started；连接阶段被取消或中止时返回 NotResumable。
    /// </summary>
    public Task<ResumeResult> ResumeAsync(TransferId id)
    {
        var d = new TaskCompletionSource<ResumeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(new Cmd.Resume(id, d));
        return d.Task;
    }

    /// <summary>启动恢复（17.9、M3.2）：未结束的任务 → “已中断” / “连接已断开”，随后运行一次 TempFileJanitor，之后每小时一次（17.7）。</summary>
    public Task RestoreOnStartupAsync() => RequestAsync(d => new Cmd.Restore(d));

    /// <summary>清空记录前放弃全部未结束任务（20.5）；返回后这些任务不再出现在 Tasks 中。</summary>
    public Task AbandonAllAsync() => RequestAsync(d => new Cmd.AbandonAll(d));

    /// <summary>删除“已中断”任务的文件记录前取消整个任务（20.10）。</summary>
    public Task AbandonAsync(TransferId id) => RequestAsync(d => new Cmd.Abandon(id, d));

    /// <summary>解除配对（Q7）：对该对端全部未结束的任务按本机取消处理，并发送 TRANSFER_CANCEL(UNPAIRED)。供 PairingService.UnpairAsync 使用。</summary>
    public Task CancelPeerAsync(DeviceId peer) => RequestAsync(d => new Cmd.CancelPeer(peer, d));

    /// <summary>
    /// 删除与该对端的会话（设备列表“删除会话”，D8）：对该对端未结束的任务按本机取消处理，然后把该对端的全部任务移出 Tasks，
    /// 删除这些任务的临时文件与“以 .txt 文件发送”的缓存，并撤销它们的系统通知；已收到的文件保留。
    /// 调用方随后删除 History_Store 中该对端的记录。
    /// </summary>
    public Task ForgetPeerAsync(DeviceId peer) => RequestAsync(d => new Cmd.ForgetPeer(peer, d));

    /// <summary>立即运行一次 TempFileJanitor（测试与宿主使用）。</summary>
    public Task RunJanitorAsync() => RequestAsync(d => new Cmd.Janitor(d));

    /// <summary>分发器交来的应用消息；文件传输相关的消息返回 true。</summary>
    public bool OnMessage(Session session, ProtocolMessage msg)
    {
        if (msg is not (FileOffer or FileOfferReply or FileChunk or FileEnd or FileAck or FileResult or FileReadFailed
            or TransferCancel or ResumeRequest or ResumeState or ResumePlan))
        {
            return false;
        }

        Post(new Cmd.Inbound(session, msg));
        return true;
    }

    /// <summary>
    /// 分发器在 session 已收到的消息全部交给 OnMessage 之后调用（S3）：此后才把该 Session 上进行中的任务按断开处理。
    /// 与构造参数 dispatcherReportsClose 配合使用；重复调用无副作用。
    /// </summary>
    public void OnSessionClosed(Session session) => _ = PostClosedAsync(session);

    private async Task PostClosedAsync(Session session)
    {
        var reason = await session.Closed.ConfigureAwait(false);
        Post(new Cmd.SessionClosed(session, reason));
    }

    private async Task RequestAsync(Func<TaskCompletionSource, Cmd> make)
    {
        var d = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(make(d));
        await d.Task.ConfigureAwait(false);
    }

    private void Post(Cmd cmd) => _inbox.Writer.TryWrite(cmd);

    // ---- 命令 ----

    private abstract record Cmd
    {
        public sealed record StartSend(Session Session, IReadOnlyList<(SourceRef Ref, SourceMeta Meta)> Files, TaskCompletionSource<TransferId> Done) : Cmd
        {
            /// <summary>已创建的任务（处理中途出现异常时仍把它交给调用方，T8）。</summary>
            public TransferId? Created { get; set; }
        }

        public sealed record Accept(TransferId Id) : Cmd;

        public sealed record Reject(TransferId Id) : Cmd;

        public sealed record Cancel(TransferId Id) : Cmd;

        public sealed record Resume(TransferId Id, TaskCompletionSource<ResumeResult> Done) : Cmd;

        public sealed record ResumeOpened(TransferId Id, object Attempt, OpenResult Result, TaskCompletionSource<ResumeResult>? Done) : Cmd;

        /// <summary>接收方：上一次的写盘任务已结束、它的结果都已回到 actor，可以读取文件列表并重算哈希（T5）。</summary>
        public sealed record ResumeCapture(TransferId Id, object Attempt, Session Session) : Cmd;

        /// <summary><paramref name="Recovered"/>：按记录的最终名称找回、已改名但还没记为完成的文件（index → 提交结果，AU-D17）。</summary>
        public sealed record ResumeStateReady(
            TransferId Id,
            object Attempt,
            Session Session,
            ValueList<ResumeFileState> States,
            IReadOnlyDictionary<int, PrefixDigest> Digests,
            IReadOnlyDictionary<int, CommitResult.Ok>? Recovered = null) : Cmd;

        /// <summary>写盘任务改名之前请 actor 把最终名称写进任务记录；Ack 为 false 时不再提交（AU-D17）。</summary>
        public sealed record PlanCommit(TransferId Id, int Index, string Name, TaskCompletionSource<bool> Ack) : Cmd;

        public sealed record ResumeTimeout(TransferId Id, object Attempt) : Cmd;

        public sealed record Restore(TaskCompletionSource Done) : Cmd;

        public sealed record AbandonAll(TaskCompletionSource Done) : Cmd;

        public sealed record Abandon(TransferId Id, TaskCompletionSource Done) : Cmd;

        public sealed record CancelPeer(DeviceId Peer, TaskCompletionSource Done) : Cmd;

        public sealed record ForgetPeer(DeviceId Peer, TaskCompletionSource Done) : Cmd;

        public sealed record Janitor(TaskCompletionSource? Done) : Cmd;

        public sealed record Inbound(Session Session, ProtocolMessage Msg) : Cmd;

        public sealed record SessionOpened(Session Session) : Cmd;

        public sealed record SessionClosed(Session Session, CloseReason Reason) : Cmd;

        public sealed record OfferTimeout(TransferId Id) : Cmd;

        /// <summary>发送方读盘任务的结果。</summary>
        public sealed record SenderEvent(Sender Sender, TransferEvent Event) : Cmd;

        public sealed record SenderChecking(Sender Sender, bool On) : Cmd;

        /// <summary>接收方写盘任务的结果。</summary>
        public sealed record ReceiverEvent(Receiver Receiver, TransferEvent Event) : Cmd;

        public sealed record TempReady(Receiver Receiver, int Index, TempRef Ref) : Cmd;

        /// <summary>写盘任务结束时当前文件的哈希状态（与临时文件 Length 字节对应），供下次续传复用（T1）。</summary>
        public sealed record DigestKept(Receiver Receiver, int Index, PrefixDigest Digest) : Cmd;

        public sealed record Publish : Cmd;
    }

    /// <summary>临时文件 Ref 前 Length 字节的哈希状态；只读，使用时先 Clone。</summary>
    private sealed record PrefixDigest(TempRef Ref, long Length, IncrementalHash Hash);

    /// <summary>一个任务的运行期状态。</summary>
    private sealed class Entry(TransferTask task)
    {
        public TransferTask Task { get; set; } = task;

        public Session? Session { get; set; }

        public CancellationTokenSource? OfferTimer { get; set; }

        /// <summary>已显示文件接收请求通知（21.8）。</summary>
        public bool RequestShown { get; set; }

        /// <summary>Resuming → Running 时要先删除的临时文件（Restart），交给新的写盘任务按顺序处理。</summary>
        public List<(int Index, TempRef Ref)> PendingDeletes { get; } = [];

        public Sender? Sender { get; set; }

        public Receiver? Receiver { get; set; }

        public ProgressCalculator Progress { get; } = new();

        public bool CheckingPrefix { get; set; }

        public TransferTask? LastSaved { get; set; }

        public long LastSavedAt { get; set; } = long.MinValue / 2;

        /// <summary>当前这次续传尝试的标识（过期的结果按它丢弃）与续传前的中断原因（续传未完成时恢复，17.10）。</summary>
        public object? ResumeAttempt { get; set; }

        /// <summary>接收方准备 RESUME_STATE 的任务（等待旧写盘任务、重算哈希）；续传被中止时取消。</summary>
        public CancellationTokenSource? ResumeJob { get; set; }

        /// <summary>续传计时：连接阶段 10 s（17.10），Session 建立后为等待对方下一条续传消息的时限；本机重算哈希期间不计时（T1）。</summary>
        public CancellationTokenSource? ResumeTimer { get; set; }

        public InterruptReason? ResumeReason { get; set; }

        /// <summary>用户点击“继续”的调用方在等的结果；连接阶段结束或续传被中止时完成（T7）。</summary>
        public TaskCompletionSource<ResumeResult>? ResumeDone { get; set; }

        /// <summary>接收方正在为这条 Session 准备 RESUME_STATE；同一 Session 上重复的 RESUME_REQUEST 等它准备好后一并回复。</summary>
        public Session? PreparingOn { get; set; }

        /// <summary>
        /// 本机（接收方）发出 RESUME_STATE 的 Session；收到对应的 RESUME_PLAN 后清空（AU-L21）。
        /// 只接受对本机 RESUME_STATE 的回复：写入失败等中断之后，对方不能不经续传请求直接发计划让任务恢复写入。
        /// </summary>
        public Session? ResumeStateSentOn { get; set; }

        /// <summary>已知的临时文件前缀哈希（index → 哈希状态）：临时文件长度不变时续传不再从头重算（T1）。</summary>
        public Dictionary<int, PrefixDigest> Digests { get; } = [];

        /// <summary>上次发布的视图与生成它时的任务、“正在检查”标志（见 ViewOf）。</summary>
        public TransferTaskView? LastView { get; set; }

        public TransferTask? LastViewTask { get; set; }

        public bool LastViewChecking { get; set; }

        /// <summary>后台进度通知（21.1）。</summary>
        public long ProgressNotifiedAt { get; set; } = long.MinValue / 2;

        public bool ProgressShown { get; set; }

        /// <summary>已发出的任务级通知（中断提示）与文件级通知（完成、失败）；删除会话时撤销（D8）。</summary>
        public bool TransferNotified { get; set; }

        public HashSet<int> FilesNotified { get; } = [];

        public TransferId Id => Task.TransferId;

        public DeviceId Peer => Task.Peer;
    }

    // ---- actor ----

    private async Task ActorAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var cmd in _inbox.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    Dispatch(cmd);
                    TrimSettled();
                }
                catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    // 只有 actor 自己的令牌已取消时 OperationCanceledException 才表示关闭；端口抛出的按这一条命令失败处理（R8）
                    // 兜底（设计“处理原则”）：未预期的异常不让 actor 退出，并完成该命令的等待方（T8）
                    _notices.OnNext(new TransferNotice.StoreFailed($"internal error: {e.GetType().Name}"));
                    Release(cmd);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>处理命令时出现异常：完成该命令的等待方，调用方（含在互斥锁内等待恢复的 EngineHost.StartNetworkingAsync）不会一直等待。</summary>
    private static void Release(Cmd cmd)
    {
        switch (cmd)
        {
            case Cmd.StartSend s:
                if (s.Created is { } id)
                {
                    s.Done.TrySetResult(id);
                }
                else
                {
                    s.Done.TrySetException(new InvalidOperationException("start send failed"));
                }

                break;
            case Cmd.Resume r:
                r.Done.TrySetResult(new ResumeResult.NotResumable());
                break;
            case Cmd.ResumeOpened ro:
                ro.Done?.TrySetResult(new ResumeResult.NotResumable());
                break;
            case Cmd.Restore re:
                re.Done.TrySetResult();
                break;
            case Cmd.AbandonAll aa:
                aa.Done.TrySetResult();
                break;
            case Cmd.Abandon ab:
                ab.Done.TrySetResult();
                break;
            case Cmd.CancelPeer cp:
                cp.Done.TrySetResult();
                break;
            case Cmd.ForgetPeer fp:
                fp.Done.TrySetResult();
                break;
            case Cmd.Janitor j:
                j.Done?.TrySetResult();
                break;
        }
    }

    private Entry? Find(TransferId id) => _entries.TryGetValue(id, out var e) ? e : null;

    private void Dispatch(Cmd cmd)
    {
        switch (cmd)
        {
            case Cmd.StartSend s:
                StartSend(s);
                break;
            case Cmd.Accept a:
                if (Find(a.Id) is { } ea && ea.Task.Direction == Direction.Receive && ea.Task.State == TaskState.AwaitingUser)
                {
                    AcceptNow(ea);
                }

                break;
            case Cmd.Reject r:
                if (Find(r.Id) is { } er)
                {
                    Step(er, new TransferEvent.UserRejected());
                }

                break;
            case Cmd.Cancel c:
                if (Find(c.Id) is { } ec)
                {
                    LocalCancel(ec, TransferCancelReason.User);
                }

                break;
            case Cmd.Resume rs:
                StartResumeByUser(rs);
                break;
            case Cmd.ResumeOpened ro:
                OnResumeOpened(ro);
                break;
            case Cmd.ResumeCapture rc:
                OnResumeCapture(rc);
                break;
            case Cmd.ResumeStateReady rr:
                OnResumeStateReady(rr);
                break;
            case Cmd.PlanCommit pc:
                OnPlanCommit(pc);
                break;
            case Cmd.ResumeTimeout rt:
                if (Find(rt.Id) is { } et && ReferenceEquals(et.ResumeAttempt, rt.Attempt) && et.Task.State == TaskState.Resuming)
                {
                    // 连接阶段到期：10 s 内未能重新建立 Session，调用方显示无法连接的提示（17.10）；
                    // Session 建立之后到期：对方没有回应续传消息。两种情况都回到“已中断”并保留临时文件
                    var timedOut = et.ResumeDone;
                    et.ResumeDone = null;
                    et.ResumeAttempt = null;
                    Step(et, new TransferEvent.ResumeFailed(et.ResumeReason ?? InterruptReason.PeerUnresponsive));

                    // 先更新状态再完成：调用方拿到结果时任务已是“已中断”
                    timedOut?.TrySetResult(new ResumeResult.ConnectFailed(new OpenFailure.Timeout()));
                }

                break;
            case Cmd.Restore re:
                Restore();
                re.Done.TrySetResult();
                break;
            case Cmd.AbandonAll aa:
                foreach (var e in _entries.Values.ToList())
                {
                    if (!e.Task.State.IsTerminal())
                    {
                        LocalCancel(e, TransferCancelReason.User);
                    }
                }

                foreach (var e in _entries.Values.ToList())
                {
                    Dispose(e);
                }

                _entries.Clear();
                _settled.Clear();
                Publish();
                aa.Done.TrySetResult();
                break;
            case Cmd.Abandon ab:
                if (Find(ab.Id) is { } eb)
                {
                    LocalCancel(eb, TransferCancelReason.User);
                }

                ab.Done.TrySetResult();
                break;
            case Cmd.CancelPeer cp:
                foreach (var e in _entries.Values.Where(x => x.Peer == cp.Peer && !x.Task.State.IsTerminal()).ToList())
                {
                    LocalCancel(e, TransferCancelReason.Unpaired);
                }

                cp.Done.TrySetResult();
                break;
            case Cmd.ForgetPeer fp:
                ForgetPeerNow(fp.Peer);
                fp.Done.TrySetResult();
                break;
            case Cmd.Janitor j:
                RunJanitor();
                j.Done?.TrySetResult();
                break;
            case Cmd.Inbound ib:
                Inbound(ib.Session, ib.Msg);
                break;
            case Cmd.SessionOpened so:
                DeliverPendingCancels(so.Session);
                break;
            case Cmd.SessionClosed sc:
                if (sc.Reason.ToInterruptReason() is { } reason)
                {
                    foreach (var e in _entries.Values.ToList())
                    {
                        if (ReferenceEquals(e.Session, sc.Session) && !e.Task.State.IsTerminal())
                        {
                            Step(e, new TransferEvent.Disconnected(reason));
                        }
                    }
                }

                break;
            case Cmd.OfferTimeout ot:
                if (Find(ot.Id) is { } eo)
                {
                    Step(eo, new TransferEvent.OfferTimedOut());
                }

                break;
            case Cmd.SenderEvent se:
                if (EntryOf(se.Sender) is { } es)
                {
                    Step(es, se.Event);
                }

                break;
            case Cmd.SenderChecking sch:
                if (EntryOf(sch.Sender) is { } esc)
                {
                    esc.CheckingPrefix = sch.On;
                    Publish();
                }

                break;
            case Cmd.ReceiverEvent rev:
                OnReceiverEvent(rev);
                break;
            case Cmd.TempReady tr:
                if (EntryOf(tr.Receiver) is { } etr)
                {
                    var pos = IndexOfFile(etr.Task, tr.Index);
                    if (pos >= 0 && etr.Task.Files[pos].TempRef != tr.Ref)
                    {
                        etr.Task = WithFile(etr.Task, pos, etr.Task.Files[pos] with { TempRef = tr.Ref });
                        Save(etr, force: true);
                    }
                }

                break;
            case Cmd.DigestKept dk:
                if (Find(dk.Receiver.Id) is { } edk && !edk.Task.State.IsTerminal()
                    && IndexOfFile(edk.Task, dk.Index) is var dpos and >= 0 && !edk.Task.Files[dpos].State.IsTerminal())
                {
                    if (edk.Digests.TryGetValue(dk.Index, out var replaced) && !ReferenceEquals(replaced, dk.Digest))
                    {
                        DisposeDigest(replaced, edk.Receiver?.Job);
                    }

                    edk.Digests[dk.Index] = dk.Digest;
                }
                else
                {
                    dk.Digest.Hash.Dispose(); // 不再需要：写盘任务交回的是副本
                }

                break;
            case Cmd.Publish:
                _publishScheduled = false;
                Publish();
                break;
        }
    }

    private Entry? EntryOf(Sender s) => Find(s.Id) is { } e && ReferenceEquals(e.Sender, s) ? e : null;

    private Entry? EntryOf(Receiver r) => Find(r.Id) is { } e && ReferenceEquals(e.Receiver, r) ? e : null;

    private static int IndexOfFile(TransferTask t, int index)
    {
        for (var i = 0; i < t.Files.Count; i++)
        {
            if (t.Files[i].Index == index)
            {
                return i;
            }
        }

        return -1;
    }

    private static TransferTask WithFile(TransferTask t, int pos, TransferFile f) =>
        t with { Files = new ValueList<TransferFile>(t.Files.Select((x, i) => i == pos ? f : x)) };

    // ---- 发送方：创建任务与 Offer ----

    private void StartSend(Cmd.StartSend cmd)
    {
        TransferId id;
        do
        {
            id = new TransferId(Bytes16.Of(_rng.NextBytes(16)));
        }
        while (_entries.ContainsKey(id));

        // 文件名中的孤立代理项无法编码为 UTF-8（AU-L2）：替换为 U+FFFD，否则 FILE_OFFER 编码失败
        var files = new ValueList<TransferFile>(cmd.Files.Select((f, i) =>
            new TransferFile(id, i, 0, TextRules.ReplaceUnpaired(f.Meta.Name), f.Meta.Size, f.Meta.Mime, f.Meta.Mtime, FileState.Waiting, SourceRef: f.Ref)));
        var peer = cmd.Session.Peer.DeviceId;
        var task = new TransferTask(id, peer, PeerName(peer, cmd.Session), Direction.Send, TaskState.Offering, null, null, _clock.RecordNow(), _clock.WallMs(), files);
        var e = new Entry(task) { Session = cmd.Session };
        _entries[id] = e;
        cmd.Created = id;
        Save(e, force: true);
        var offer = new FileOffer(id, new ValueList<FileEntry>(files.Select(f => new FileEntry(f.OriginalName, (ulong)f.Size, f.Mime, f.Mtime))));
        e.OfferTimer = StartTimer(_timings.SenderOfferMs, () => new Cmd.OfferTimeout(id));
        Publish();
        if (!cmd.Session.Send(offer))
        {
            Step(e, new TransferEvent.Disconnected(InterruptReason.PeerClosed));
        }

        cmd.Done.TrySetResult(id);
    }

    // ---- 收到的消息 ----

    private void Inbound(Session session, ProtocolMessage msg)
    {
        if (msg is FileOffer offer)
        {
            // S3：Session 关闭之后才分发到的 Offer 不创建任务（发送方已按“连接已断开”结束）
            if (session.IsOpen)
            {
                OnOffer(session, offer);
            }

            return;
        }

        TransferId id;
        switch (msg)
        {
            case FileOfferReply m: id = m.TransferId; break;
            case FileChunk m: id = m.TransferId; break;
            case FileEnd m: id = m.TransferId; break;
            case FileAck m: id = m.TransferId; break;
            case FileResult m: id = m.TransferId; break;
            case FileReadFailed m: id = m.TransferId; break;
            case TransferCancel m: id = m.TransferId; break;
            case ResumeRequest m: id = m.TransferId; break;
            case ResumeState m: id = m.TransferId; break;
            case ResumePlan m: id = m.TransferId; break;
            default: return;
        }

        // 只有该任务的对端才能操作它
        var e = Find(id);
        if (e is not null && e.Peer != session.Peer.DeviceId)
        {
            e = null;
        }

        if (e is null)
        {
            // R6：已移出内存（T6）或应用重启过的已结束任务，按 TaskStore 中的记录回复续传请求，与内存中已结束的任务相同
            if (msg is ResumeRequest && _store.Get(id) is { } stored && stored.Peer == session.Peer.DeviceId && stored.State.IsTerminal())
            {
                AnswerSettled(session, stored, msg);
                return;
            }

            // E3：未知任务的 FILE_*、RESUME_* 回复 UNKNOWN_TRANSFER；TRANSFER_CANCEL、FILE_ACK、FILE_RESULT、FILE_OFFER_REPLY 忽略
            if (msg is FileChunk or FileEnd or FileReadFailed or ResumeRequest or ResumeState or ResumePlan)
            {
                session.Send(new TransferCancel(id, TransferCancelReason.UnknownTransfer));
            }

            return;
        }

        if (e.Task.State.IsTerminal())
        {
            AnswerSettled(session, e.Task, msg);
            return;
        }

        var same = ReferenceEquals(e.Session, session);
        switch (msg)
        {
            case FileOfferReply m when same:
                Step(e, new TransferEvent.OfferReplied(m.Decision));
                break;
            case FileAck m when same:
                e.Sender?.OnAck((int)m.FileIndex, (long)m.Persisted);
                Step(e, new TransferEvent.AckReceived((int)m.FileIndex, (long)m.Persisted));
                break;
            case FileResult m when same:
                Step(e, new TransferEvent.ResultReceived((int)m.FileIndex, m.Status, m.Detail));
                break;
            case TransferCancel m:
                Step(e, new TransferEvent.PeerCancelled(m.Reason));
                break;
            case FileChunk or FileEnd or FileReadFailed when same:
                OnWireFileMessage(e, session, msg);
                break;
            // 已关闭的 Session 上的续传请求不再开始交换（回复无法送达）
            case ResumeRequest when session.IsOpen:
                OnResumeRequest(e, session);
                break;
            case ResumeState m when session.IsOpen:
                OnResumeState(e, session, m);
                break;
            case ResumePlan m:
                OnResumePlan(e, session, m);
                break;
        }
    }

    private void OnOffer(Session session, FileOffer offer)
    {
        var peer = session.Peer.DeviceId;
        if (_entries.ContainsKey(offer.TransferId))
        {
            return; // 重复的 Offer
        }

        // AU-L19：已结束的任务不一定还在内存中，transfer_id 也要和数据库中的记录比对。以前对方重用旧的 transfer_id 时，
        // 新任务会覆盖数据库中的旧记录（含已接收文件的记录）。正常的发送方每次随机生成，不会重用；与内存中的重复同样忽略
        if (_store.Get(offer.TransferId) is not null)
        {
            return;
        }

        // AU-M4：同一对端未结束的接收任务数有上限；超出时直接拒绝，不建任务、不写库。
        // RV-M2：已中断的任务同样计入（以前只算等待确认、传输中和续传中，开启自动接收时，接受后断开就能让任务无限累积）
        var unfinished = _entries.Values.Count(x => x.Task.Peer == peer && x.Task.Direction == Direction.Receive && !x.Task.State.IsTerminal());
        if (unfinished >= MaxUnfinishedReceivesPerPeer)
        {
            session.Send(new FileOfferReply(offer.TransferId, OfferDecision.Reject));
            return;
        }

        // RV-M2：同一对端每分钟最多新建 MaxNewReceivesPerWindow 个接收任务。只限制同时存在的任务数时，
        // 对方发完 Offer 立即取消或断开，名额马上释放，每个 Offer 仍会写库
        var createdAt = _clock.MonotonicMs();
        if (!_recentReceiveCreations.TryGetValue(peer, out var recent))
        {
            recent = new Queue<long>();
            _recentReceiveCreations[peer] = recent;
        }

        while (recent.Count > 0 && createdAt - recent.Peek() >= NewReceiveWindowMs)
        {
            recent.Dequeue();
        }

        if (recent.Count >= MaxNewReceivesPerWindow)
        {
            session.Send(new FileOfferReply(offer.TransferId, OfferDecision.Reject));
            return;
        }

        var dir = _settings.Current().ReceiveDirectory;
        var autoAccept = _trust.Get(peer)?.AutoAccept == true;
        var decision = OfferPrecheck.Decide(offer, _storage.Probe(dir), _storage.FreeSpace(dir), autoAccept);
        if (decision is PrecheckDecision.Reject { Reply: OfferDecision.InvalidOffer })
        {
            session.Send(new FileOfferReply(offer.TransferId, OfferDecision.InvalidOffer)); // 不创建任务（E3）
            return;
        }

        if (decision is PrecheckDecision.Reject pre)
        {
            // AU-M4：预检拒绝的任务会写库供界面显示；同一对端、同一原因连续发来时每个间隔内只记录 1 个，其余只回复，防止写满存储
            var now = _clock.MonotonicMs();
            var key = (peer, pre.Reply);
            if (_lastPrecheckRecord.TryGetValue(key, out var last) && now - last < PrecheckRecordIntervalMs)
            {
                session.Send(new FileOfferReply(offer.TransferId, pre.Reply));
                return;
            }

            _lastPrecheckRecord[key] = now;
        }

        recent.Enqueue(createdAt);

        var files = new ValueList<TransferFile>(offer.Files.Select((f, i) =>
            new TransferFile(offer.TransferId, i, 0, f.Name, (long)f.Size, f.Mime, f.Mtime, FileState.Waiting)));
        var state = decision is PrecheckDecision.Reject rj
            ? (rj.Reply == OfferDecision.NoSpace ? TaskState.NoSpace : TaskState.CannotSave)
            : TaskState.AwaitingUser;
        var task = new TransferTask(offer.TransferId, peer, PeerName(peer, session), Direction.Receive, state, null, null, _clock.RecordNow(), _clock.WallMs(), files);
        var e = new Entry(task) { Session = session };
        _entries[offer.TransferId] = e;
        if (state.IsTerminal())
        {
            _settled[offer.TransferId] = true;
        }

        Save(e, force: true);
        switch (decision)
        {
            case PrecheckDecision.Reject r:
                session.Send(new FileOfferReply(offer.TransferId, r.Reply));
                break;
            case PrecheckDecision.AutoAccept:
                AcceptNow(e);
                return;
            default:
                e.OfferTimer = StartTimer(_timings.ReceiverOfferMs, () => new Cmd.OfferTimeout(offer.TransferId));
                if (_lifecycle.Background.Value)
                {
                    _notifier.Request(new NotifyKey.Transfer(offer.TransferId), task.PeerName, RequestKind.FileOffer, files.Count);
                    RememberNotified(task.Peer, new NotifyKey.Transfer(offer.TransferId));
                    e.RequestShown = true;
                }

                break;
        }

        Publish();
    }

    private void AcceptNow(Entry e)
    {
        var dir = _settings.Current().ReceiveDirectory;
        Step(e, new TransferEvent.UserAccepted(dir, _storage.EnsureDirectory(dir)));
    }

    // ---- 接收方：数据 ----

    private void OnWireFileMessage(Entry e, Session session, ProtocolMessage msg)
    {
        var rx = e.Receiver;
        if (e.Task.Direction != Direction.Receive || e.Task.State != TaskState.Running || rx is null)
        {
            return;
        }

        var index = msg switch
        {
            FileChunk m => (int)m.FileIndex,
            FileEnd m => (int)m.FileIndex,
            FileReadFailed m => (int)m.FileIndex,
            _ => -1,
        };
        var pos = IndexOfFile(e.Task, index);
        if (pos < 0 || pos > rx.WirePos)
        {
            Violation(session, $"file index {index} out of order");
            return;
        }

        if (pos < rx.WirePos)
        {
            return; // 已结束的文件仍在途的数据（如判定校验失败之后）
        }

        switch (msg)
        {
            case FileChunk m:
            {
                var n = (long)m.Data.Length;
                switch (CheckChunk((long)m.Offset, rx.Expected, Interlocked.Read(ref rx.Queued), n, _timings.WindowBytes, e.Task.Files[pos].Size))
                {
                    case ChunkVerdict.OffsetMismatch:
                        Violation(session, $"offset {m.Offset} != {rx.Expected}");
                        return;
                    case ChunkVerdict.WindowExceeded:
                        Violation(session, "window exceeded");
                        return;
                    case ChunkVerdict.BeyondSize:
                        // 已接收字节数超过 size 时立即判定 CHECKSUM_FAILED（规范第 14 节）：超出的数据不写盘，
                        // 按写入后的长度交给归约器，与写盘后发现超长走同一条路径（删除临时文件、回复 FILE_RESULT）
                        Step(e, new TransferEvent.ChunkWritten(index, rx.Expected + n, _clock.LocalNow(), _clock.WallMs()));
                        return;
                }

                rx.Expected += n;
                Interlocked.Add(ref rx.Queued, n);
                rx.Submit(new WriteCmd.Chunk(index, (long)m.Offset, m.Data));
                break;
            }

            case FileEnd m:
                rx.Submit(new WriteCmd.End(index, m.Sha256, rx.StartOf.GetValueOrDefault(index)));
                AdvanceWire(e, rx, pos + 1);
                break;
            case FileReadFailed:
                rx.Dropped[index] = true;
                rx.Submit(new WriteCmd.PeerReadFailed(index));
                AdvanceWire(e, rx, pos + 1);
                break;
        }
    }

    /// <summary>把接收方的“线上当前文件”移到 from 起第一个未结束的文件。</summary>
    private static void AdvanceWire(Entry e, Receiver rx, int from)
    {
        var p = from;
        while (p < e.Task.Files.Count && e.Task.Files[p].State.IsTerminal())
        {
            p++;
        }

        rx.WirePos = p;
        rx.Expected = p < e.Task.Files.Count ? rx.StartOf.GetValueOrDefault(e.Task.Files[p].Index) : 0;
    }

    private static void Violation(Session session, string detail) => session.Connection.Close(new CloseReason.ProtocolError(detail));

    private void OnReceiverEvent(Cmd.ReceiverEvent cmd)
    {
        if (Find(cmd.Receiver.Id) is not { } e)
        {
            return;
        }

        if (e.Task.State == TaskState.Running)
        {
            // 传输中只接受当前写盘任务的结果（续传前已等旧的写盘任务结束，见 PrepareResumeState）
            if (ReferenceEquals(e.Receiver, cmd.Receiver))
            {
                Step(e, cmd.Event);
            }

            return;
        }

        // 写盘任务的提交结果晚于断开、取消或新一轮续传到达（T5）：文件已经以最终名称保存，只要它在当前任务中尚未结束，
        // 就按已完成记录（否则续传会把它再收一遍，取消后文件也会留在记录之外）
        if (cmd.Event is TransferEvent.VerifyDone { Outcome: VerifyOutcome.Committed } vd)
        {
            MarkCommitted(e, vd);
        }
    }

    /// <summary>在归约器之外把文件记为已完成（任务不在传输中时到达的提交结果，或续传时找回的文件）。</summary>
    private void MarkCommitted(Entry e, TransferEvent.VerifyDone vd)
    {
        if (vd.Outcome is not VerifyOutcome.Committed o)
        {
            return;
        }

        var pos = IndexOfFile(e.Task, vd.Index);
        if (pos < 0 || e.Task.Files[pos].State.IsTerminal())
        {
            return;
        }

        var before = e.Task;
        var f = before.Files[pos];
        e.Task = WithFile(before, pos, f with { State = FileState.Completed, Persisted = f.Size, FinalName = o.FinalName, FullPath = o.FullPath, StoredRef = o.StoredRef });
        if (e.Digests.Remove(vd.Index, out var finished))
        {
            DisposeDigest(finished, e.Receiver?.Job);
        }

        AfterStep(e, before, vd);
    }

    /// <summary>把写盘任务选定的最终名称写进任务记录并立即保存（AU-D17）；任务已不在或文件已结束时不再提交。</summary>
    private void OnPlanCommit(Cmd.PlanCommit cmd)
    {
        var e = Find(cmd.Id);
        var pos = e is null ? -1 : IndexOfFile(e.Task, cmd.Index);

        // RV-D3：任务已结束（取消、对方取消等）时同样不再提交。取消不改变文件状态，以前只看文件状态，
        // 校验期间取消时文件仍会改名并留在接收目录中（18.3 要求删除未完成的文件）
        if (e is null || pos < 0 || e.Task.State.IsTerminal() || e.Task.Files[pos].State.IsTerminal())
        {
            cmd.Ack.TrySetResult(false);
            return;
        }

        e.Task = WithFile(e.Task, pos, e.Task.Files[pos] with { FinalName = cmd.Name });
        Save(e, force: true);
        cmd.Ack.TrySetResult(true);
    }

    // ---- 续传 ----
    //
    // 计时（T1）：用户点击“继续”后 10 s 内必须重新建立 Session（17.10）；Session 建立之后，等待对方下一条续传消息
    // （RESUME_STATE / RESUME_PLAN）的时限为 ResumeStepMs，发送方等待 RESUME_STATE 时按接收方待重算哈希的字节数延长；
    // 接收方本机重算临时文件哈希期间不计时，续传被中止时取消重算。

    private void StartResumeByUser(Cmd.Resume cmd)
    {
        var e = Find(cmd.Id);
        if (e is null || e.Task.State != TaskState.Interrupted)
        {
            cmd.Done.TrySetResult(new ResumeResult.NotResumable());
            return;
        }

        e.ResumeReason = e.Task.Interrupt?.Reason;
        StepWith(e, new TransferEvent.ResumeRequested(), f =>
        {
            if (f is TransferEffect.StartResume)
            {
                OpenForResume(e, cmd.Done);
            }
            else
            {
                Execute(e, f);
            }
        });
        if (e.Task.State != TaskState.Resuming)
        {
            cmd.Done.TrySetResult(new ResumeResult.NotResumable());
        }
    }

    /// <summary>用户点击“继续”：在 10 s 预算内重新建立 Session。连接任务不随续传中止而取消，它的结果按 attempt 丢弃。</summary>
    private void OpenForResume(Entry e, TaskCompletionSource<ResumeResult>? done)
    {
        var attempt = new object();
        var id = e.Id;
        var peer = e.Peer;
        e.ResumeAttempt = attempt;
        e.ResumeDone = done;
        ArmResumeTimer(e, attempt, _timings.ResumeMs);
        _ = Task.Run(
            async () =>
            {
                OpenResult r;
                try
                {
                    r = await _sessions.OpenAsync(new Target.Device(peer)).ConfigureAwait(false);
                }
                catch (Exception x) when (x is not OperationCanceledException)
                {
                    r = new OpenResult.Failed(new OpenFailure.Unreachable());
                }

                Post(new Cmd.ResumeOpened(id, attempt, r, done));
            },
            CancellationToken.None);
    }

    private void ArmResumeTimer(Entry e, object attempt, long ms)
    {
        CancelTimer(e.ResumeTimer);
        var id = e.Id;
        e.ResumeTimer = StartTimer(ms, () => new Cmd.ResumeTimeout(id, attempt));
    }

    private static void StopResumeTimer(Entry e)
    {
        CancelTimer(e.ResumeTimer);
        e.ResumeTimer = null;
    }

    /// <summary>发送方等待 RESUME_STATE 的时限：接收方先要重算未完成文件的临时文件哈希（长度最多为已确认字节数加一个窗口）。</summary>
    private long StateWaitMs(Entry e)
    {
        var bytes = e.Task.Files.Where(f => !f.State.IsTerminal()).Sum(f => Math.Min(f.Size, f.Persisted + _timings.WindowBytes));
        return _timings.ResumeStepMs + (bytes / Math.Max(1, _timings.PrefixHashBytesPerSec) * 1000);
    }

    private void OnResumeOpened(Cmd.ResumeOpened cmd)
    {
        var e = Find(cmd.Id);
        if (e is null || !ReferenceEquals(e.ResumeAttempt, cmd.Attempt) || e.Task.State != TaskState.Resuming)
        {
            (cmd.Result as OpenResult.Pairing)?.Connection.Close();
            cmd.Done?.TrySetResult(new ResumeResult.NotResumable());
            return;
        }

        e.ResumeDone = null;
        switch (cmd.Result)
        {
            case OpenResult.Ok ok:
                // Session 已重新建立：10 s 预算到此为止（17.10）
                StopResumeTimer(e);
                e.Session = ok.Session;
                if (e.Task.Direction == Direction.Send)
                {
                    if (!ok.Session.Send(new ResumeRequest(e.Id)))
                    {
                        Step(e, new TransferEvent.Disconnected(InterruptReason.PeerClosed));
                    }
                    else
                    {
                        ArmResumeTimer(e, cmd.Attempt, StateWaitMs(e));
                    }
                }
                else
                {
                    PrepareResumeState(e, ok.Session, cmd.Attempt);
                }

                cmd.Done?.TrySetResult(new ResumeResult.Started());
                break;
            case OpenResult.Failed f:
                Step(e, new TransferEvent.ResumeFailed(e.ResumeReason ?? InterruptReason.PeerUnresponsive));
                cmd.Done?.TrySetResult(new ResumeResult.ConnectFailed(f.Failure));
                break;
            case OpenResult.Pairing p:
                p.Connection.Close();
                Step(e, new TransferEvent.ResumeFailed(e.ResumeReason ?? InterruptReason.PeerUnresponsive));
                cmd.Done?.TrySetResult(new ResumeResult.ConnectFailed(new OpenFailure.NotTrusted()));
                break;
        }
    }

    /// <summary>
    /// 任务仍按“传输中”绑定在已关闭的旧 Session 上，而对方已在新的 Session 上发来续传消息（旧 Session 的关闭还没处理到）：
    /// 先按断开处理，再按“已中断”响应。
    /// </summary>
    private void DetachStale(Entry e, Session session)
    {
        if (e.Task.State == TaskState.Running && !ReferenceEquals(e.Session, session) && e.Session is not { IsOpen: true })
        {
            Step(e, new TransferEvent.Disconnected(InterruptReason.PeerClosed));
        }
    }

    /// <summary>对方发来 RESUME_REQUEST：本机是接收方，回复 RESUME_STATE（17.4，不需要再次确认）。</summary>
    private void OnResumeRequest(Entry e, Session session)
    {
        if (e.Task.Direction != Direction.Receive)
        {
            return;
        }

        DetachStale(e, session);
        if (e.Task.State == TaskState.Interrupted)
        {
            e.ResumeReason = e.Task.Interrupt?.Reason;
            var attempt = new object();
            e.ResumeAttempt = attempt;
            e.Session = session;
            StepWith(e, new TransferEvent.ResumeRequested(), f =>
            {
                if (f is not TransferEffect.StartResume)
                {
                    Execute(e, f);
                }
            });
            PrepareResumeState(e, session, attempt);
        }
        else if (e.Task.State == TaskState.Resuming)
        {
            // 正在为这条 Session 准备 RESUME_STATE：准备好后一并回复
            if (ReferenceEquals(e.PreparingOn, session))
            {
                return;
            }

            // 双方同时点击“继续”，或对方重发了请求：用对方的这条 Session 回复
            var attempt = new object();
            e.ResumeAttempt = attempt;
            e.Session = session;
            e.ResumeDone?.TrySetResult(new ResumeResult.Started());
            e.ResumeDone = null;
            PrepareResumeState(e, session, attempt);
        }
    }

    /// <summary>
    /// 接收方准备 RESUME_STATE：先等上一次的写盘任务写完已收到的数据、它的结果（如迟到的提交）回到 actor（T5），
    /// 再读取文件列表并在线程池上重算临时文件哈希。本机计算期间不计时。
    /// </summary>
    private void PrepareResumeState(Entry e, Session session, object attempt)
    {
        StopResumeTimer(e);
        CancelTimer(e.ResumeJob);
        e.CheckingPrefix = true;
        e.PreparingOn = session;
        Publish();
        var previous = e.Receiver?.Job;
        var id = e.Id;
        var job = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        e.ResumeJob = job;
        var ct = job.Token;
        _ = Task.Run(
            async () =>
            {
                try
                {
                    if (previous is not null)
                    {
                        // 旧写盘任务出错结束也不影响续传（T2）
                        await previous.WaitAsync(ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    }

                    if (!ct.IsCancellationRequested)
                    {
                        Post(new Cmd.ResumeCapture(id, attempt, session));
                    }
                }
                finally
                {
                    job.Dispose();
                }
            },
            CancellationToken.None);
    }

    private void OnResumeCapture(Cmd.ResumeCapture cmd)
    {
        if (Find(cmd.Id) is not { } e || !ReferenceEquals(e.ResumeAttempt, cmd.Attempt) || e.Task.State != TaskState.Resuming)
        {
            return;
        }

        var files = e.Task.Files;
        var known = new Dictionary<int, PrefixDigest>(e.Digests);
        var dir = e.Task.ReceiveDir;
        var job = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        e.ResumeJob = job;
        var ct = job.Token;
        _ = Task.Run(
            () =>
            {
                var digests = new Dictionary<int, PrefixDigest>();
                var recovered = new Dictionary<int, CommitResult.Ok>();
                var posted = false;
                try
                {
                    var states = new List<ResumeFileState>(files.Count);
                    foreach (var f in files)
                    {
                        var u = (uint)f.Index;
                        if (f.State.IsTerminal())
                        {
                            states.Add(new ResumeFileState(u, f.State == FileState.Completed ? ResumeFileStatus.Completed : ResumeFileStatus.Terminal, 0));
                            continue;
                        }

                        if (dir is not null && ClaimCommitted(dir, f) is { } claimed)
                        {
                            recovered[f.Index] = claimed;
                            states.Add(new ResumeFileState(u, ResumeFileStatus.Completed, 0));
                            continue;
                        }

                        var d = f.TempRef is { } temp ? PrefixOf(temp, known.GetValueOrDefault(f.Index), ct) : null;
                        if (d is null)
                        {
                            states.Add(new ResumeFileState(u, ResumeFileStatus.None, 0));
                        }
                        else
                        {
                            digests[f.Index] = d;
                            states.Add(new ResumeFileState(u, ResumeFileStatus.Partial, (ulong)d.Length));
                        }
                    }

                    Post(new Cmd.ResumeStateReady(cmd.Id, cmd.Attempt, cmd.Session, new ValueList<ResumeFileState>(states), digests, recovered));
                    posted = true;
                }
                catch (OperationCanceledException)
                {
                }
                finally
                {
                    if (!posted)
                    {
                        // 没有交给 actor：释放本次新算出的哈希状态（沿用的已知状态仍归 Digests 所有）
                        foreach (var (index, d) in digests)
                        {
                            if (!ReferenceEquals(d, known.GetValueOrDefault(index)))
                            {
                                d.Hash.Dispose();
                            }
                        }
                    }

                    job.Dispose();
                }
            },
            CancellationToken.None);
    }

    /// <summary>临时文件 r 全部内容的哈希：长度与已知的哈希状态一致时直接复用，否则从头重算；读不出时为 null（E4：按 None 处理）。</summary>
    private PrefixDigest? PrefixOf(TempRef r, PrefixDigest? known, CancellationToken ct)
    {
        if (known is not null && known.Ref == r)
        {
            long? length;
            try
            {
                length = _storage.Length(r);
            }
            catch (Exception x) when (x is not OperationCanceledException)
            {
                length = null;
            }

            if (length == known.Length)
            {
                return known;
            }
        }

        return HashTemp(r, null, ct) is { } h ? new PrefixDigest(r, h.Length, h.Hash) : null;
    }

    /// <summary>
    /// 释放不再使用的续传哈希状态。写盘任务持有 Digests 的副本、可能仍在从中复制，<paramref name="job"/> 未结束时等它结束再释放。
    /// </summary>
    private static void DisposeDigest(PrefixDigest d, Task? job)
    {
        if (job is null || job.IsCompleted)
        {
            d.Hash.Dispose();
            return;
        }

        _ = job.ContinueWith(_ => d.Hash.Dispose(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>
    /// 找回已改名、但还没记为完成的文件（AU-D17）：任务记录中有改名前写入的最终名称，接收目录里有这个名称、
    /// 长度与文件大小相同的已提交文件，且临时文件已不在（引用与找到的文件相同时也算）。
    /// 以前续传会把整个文件再收一遍，另存为 “name (1)”。查询失败时按找不到处理。
    /// RV-D1：临时文件本身就是最终文件时（Android 的 MediaStore），先按临时引用判断它是否已提交，与 Kotlin 侧相同。
    /// </summary>
    private CommitResult.Ok? ClaimCommitted(DirRef dir, TransferFile f)
    {
        try
        {
            // 临时文件已不是待定项本身就说明提交过，不要求记录中有最终名称
            if (f.TempRef is { } t && _storage.CommittedTemp(t) is { } self)
            {
                return self.Length == f.Size ? self.Result : null;
            }

            if (f.FinalName is not { } planned || _storage.FindCommitted(dir, planned) is not { } found || found.Length != f.Size)
            {
                return null;
            }

            if (f.TempRef is { } temp && temp.Value != found.Result.StoredRef.Value && _storage.Length(temp) is not null)
            {
                return null;
            }

            return found.Result;
        }
        catch (Exception x) when (x is not OperationCanceledException)
        {
            return null;
        }
    }

    private void OnResumeStateReady(Cmd.ResumeStateReady cmd)
    {
        var e = Find(cmd.Id);
        if (e is null || !ReferenceEquals(e.ResumeAttempt, cmd.Attempt) || e.Task.State != TaskState.Resuming)
        {
            // 过期的结果：释放其中新算出的哈希状态（仍在 Digests 中的归 Digests 所有）
            foreach (var (index, d) in cmd.Digests)
            {
                if (e is null || !ReferenceEquals(d, e.Digests.GetValueOrDefault(index)))
                {
                    DisposeDigest(d, e?.Receiver?.Job);
                }
            }

            return;
        }

        e.CheckingPrefix = false;
        e.PreparingOn = null;
        foreach (var (index, old) in e.Digests)
        {
            if (!ReferenceEquals(old, cmd.Digests.GetValueOrDefault(index)))
            {
                DisposeDigest(old, e.Receiver?.Job); // 本次不再沿用
            }
        }

        e.Digests.Clear();
        foreach (var (index, d) in cmd.Digests)
        {
            e.Digests[index] = d;
        }

        foreach (var (index, r) in cmd.Recovered ?? new Dictionary<int, CommitResult.Ok>())
        {
            MarkCommitted(e, new TransferEvent.VerifyDone(index, new VerifyOutcome.Committed(r.FinalName, r.FullPath, r.StoredRef)));
        }

        Publish();
        if (!cmd.Session.Send(new ResumeState(e.Id, cmd.States)))
        {
            Step(e, new TransferEvent.Disconnected(InterruptReason.PeerClosed));
        }
        else
        {
            e.ResumeStateSentOn = cmd.Session;
            ArmResumeTimer(e, cmd.Attempt, _timings.ResumeStepMs);
        }
    }

    /// <summary>本机是发送方：收到 RESUME_STATE，由 ResumePlanner 生成计划（17.4、17.5）。</summary>
    private void OnResumeState(Entry e, Session session, ResumeState msg)
    {
        if (e.Task.Direction != Direction.Send)
        {
            return;
        }

        DetachStale(e, session);
        if (e.Task.State == TaskState.Interrupted)
        {
            // 接收方点击了“继续”（或本机等待超时之后 RESUME_STATE 才到达）
            e.ResumeReason = e.Task.Interrupt?.Reason;
            StepWith(e, new TransferEvent.ResumeRequested(), f =>
            {
                if (f is not TransferEffect.StartResume)
                {
                    Execute(e, f);
                }
            });
        }

        if (e.Task.State != TaskState.Resuming)
        {
            return;
        }

        StopResumeTimer(e);
        e.ResumeAttempt = null;
        e.ResumeDone?.TrySetResult(new ResumeResult.Started());
        e.ResumeDone = null;
        e.Session = session;
        var stats = e.Task.Files.Select(f => f.SourceRef is { } r ? _sources.Stat(r) : null).ToList();
        Step(e, new TransferEvent.ResumePlanned(new ValueList<ResumePlanEntry>(ResumePlanner.Plan(e.Task, msg.Files, stats))));
    }

    /// <summary>本机是接收方：收到 RESUME_PLAN。</summary>
    private void OnResumePlan(Entry e, Session session, ResumePlan msg)
    {
        if (e.Task.Direction != Direction.Receive || !ReferenceEquals(e.Session, session))
        {
            return;
        }

        // AU-L21：不是对本机 RESUME_STATE 的回复
        if (!ReferenceEquals(e.ResumeStateSentOn, session))
        {
            return;
        }

        // 本机等待 RESUME_PLAN 超时之后计划才到达（对方已按计划开始发送）：接着续传
        var late = e.Task.State == TaskState.Interrupted && session.IsOpen;
        if (!late && e.Task.State != TaskState.Resuming)
        {
            return;
        }

        // start、size 在转换为 long 之前检查范围：start ≤ size ≤ 单个文件大小上限，否则按协议错误关闭连接
        foreach (var p in msg.Files)
        {
            var pos = p.FileIndex <= int.MaxValue ? IndexOfFile(e.Task, (int)p.FileIndex) : -1;
            if (pos < 0)
            {
                continue; // 不属于本任务的条目由归约器忽略
            }

            var size = p.Size ?? (ulong)e.Task.Files[pos].Size;
            if (size > ProtocolConstants.MaxFileSize || p.Start > size)
            {
                Violation(session, $"resume plan for file {p.FileIndex} out of range");
                return;
            }
        }

        if (late)
        {
            e.ResumeReason = e.Task.Interrupt?.Reason;
            StepWith(e, new TransferEvent.ResumeRequested(), f =>
            {
                if (f is not TransferEffect.StartResume)
                {
                    Execute(e, f);
                }
            });
        }

        if (e.Task.State != TaskState.Resuming)
        {
            return;
        }

        StopResumeTimer(e);
        e.ResumeAttempt = null;
        CancelTimer(e.ResumeJob);
        e.ResumeJob = null;
        e.PreparingOn = null;
        e.CheckingPrefix = false;
        e.ResumeDone?.TrySetResult(new ResumeResult.Started());
        e.ResumeDone = null;
        e.ResumeStateSentOn = null;
        var plan = msg.Files.Select(p => new ResumePlanEntry((int)p.FileIndex, p.Action, (long)p.Start, p.Size is { } s ? (long)s : null, p.Mtime)).ToList();
        var noSpace = ResumeNeedsMoreSpace(e, plan);
        Step(e, new TransferEvent.ResumePlanned(new ValueList<ResumePlanEntry>(plan)));
        if (noSpace)
        {
            // AU-L20：按写入失败处理（17.6），对方随即收到 FILE_RESULT(WRITE_FAILED) 并停止发送；释放空间后可再次“继续”
            if (e.Task.Files.FirstOrDefault(f => !f.State.IsTerminal()) is { } current)
            {
                Step(e, new TransferEvent.WriteFailed(current.Index, ResumeNoSpace));
            }

            return;
        }

        if (e.Receiver is not { } rx)
        {
            return;
        }

        foreach (var p in plan.Where(p => p.Action == ResumeAction.Continue))
        {
            rx.StartOf[p.Index] = p.Start;
        }

        AdvanceWire(e, rx, 0);
    }

    /// <summary>
    /// 续传计划还要写入的字节数是否超过接收目录的可用空间（AU-L20）。RESTART 可以改变文件大小（17.5），最大到 1 TiB，
    /// 以前接收方不重新检查空间。RESTART 会先删除原临时文件，其长度计入可用空间。无法获知可用空间时不检查（同 14.3 的预检）。
    /// </summary>
    private bool ResumeNeedsMoreSpace(Entry e, IReadOnlyList<ResumePlanEntry> plan)
    {
        if (e.Task.ReceiveDir is not { } dir || _storage.FreeSpace(dir) is not { } free)
        {
            return false;
        }

        long need = 0;
        long reclaim = 0;
        foreach (var p in plan)
        {
            var pos = IndexOfFile(e.Task, p.Index);
            if (pos < 0 || e.Task.Files[pos].State.IsTerminal())
            {
                continue;
            }

            var f = e.Task.Files[pos];
            switch (p.Action)
            {
                case ResumeAction.Continue:
                    need += Math.Max(0, f.Size - Math.Min(p.Start, f.Size));
                    break;
                case ResumeAction.Restart:
                    need += p.Size ?? f.Size;
                    reclaim += f.TempRef is { } t ? _storage.Length(t) ?? 0 : 0;
                    break;
            }
        }

        return need > free + reclaim;
    }

    // ---- 取消与放弃 ----

    private void LocalCancel(Entry e, TransferCancelReason reason)
    {
        var active = e.Session?.IsOpen == true && e.Task.State != TaskState.Interrupted;
        Step(e, new TransferEvent.LocalCancel(active, reason));
    }

    /// <summary>与该对端的 Session 建立后（以及写入 pending_cancel 时恰好有 Session），发出待送达的取消通知（18.9）。</summary>
    private void DeliverPendingCancels(Session session)
    {
        if (!session.IsOpen)
        {
            return;
        }

        var peer = session.Peer.DeviceId;
        foreach (var id in _store.TakePendingCancels(peer))
        {
            // 发不出去（连接正在关闭）时放回，下次 Session 建立后再发
            if (!session.Send(new TransferCancel(id, TransferCancelReason.User)))
            {
                _store.AddPendingCancel(peer, id);
            }
        }
    }

    // ---- 启动恢复与清理 ----

    private void Restore()
    {
        foreach (var t in _store.Unfinished())
        {
            if (_entries.ContainsKey(t.TransferId))
            {
                continue;
            }

            var e = new Entry(t);
            _entries[t.TransferId] = e;
            StepWith(e, new TransferEvent.Restored(), f => Execute(e, f));
            Save(e, force: true);
        }

        // 启动时删除没有被任何未结束发送任务引用的 .txt 缓存（M4）
        var referenced = _entries.Values.Where(x => x.Task.Direction == Direction.Send && !x.Task.State.IsTerminal())
            .SelectMany(x => x.Task.Files.Where(f => f.SourceRef is not null).Select(f => f.SourceRef!.Value)).ToHashSet();
        foreach (var r in _textCache.List())
        {
            if (!referenced.Contains(r))
            {
                _textCache.Delete(r);
            }
        }

        RunJanitor();
        if (!_janitorStarted)
        {
            _janitorStarted = true;
            var ct = _cts.Token;
            var next = _clock.MonotonicMs() + _timings.JanitorIntervalMs;
            _ = Task.Run(
                async () =>
                {
                    try
                    {
                        while (true)
                        {
                            long left;
                            while ((left = next - _clock.MonotonicMs()) > 0)
                            {
                                await Task.Delay(TimeSpan.FromMilliseconds(left), _clock.Time, ct).ConfigureAwait(false);
                            }

                            Post(new Cmd.Janitor(null));
                            next += _timings.JanitorIntervalMs;
                        }
                    }
                    catch (OperationCanceledException)
                    {
                    }
                },
                CancellationToken.None);
        }

        Publish();
    }

    /// <summary>TempFileJanitor（17.7）：删除不属于进行中任务、且超过 24 h 未写入的临时文件。</summary>
    private void RunJanitor()
    {
        var active = _entries.Values.Where(x => x.Task.State.IsActive()).Select(x => x.Id).ToHashSet();
        var lastWrite = new Dictionary<TempRef, long>();
        foreach (var f in _entries.Values.SelectMany(x => x.Task.Files))
        {
            if (f.TempRef is { } r && f.LastWriteAtUtcMs is { } w)
            {
                lastWrite[r] = w;
            }
        }

        var temps = _storage.ListTemps().Select(t => lastWrite.TryGetValue(t.Ref, out var w) && w > t.LastWriteUtcMs ? t with { LastWriteUtcMs = w } : t);
        foreach (var t in TempFileSelector.Select(temps, active, _clock.WallMs()))
        {
            _storage.Delete(t.Ref);
        }
    }

    // ---- 归约与 effects ----

    private void Step(Entry e, TransferEvent ev) => StepWith(e, ev, f => Execute(e, f));

    private void StepWith(Entry e, TransferEvent ev, Action<TransferEffect> run)
    {
        var before = e.Task;
        var s = TransferReducer.Reduce(before, ev);
        e.Task = s.State;
        foreach (var f in s.Effects)
        {
            run(f);
        }

        AfterStep(e, before, ev);
    }

    private void Execute(Entry e, TransferEffect f)
    {
        switch (f)
        {
            case TransferEffect.Send s:
            {
                var session = e.Session is { IsOpen: true } bound ? bound : _sessions.GetSession(e.Peer);
                var ok = session?.Send(s.Msg) == true;

                // 取消通知发不出去时改为待送达（18.9）
                if (!ok && s.Msg is TransferCancel)
                {
                    AddPendingCancel(e);
                }

                break;
            }

            case TransferEffect.StartFile sf:
                StartFile(e, sf.Index, sf.Offset);
                break;
            case TransferEffect.StopSending:
                e.Sender?.Stop();
                break;
            case TransferEffect.Verify v:
            {
                var pos = IndexOfFile(e.Task, v.Index);
                if (pos < 0)
                {
                    return;
                }

                var file = e.Task.Files[pos];
                var name = FileNameSanitizer.Sanitize(file.OriginalName, _profile, file.StartedAt ?? _clock.LocalNow());
                if (e.Receiver is { } rxv)
                {
                    rxv.Submit(new WriteCmd.Verify(v.Index, v.Sha256, name, file.Size, rxv.StartOf.GetValueOrDefault(v.Index)));
                }

                break;
            }

            case TransferEffect.DeleteTemp d:
            {
                var rx = e.Receiver;
                var pos = IndexOfFile(e.Task, d.Index);
                TempRef? r = pos >= 0 ? e.Task.Files[pos].TempRef : null;
                if (e.Digests.Remove(d.Index, out var dropped))
                {
                    DisposeDigest(dropped, rx?.Job);
                }

                if (rx is { IsOpen: true })
                {
                    rx.Dropped[d.Index] = true;
                    rx.Submit(new WriteCmd.Delete(d.Index, r));
                }
                else if (e.Task.State == TaskState.Running)
                {
                    // Resuming → Running（Restart）：由即将创建的写盘任务在写入之前删除
                    if (r is { } pr)
                    {
                        e.PendingDeletes.Add((d.Index, pr));
                    }
                }
                else if (r is { } dr)
                {
                    DeleteAfter(rx, [(d.Index, dr)]);
                }

                break;
            }

            case TransferEffect.AddPendingCancel:
                AddPendingCancel(e);
                break;
            case TransferEffect.StartOfferTimer st:
            {
                var id = e.Id;
                e.OfferTimer = StartTimer(st.Ms, () => new Cmd.OfferTimeout(id));
                break;
            }

            case TransferEffect.CancelOfferTimer:
                CancelTimer(e.OfferTimer);
                e.OfferTimer = null;
                break;
            case TransferEffect.StartResume:
                OpenForResume(e, null);
                break;
            case TransferEffect.AbortResume:
                e.ResumeAttempt = null;
                CancelTimer(e.ResumeJob);
                e.ResumeJob = null;
                StopResumeTimer(e);
                e.PreparingOn = null;
                e.CheckingPrefix = false;

                // 连接阶段被中止：调用方不再等待连接结果（T7）
                e.ResumeDone?.TrySetResult(new ResumeResult.NotResumable());
                e.ResumeDone = null;
                break;
            case TransferEffect.ProtocolViolation:
                e.Session?.Connection.Close(new CloseReason.ProtocolError($"transfer {e.Id}"));
                break;
        }
    }

    /// <summary>等 rx 的写盘任务结束后删除这些临时文件；它已经提交的文件不删（临时文件可能就是最终文件，T5）。删除失败由 TempFileJanitor 兜底。</summary>
    private void DeleteAfter(Receiver? rx, IReadOnlyList<(int Index, TempRef Ref)> temps)
    {
        var previous = rx?.Job;
        _ = Task.Run(async () =>
        {
            if (previous is not null)
            {
                await previous.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }

            foreach (var (index, r) in temps)
            {
                if (rx is not null && rx.Committed.ContainsKey(index))
                {
                    continue;
                }

                try
                {
                    _storage.Delete(r);
                }
                catch (Exception x) when (x is not OperationCanceledException)
                {
                }
            }
        });
    }

    private void AddPendingCancel(Entry e)
    {
        if (_store.AddPendingCancel(e.Peer, e.Id) is StoreResult.Failed)
        {
            _notices.OnNext(new TransferNotice.PendingCancelNotSaved(e.Id));
        }

        if (_sessions.GetSession(e.Peer) is { } s)
        {
            DeliverPendingCancels(s);
        }
    }

    private void StartFile(Entry e, int index, long offset)
    {
        if (e.Session is not { } session)
        {
            return;
        }

        var sender = e.Sender;
        if (sender is null || !ReferenceEquals(sender.Session, session))
        {
            sender?.Close();
            sender = new Sender(this, e.Id, session);
            e.Sender = sender;
        }

        var pos = IndexOfFile(e.Task, index);
        if (pos < 0)
        {
            return;
        }

        if (e.Task.Files[pos].SourceRef is not { } r)
        {
            Post(new Cmd.SenderEvent(sender, new TransferEvent.SourceReadFailed(index)));
            return;
        }

        sender.Start(index, r, offset);
    }

    /// <summary>每次归约之后：维护运行期状态、通知、写库与发布。</summary>
    private void AfterStep(Entry e, TransferTask before, TransferEvent ev)
    {
        var t = e.Task;
        var now = _clock.MonotonicMs();
        if (before.State != t.State)
        {
            if (t.State == TaskState.Running)
            {
                e.Progress.Reset(now, Transferred(t));
                if (t.Direction == Direction.Receive && e.Session is { } session && t.ReceiveDir is { } dir)
                {
                    var previous = e.Receiver;
                    previous?.Close();
                    var rx = new Receiver(this, e.Id, session, dir, new Dictionary<int, PrefixDigest>(e.Digests), previous?.Job);
                    e.Receiver = rx;
                    foreach (var (index, r) in e.PendingDeletes)
                    {
                        rx.Submit(new WriteCmd.Delete(index, r));
                    }

                    e.PendingDeletes.Clear();
                    AdvanceWire(e, rx, 0);
                }
            }

            if (before.State == TaskState.AwaitingUser && e.RequestShown)
            {
                _notifier.Cancel(new NotifyKey.Transfer(t.TransferId));
                e.RequestShown = false;
            }

            if (t.State.IsTerminal() || t.State == TaskState.Interrupted)
            {
                StopRuntime(e);
            }

            if (t.State.IsTerminal())
            {
                _settled[t.TransferId] = true;
            }

            if (t.State.IsTerminal() && t.Direction == Direction.Send)
            {
                // 发送任务结束后删除“以 .txt 文件发送”的缓存（M4）
                foreach (var f in t.Files)
                {
                    if (f.SourceRef is { } r && _textCache.Owns(r))
                    {
                        _textCache.Delete(r);
                    }
                }
            }
        }
        else if (!ReferenceEquals(t, before))
        {
            e.Progress.Sample(now, Transferred(t));
        }

        NotifyChanges(e, before);
        var structural = Structural(before, t);
        if (t != before)
        {
            Save(e, force: structural);
        }

        if (before.State != t.State || structural)
        {
            Publish();
        }
        else if (!ReferenceEquals(t, before))
        {
            SchedulePublish();
        }

        // 进入 Running 后若 ChunkWritten 让当前文件进入终态（如超过 size），线上当前文件随之前移
        if (e.Receiver is { } wrx && t.State == TaskState.Running && wrx.WirePos < t.Files.Count && t.Files[wrx.WirePos].State.IsTerminal())
        {
            wrx.Dropped[t.Files[wrx.WirePos].Index] = true;
            AdvanceWire(e, wrx, wrx.WirePos + 1);
        }

        if (ev is TransferEvent.Disconnected)
        {
            e.CheckingPrefix = false;
        }
    }

    /// <summary>状态或任何文件的状态、临时文件引用发生变化时立即写库；只有进度变化时最多每 1 s 写一次（M2）。</summary>
    private static bool Structural(TransferTask a, TransferTask b)
    {
        if (a.State != b.State || a.Interrupt != b.Interrupt || a.Files.Count != b.Files.Count)
        {
            return true;
        }

        for (var i = 0; i < a.Files.Count; i++)
        {
            if (a.Files[i].State != b.Files[i].State || a.Files[i].TempRef != b.Files[i].TempRef)
            {
                return true;
            }
        }

        return false;
    }

    private void StopRuntime(Entry e)
    {
        CancelTimer(e.OfferTimer);
        e.OfferTimer = null;
        StopResumeTimer(e);
        CancelTimer(e.ResumeJob);
        e.ResumeJob = null;
        e.PreparingOn = null;
        e.ResumeDone?.TrySetResult(new ResumeResult.NotResumable());
        e.ResumeDone = null;
        e.Sender?.Close();
        e.Sender = null;
        e.Receiver?.Close();
        e.CheckingPrefix = false;
        if (e.Task.State.IsTerminal())
        {
            foreach (var d in e.Digests.Values)
            {
                DisposeDigest(d, e.Receiver?.Job);
            }

            e.Digests.Clear();
        }

        if (e.ProgressShown)
        {
            _notifier.Cancel(new NotifyKey.Transfer(e.Id));
            e.ProgressShown = false;
        }
    }

    /// <summary>释放一个将被移出内存的任务。</summary>
    private void Dispose(Entry e) => StopRuntime(e);

    /// <summary>
    /// 已结束的任务 <paramref name="t"/>（在内存中，或 R6 从 TaskStore 读出）收到的消息：迟到的消息忽略。被请求续传时：本机作为接收方已完成
    /// （对方没收到最后的 FILE_RESULT）→ 回复全部已结束的 RESUME_STATE，对方据此全部 SKIP 并完成；其他情况告知对方已取消。
    /// </summary>
    private static void AnswerSettled(Session session, TransferTask t, ProtocolMessage msg)
    {
        if (msg is ResumeRequest && t.Direction == Direction.Receive && t.State == TaskState.Completed)
        {
            session.Send(new ResumeState(t.TransferId, new ValueList<ResumeFileState>(t.Files.Select(f =>
                new ResumeFileState((uint)f.Index, f.State == FileState.Completed ? ResumeFileStatus.Completed : ResumeFileStatus.Terminal, 0)))));
        }
        else if (msg is ResumeRequest or ResumeState)
        {
            session.Send(new TransferCancel(t.TransferId, TransferCancelReason.User));
        }
    }

    /// <summary>记下发给 <paramref name="peer"/> 的任务 / 文件通知（R7）；每个对端只保留最近 <see cref="NotifiedKeysPerPeer"/> 个。</summary>
    private void RememberNotified(DeviceId peer, NotifyKey key)
    {
        if (!_notifiedKeys.TryGetValue(peer, out var keys))
        {
            keys = new OrderedDictionary<NotifyKey, bool>();
            _notifiedKeys[peer] = keys;
        }

        keys.Remove(key);
        keys[key] = true;
        if (keys.Count > NotifiedKeysPerPeer)
        {
            keys.RemoveAt(0);
        }
    }

    /// <summary>
    /// 删除会话（D8）：取消该对端未结束的任务，把它的全部任务移出内存，删除这些任务未完成文件的临时文件和
    /// 不再被其他未结束任务引用的 .txt 缓存，撤销它们的系统通知。已收到的文件保留。
    /// </summary>
    private void ForgetPeerNow(DeviceId peer)
    {
        foreach (var k in _lastPrecheckRecord.Keys.Where(k => k.Peer == peer).ToList())
        {
            _lastPrecheckRecord.Remove(k);
        }

        _recentReceiveCreations.Remove(peer);

        var mine = _entries.Values.Where(x => x.Peer == peer).ToList();
        foreach (var e in mine)
        {
            if (!e.Task.State.IsTerminal())
            {
                LocalCancel(e, TransferCancelReason.User);
            }
        }

        foreach (var e in mine)
        {
            Dispose(e);
            _entries.Remove(e.Id);
            _settled.Remove(e.Id);
        }

        var inUse = _entries.Values.Where(x => x.Task.Direction == Direction.Send && !x.Task.State.IsTerminal())
            .SelectMany(x => x.Task.Files.Where(f => f.SourceRef is not null).Select(f => f.SourceRef!.Value)).ToHashSet();
        foreach (var e in mine)
        {
            var t = e.Task;
            if (t.Direction == Direction.Send)
            {
                foreach (var f in t.Files)
                {
                    if (f.SourceRef is { } r && !inUse.Contains(r) && _textCache.Owns(r))
                    {
                        _textCache.Delete(r);
                    }
                }
            }
            else
            {
                // 取消时已删除的临时文件再删一次没有副作用
                var temps = t.Files.Where(f => f.State != FileState.Completed && f.TempRef is not null).Select(f => (f.Index, f.TempRef!.Value)).ToList();
                if (temps.Count > 0)
                {
                    DeleteAfter(e.Receiver, temps);
                }
            }
        }

        // 撤销通知：内存中任务记下的，加上按对端记下的（含已移出内存的任务，R7）
        var cancel = new List<NotifyKey>();
        if (_notifiedKeys.Remove(peer, out var remembered))
        {
            cancel.AddRange(remembered.Keys);
        }

        foreach (var e in mine)
        {
            if (e.TransferNotified || e.RequestShown)
            {
                cancel.Add(new NotifyKey.Transfer(e.Id));
            }

            foreach (var i in e.FilesNotified)
            {
                cancel.Add(new NotifyKey.File(e.Id, i));
            }
        }

        foreach (var k in cancel.Distinct())
        {
            _notifier.Cancel(k);
        }

        Publish();
    }

    /// <summary>T6：内存中只保留全部未结束的任务和最近结束的 SettledKept 个任务；更早结束的移出 Tasks（界面从 TaskStore 读取）。</summary>
    private void TrimSettled()
    {
        if (_settled.Count <= _timings.SettledKept)
        {
            return;
        }

        while (_settled.Count > _timings.SettledKept)
        {
            var id = _settled.GetAt(0).Key;
            _settled.RemoveAt(0);
            if (_entries.Remove(id, out var e))
            {
                Dispose(e);
            }
        }

        Publish();
    }

    private static long Transferred(TransferTask t) => t.Files.Sum(f => f.State.IsTerminal() ? f.Size : f.Persisted);

    private void Save(Entry e, bool force)
    {
        var now = _clock.MonotonicMs();
        if (!force && now - e.LastSavedAt < _timings.SaveIntervalMs)
        {
            return;
        }

        if (e.LastSaved == e.Task)
        {
            return;
        }

        var t = e.Task with { UpdatedAtUtcMs = _clock.WallMs() };
        e.Task = t;
        e.LastSaved = t;
        e.LastSavedAt = now;
        if (_store.Save(t) is StoreResult.Failed f)
        {
            _notices.OnNext(new TransferNotice.StoreFailed(f.Detail));
        }
    }

    // ---- 通知（21.1、21.7、21.10） ----

    private void NotifyChanges(Entry e, TransferTask before)
    {
        var t = e.Task;
        if (!_lifecycle.Background.Value)
        {
            return;
        }

        var name = t.PeerName;
        for (var i = 0; i < t.Files.Count; i++)
        {
            var f = t.Files[i];
            if (i < before.Files.Count && before.Files[i].State == f.State)
            {
                continue;
            }

            switch (f.State)
            {
                case FileState.Completed when t.Direction == Direction.Receive && f.StoredRef is { } stored:
                    _notifier.FileCompleted(new NotifyKey.File(t.TransferId, f.Index), name, f.FinalName ?? f.OriginalName, stored);
                    RememberNotified(t.Peer, new NotifyKey.File(t.TransferId, f.Index));
                    e.FilesNotified.Add(f.Index);
                    break;
                case FileState.ReadFailed or FileState.ChecksumFailed or FileState.WriteFailed:
                    _notifier.Problem(new NotifyKey.File(t.TransferId, f.Index), t.Peer, name, f.OriginalName, StateName(f.State));
                    RememberNotified(t.Peer, new NotifyKey.File(t.TransferId, f.Index));
                    e.FilesNotified.Add(f.Index);
                    break;
            }
        }

        if (before.State != t.State && t.State == TaskState.Interrupted)
        {
            var file = t.Files.FirstOrDefault(f => !f.State.IsTerminal())?.OriginalName;
            _notifier.Problem(new NotifyKey.Transfer(t.TransferId), t.Peer, name, file, $"INTERRUPTED:{ReasonName(t.Interrupt?.Reason)}");
            RememberNotified(t.Peer, new NotifyKey.Transfer(t.TransferId));
            e.TransferNotified = true;
        }

        if (t.State == TaskState.Running)
        {
            var now = _clock.MonotonicMs();
            if (now - e.ProgressNotifiedAt >= _timings.ProgressNotifyMs)
            {
                e.ProgressNotifiedAt = now;
                e.ProgressShown = true;
                var cur = t.Files.FirstOrDefault(f => !f.State.IsTerminal());
                var p = e.Progress.Snapshot(now, t.Files.Sum(f => f.Size), false);
                _notifier.Progress(t.TransferId, name, cur?.OriginalName ?? string.Empty, p.Percent);
            }
        }
    }

    /// <summary>与 Kotlin 侧枚举名一致的状态键（UI / 平台层映射为文案）。</summary>
    private static string StateName(FileState s) => s switch
    {
        FileState.ReadFailed => "READ_FAILED",
        FileState.ChecksumFailed => "CHECKSUM_FAILED",
        FileState.WriteFailed => "WRITE_FAILED",
        _ => s.ToString().ToUpperInvariant(),
    };

    private static string ReasonName(InterruptReason? r) => r switch
    {
        null => "null",
        InterruptReason.PeerUnresponsive => "PEER_UNRESPONSIVE",
        InterruptReason.PeerClosed => "PEER_CLOSED",
        InterruptReason.LocalNetworkLost => "LOCAL_NETWORK_LOST",
        InterruptReason.IntegrityFailed => "INTEGRITY_FAILED",
        InterruptReason.ProtocolError => "PROTOCOL_ERROR",
        InterruptReason.WriteFailed => "WRITE_FAILED",
        InterruptReason.AppExit => "APP_EXIT",
        InterruptReason.AppKilled => "APP_KILLED",
        _ => r.Value.ToString(),
    };

    // ---- 发布 ----

    private void SchedulePublish()
    {
        if (_publishScheduled)
        {
            return;
        }

        _publishScheduled = true;
        StartTimer(_timings.PublishIntervalMs, () => new Cmd.Publish());
    }

    private void Publish()
    {
        var now = _clock.MonotonicMs();
        _tasks.Value = new ValueList<TransferTaskView>(_entries.Values.Select(e => ViewOf(e, now)));
        _unfinished.Value = _entries.Values.Count(e => !e.Task.State.IsTerminal());
    }

    /// <summary>
    /// 任务的视图。每次发布都会为全部任务生成视图：不在 Running 的任务，视图只取决于任务本身和“正在检查”标志，
    /// 二者都没变时直接复用上次的视图，避免历史中的多文件任务在每次发布时都重算；已结束的任务因此总是复用（T6）。
    /// </summary>
    private static TransferTaskView ViewOf(Entry e, long now)
    {
        if (e.LastView is { } last && e.Task.State != TaskState.Running && ReferenceEquals(e.LastViewTask, e.Task) && e.LastViewChecking == e.CheckingPrefix)
        {
            return last;
        }

        var view = View(e, now);
        e.LastView = view;
        e.LastViewTask = e.Task;
        e.LastViewChecking = e.CheckingPrefix;
        return view;
    }

    private static TransferTaskView View(Entry e, long now)
    {
        var t = e.Task;
        var total = t.Files.Sum(f => f.Size);
        var done = Transferred(t);
        var running = t.State == TaskState.Running;
        var snap = e.Progress.Snapshot(now, total, t.State == TaskState.Completed);
        var percent = total == 0 ? (t.State == TaskState.Completed ? 100 : 0) : (int)(Math.Min(done, total) * 100 / total);
        var p = new Progress(percent, done, total, running ? snap.BytesPerSec : 0, running ? snap.EtaSec : null);
        int? current = running ? t.Files.FirstOrDefault(f => !f.State.IsTerminal())?.Index : null;

        // 不带速度的文件进度只取决于文件本身：文件未变（同一个实例）时沿用上次视图中的进度
        var prevFiles = e.LastViewTask?.Files;
        var prevProgress = e.LastView?.Files;
        var files = new Progress[t.Files.Count];
        for (var i = 0; i < files.Length; i++)
        {
            var f = t.Files[i];
            var withSpeed = f.Index == current && p.BytesPerSec > 0;
            if (!withSpeed && prevFiles is not null && prevProgress is not null && i < prevFiles.Count && i < prevProgress.Count
                && ReferenceEquals(prevFiles[i], f) && prevProgress[i].BytesPerSec == 0)
            {
                files[i] = prevProgress[i];
                continue;
            }

            var fileDone = f.State == FileState.Completed ? f.Size : f.Persisted;
            var filePercent = f.Size == 0 ? (f.State == FileState.Completed ? 100 : 0) : (int)(Math.Min(fileDone, f.Size) * 100 / f.Size);
            files[i] = withSpeed
                ? new Progress(filePercent, fileDone, f.Size, p.BytesPerSec, Math.Max(0, f.Size - fileDone) / p.BytesPerSec)
                : new Progress(filePercent, fileDone, f.Size, 0, null);
        }

        return new TransferTaskView(t, p, new ValueList<Progress>(files), e.CheckingPrefix);
    }

    /// <summary>在单调时钟到达“现在 + ms”时投递 make()；到期时刻在调用时确定，与任务何时开始运行无关。</summary>
    private CancellationTokenSource StartTimer(long ms, Func<Cmd> make)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        var ct = cts.Token;
        var due = _clock.MonotonicMs() + Math.Max(0, ms);
        _ = Task.Run(
            async () =>
            {
                try
                {
                    long left;
                    while ((left = due - _clock.MonotonicMs()) > 0)
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(left), _clock.Time, ct).ConfigureAwait(false);
                    }

                    Post(make());
                }
                catch (OperationCanceledException)
                {
                }
                finally
                {
                    // 计时结束（到期或被取消）即释放（T4）；之后的 CancelTimer 忽略 ObjectDisposedException
                    cts.Dispose();
                }
            },
            CancellationToken.None);
        return cts;
    }

    private static void CancelTimer(CancellationTokenSource? cts)
    {
        try
        {
            cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private string PeerName(DeviceId peer, Session? session) =>
        _trust.Get(peer)?.DisplayName ?? session?.Peer.DisplayName ?? string.Empty;

    /// <summary>
    /// 读出临时文件 [0, upTo)（null 表示全部）的哈希；读不出、端口抛出异常或长度不足时返回 null（E4：按 None 处理）。
    /// 每读一块检查一次 ct：续传被中止时抛出 OperationCanceledException，尽快停止（T1）。
    /// </summary>
    private (long Length, IncrementalHash Hash)? HashTemp(TempRef r, long? upTo, CancellationToken ct = default)
    {
        IChunkReader reader;
        try
        {
            if (_storage.OpenRead(r) is not ReadResult<IChunkReader>.Ok ok)
            {
                return null;
            }

            reader = ok.Value;
        }
        catch (Exception x) when (x is not OperationCanceledException)
        {
            return null;
        }

        var md = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var done = false;
        try
        {
            var buf = new byte[_timings.ChunkBytes];
            long total = 0;
            while (upTo is null || total < upTo)
            {
                ct.ThrowIfCancellationRequested();
                var want = upTo is { } u ? (int)Math.Min(buf.Length, u - total) : buf.Length;
                if (reader.Read(buf.AsSpan(0, want)) is not ReadResult<int>.Ok n)
                {
                    return null;
                }

                if (n.Value < 0)
                {
                    break;
                }

                md.AppendData(buf, 0, n.Value);
                total += n.Value;
            }

            if (upTo is { } need && total < need)
            {
                return null;
            }

            done = true;
            return (total, md);
        }
        catch (Exception x) when (x is not OperationCanceledException)
        {
            return null;
        }
        finally
        {
            if (!done)
            {
                md.Dispose();
            }

            try
            {
                reader.Close();
            }
            catch (Exception x) when (x is not OperationCanceledException)
            {
            }
        }
    }

    // ---- 发送方读盘任务 ----

    /// <summary>一个发送任务在一个 Session 上的数据源：容量为 2 的缓冲 + 读盘任务（C4.5 FileSender）。</summary>
    private sealed class Sender : IChunkSource
    {
        private readonly FileTransferEngine _owner;
        private readonly Queue<ProtocolMessage> _buffer = new();
        private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
        private readonly ChunkSourceHandle _handle;
        private CancellationTokenSource? _job;

        /// <summary>每次 Start / Stop 加 1；被取消的读盘任务不能再往缓冲里放数据（在 _buffer 锁内检查）。</summary>
        private int _gen;
        private int _index = -1;
        private long _acked;

        public Sender(FileTransferEngine owner, TransferId id, Session session)
        {
            _owner = owner;
            Id = id;
            Session = session;
            _handle = session.AttachChunkSource(this);
        }

        public TransferId Id { get; }

        public Session Session { get; }

        public ProtocolMessage? Poll()
        {
            ProtocolMessage? m;
            lock (_buffer)
            {
                _buffer.TryDequeue(out m);
            }

            if (m is not null)
            {
                _wake.Writer.TryWrite(true);
            }

            return m;
        }

        public void OnAck(int index, long persisted)
        {
            if (index == Volatile.Read(ref _index) && persisted > Interlocked.Read(ref _acked))
            {
                Interlocked.Exchange(ref _acked, persisted);
                _wake.Writer.TryWrite(true);
            }
        }

        public void Start(int index, SourceRef r, long offset)
        {
            Stop();
            Volatile.Write(ref _index, index);
            Interlocked.Exchange(ref _acked, offset);
            int g;
            lock (_buffer)
            {
                g = _gen;
            }

            var job = CancellationTokenSource.CreateLinkedTokenSource(_owner._cts.Token);
            _job = job;
            var ct = job.Token;
            _ = Task.Run(
                async () =>
                {
                    try
                    {
                        await RunAsync(g, index, r, offset, ct).ConfigureAwait(false);
                    }
                    catch (Exception x) when (x is not OperationCanceledException)
                    {
                        // 源文件端口抛出异常：按读取失败处理（14.7）
                        bool current;
                        lock (_buffer)
                        {
                            current = _gen == g;
                        }

                        if (current)
                        {
                            Post(new TransferEvent.SourceReadFailed(index));
                        }
                    }
                    finally
                    {
                        // 读盘任务结束即释放（T4）
                        job.Dispose();
                    }
                },
                CancellationToken.None);
        }

        public void Stop()
        {
            CancelTimer(_job);
            _job = null;
            lock (_buffer)
            {
                _gen++;
                _buffer.Clear();
            }
        }

        public void Close()
        {
            Stop();
            _handle.Detach();
        }

        /// <summary>放入缓冲；本任务已被 Stop 取代时返回 false。</summary>
        private async Task<bool> PushAsync(int g, ProtocolMessage m, CancellationToken ct)
        {
            while (true)
            {
                int r;
                lock (_buffer)
                {
                    if (_gen != g)
                    {
                        r = 0;
                    }
                    else if (_buffer.Count < BufferCapacity)
                    {
                        _buffer.Enqueue(m);
                        r = 1;
                    }
                    else
                    {
                        r = 2;
                    }
                }

                if (r == 0)
                {
                    return false;
                }

                if (r == 1)
                {
                    _handle.Signal();
                    return true;
                }

                await _wake.Reader.ReadAsync(ct).ConfigureAwait(false);
            }
        }

        private void Post(TransferEvent ev) => _owner.Post(new Cmd.SenderEvent(this, ev));

        private async Task RunAsync(int g, int index, SourceRef r, long offset, CancellationToken ct)
        {
            if (_owner._sources.Open(r, 0) is not ReadResult<IChunkReader>.Ok opened)
            {
                Post(new TransferEvent.SourceReadFailed(index));
                return;
            }

            var reader = opened.Value;
            try
            {
                using var md = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buf = new byte[_owner._timings.ChunkBytes];
                long pos = 0;
                if (offset > 0)
                {
                    // 续传：先从磁盘重新计算 [0, offset) 的哈希
                    _owner.Post(new Cmd.SenderChecking(this, true));
                    while (pos < offset)
                    {
                        var want = (int)Math.Min(buf.Length, offset - pos);
                        if (reader.Read(buf.AsSpan(0, want)) is not ReadResult<int>.Ok n || n.Value < 0)
                        {
                            Post(new TransferEvent.SourceReadFailed(index));
                            return;
                        }

                        md.AppendData(buf, 0, n.Value);
                        pos += n.Value;
                    }

                    _owner.Post(new Cmd.SenderChecking(this, false));
                }

                while (true)
                {
                    // 未确认数据 ≤ 4 MiB（C1.13）
                    while (pos + buf.Length - Interlocked.Read(ref _acked) > _owner._timings.WindowBytes)
                    {
                        await _wake.Reader.ReadAsync(ct).ConfigureAwait(false);
                    }

                    if (reader.Read(buf) is not ReadResult<int>.Ok n)
                    {
                        Post(new TransferEvent.SourceReadFailed(index));
                        return;
                    }

                    if (n.Value < 0)
                    {
                        break;
                    }

                    md.AppendData(buf, 0, n.Value);
                    if (!await PushAsync(g, new FileChunk(Id, (uint)index, (ulong)pos, Bytes.Of(buf.AsSpan(0, n.Value))), ct).ConfigureAwait(false))
                    {
                        return;
                    }

                    pos += n.Value;
                }

                var sha = Bytes.Of(md.GetHashAndReset());
                if (!await PushAsync(g, new FileEnd(Id, (uint)index, sha), ct).ConfigureAwait(false))
                {
                    return;
                }

                Post(new TransferEvent.FileEndSent(index, sha));
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                try
                {
                    reader.Close();
                }
                catch (Exception x) when (x is not OperationCanceledException)
                {
                }
            }
        }
    }

    // ---- 接收方写盘任务 ----

    private abstract record WriteCmd
    {
        public sealed record Chunk(int Index, long Offset, Bytes Data) : WriteCmd;

        /// <summary>Start 为该文件本次的起点（没有收到数据块时，从这里打开临时文件）。</summary>
        public sealed record End(int Index, Bytes Sha256, long Start) : WriteCmd;

        public sealed record PeerReadFailed(int Index) : WriteCmd;

        public sealed record Verify(int Index, Bytes Sha256, string Name, long Size, long Start) : WriteCmd;

        public sealed record Delete(int Index, TempRef? Ref) : WriteCmd;
    }

    /// <summary>一个接收任务在一个 Session 上的写盘任务（C4.5 FileReceiver）。</summary>
    private sealed class Receiver
    {
        private readonly FileTransferEngine _owner;
        private readonly DirRef _dir;

        /// <summary>续传前得到的临时文件哈希状态（index → 状态），长度与续传起点一致时接着计算。</summary>
        private readonly IReadOnlyDictionary<int, PrefixDigest> _prefix;
        private readonly Channel<WriteCmd> _queue = Channel.CreateUnbounded<WriteCmd>(new UnboundedChannelOptions { SingleReader = true });

        /// <summary>已入队、尚未写盘的数据字节数（窗口检查用）。</summary>
        public long Queued;

        // ---- 写盘任务内部状态 ----
        private int _cur = -1;
        private ITempWriter? _writer;
        private TempRef? _temp;
        private IncrementalHash? _md;
        private long _persisted;
        private long _ackedBytes;
        private long _ackedAt;
        private bool _failed;
        private volatile bool _isOpen = true;

        public Receiver(FileTransferEngine owner, TransferId id, Session session, DirRef dir, IReadOnlyDictionary<int, PrefixDigest> prefix, Task? previous)
        {
            _owner = owner;
            Id = id;
            Session = session;
            _dir = dir;
            _prefix = prefix;

            // 放在全部字段初始化之后启动：任务可能立即在另一个线程上运行
            Job = Task.Run(() => LoopAsync(previous), CancellationToken.None);
        }

        public TransferId Id { get; }

        public Session Session { get; }

        public Task Job { get; }

        /// <summary>已判定结束的文件：队列中它的数据直接丢弃。</summary>
        public ConcurrentDictionary<int, bool> Dropped { get; } = new();

        /// <summary>已提交为最终文件的文件：之后的删除命令不再删除它的临时文件引用（可能就是最终文件，T5）。</summary>
        public ConcurrentDictionary<int, bool> Committed { get; } = new();

        // ---- 以下三项只在 actor 中访问 ----

        /// <summary>线上当前文件在 Files 中的位置；之前的文件不再接受数据。</summary>
        public int WirePos { get; set; }

        /// <summary>当前文件期望的下一个 offset。</summary>
        public long Expected { get; set; }

        /// <summary>续传计划中 Continue 的起点。</summary>
        public Dictionary<int, long> StartOf { get; } = new();

        public bool IsOpen => _isOpen;

        public void Submit(WriteCmd c)
        {
            if (!_queue.Writer.TryWrite(c) && c is WriteCmd.Chunk ch)
            {
                Interlocked.Add(ref Queued, -ch.Data.Length);
            }
        }

        /// <summary>不再接收新数据；已入队的命令处理完后结束。</summary>
        public void Close()
        {
            _isOpen = false;
            _queue.Writer.TryComplete();
        }

        private void Post(TransferEvent ev) => _owner.Post(new Cmd.ReceiverEvent(this, ev));

        private async Task LoopAsync(Task? previous)
        {
            var ct = _owner._cts.Token;
            try
            {
                if (previous is not null)
                {
                    // 上一次的写盘任务出错结束不影响本次（T2）
                    await previous.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                }

                while (true)
                {
                    if (_writer is not null && _persisted > _ackedBytes)
                    {
                        var wait = Math.Max(1, _ackedAt + _owner._timings.AckIntervalMs - _owner._clock.MonotonicMs());
                        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        var read = _queue.Reader.WaitToReadAsync(cts.Token).AsTask();
                        var delay = Task.Delay(TimeSpan.FromMilliseconds(wait), _owner._clock.Time, cts.Token);
                        var first = await Task.WhenAny(read, delay).ConfigureAwait(false);
                        await cts.CancelAsync().ConfigureAwait(false);
                        if (first == delay)
                        {
                            SendAck(); // 200 ms 内没有新数据：确认已写入的部分
                            continue;
                        }

                        if (!await read.ConfigureAwait(false))
                        {
                            break;
                        }
                    }
                    else if (!await _queue.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
                    {
                        break;
                    }

                    while (_queue.Reader.TryRead(out var cmd))
                    {
                        try
                        {
                            if (cmd is WriteCmd.Verify v)
                            {
                                await VerifyAsync(v).ConfigureAwait(false);
                            }
                            else
                            {
                                Process(cmd);
                            }
                        }
                        catch (Exception x) when (x is not OperationCanceledException)
                        {
                            Fail(cmd, x);
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                KeepDigest();
                try
                {
                    CloseWriter();
                }
                catch (Exception x) when (x is not OperationCanceledException)
                {
                }
            }
        }

        /// <summary>
        /// 处理一条命令时存储端口抛出异常（T2）：数据、结束与校验命令按该文件写入失败上报（任务进入“已中断”，保留临时文件），
        /// 其余命令忽略（删除失败由 TempFileJanitor 兜底）。
        /// </summary>
        private void Fail(WriteCmd c, Exception x)
        {
            var index = c switch
            {
                WriteCmd.Chunk ch => ch.Index,
                WriteCmd.End end => end.Index,
                WriteCmd.Verify v => v.Index,
                _ => -1,
            };
            if (index < 0 || _failed)
            {
                return;
            }

            _failed = true;
            try
            {
                CloseWriter();
            }
            catch (Exception y) when (y is not OperationCanceledException)
            {
            }

            Post(new TransferEvent.WriteFailed(index, string.IsNullOrEmpty(x.Message) ? x.GetType().Name : x.Message));
        }

        /// <summary>结束时把当前文件的哈希状态交回 actor：临时文件长度不变时，下次续传不必从头重算（T1）。</summary>
        private void KeepDigest()
        {
            if (_writer is null || _md is null || _temp is not { } t || _cur < 0)
            {
                return;
            }

            IncrementalHash copy;
            try
            {
                copy = _md.Clone();
            }
            catch (Exception x) when (x is not OperationCanceledException)
            {
                return;
            }

            _owner.Post(new Cmd.DigestKept(this, _cur, new PrefixDigest(t, _persisted, copy)));
        }

        private void Process(WriteCmd c)
        {
            switch (c)
            {
                case WriteCmd.Chunk ch:
                {
                    Interlocked.Add(ref Queued, -ch.Data.Length);
                    if (_failed || Dropped.ContainsKey(ch.Index) || !EnsureOpen(ch.Index, ch.Offset) || _writer is not { } w)
                    {
                        return;
                    }

                    if (w.Write(ch.Data.Span) is IoResult.Failed f)
                    {
                        _failed = true;
                        Post(new TransferEvent.WriteFailed(ch.Index, f.Detail));
                        return;
                    }

                    _md?.AppendData(ch.Data.Span);
                    _persisted = ch.Offset + ch.Data.Length;
                    Post(new TransferEvent.ChunkWritten(ch.Index, _persisted, _owner._clock.LocalNow(), _owner._clock.WallMs()));
                    var now = _owner._clock.MonotonicMs();
                    if (_persisted - _ackedBytes >= _owner._timings.AckBytes || now - _ackedAt >= _owner._timings.AckIntervalMs)
                    {
                        SendAck();
                    }

                    break;
                }

                case WriteCmd.End end:
                    if (_failed || Dropped.ContainsKey(end.Index) || !EnsureOpen(end.Index, end.Start))
                    {
                        return;
                    }

                    SendAck(force: true); // 文件结束时也确认一次
                    Post(new TransferEvent.EndReceived(end.Index, end.Sha256, _owner._clock.LocalNow()));
                    break;
                case WriteCmd.PeerReadFailed prf:
                    if (_cur == prf.Index)
                    {
                        CloseWriter();
                    }

                    Post(new TransferEvent.PeerReadFailed(prf.Index));
                    break;
                case WriteCmd.Delete d:
                {
                    if (Committed.ContainsKey(d.Index))
                    {
                        return;
                    }

                    var r = d.Ref ?? (_cur == d.Index ? _temp : null);
                    if (_cur == d.Index)
                    {
                        CloseWriter();
                    }

                    if (r is { } dr)
                    {
                        _owner._storage.Delete(dr);
                    }

                    break;
                }
            }
        }

        /// <summary>打开第 index 个文件的临时文件，从 offset 处追加；续传时接着之前的哈希状态。</summary>
        private bool EnsureOpen(int index, long offset)
        {
            if (_cur == index && _writer is not null)
            {
                return true;
            }

            CloseWriter();
            var r = _owner._storage.CreateTemp(_dir, Id, index);
            _owner.Post(new Cmd.TempReady(this, index, r));
            IncrementalHash? digest;
            if (offset == 0)
            {
                digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            }
            else if (_prefix.TryGetValue(index, out var p) && p.Ref == r && p.Length == offset)
            {
                digest = p.Hash.Clone();
            }
            else
            {
                digest = _owner.HashTemp(r, offset)?.Hash;
            }

            if (digest is null)
            {
                _failed = true;
                Post(new TransferEvent.WriteFailed(index, "无法读取临时文件"));
                return false;
            }

            switch (_owner._storage.OpenAppend(r, offset))
            {
                case WriteResult<ITempWriter>.Ok ok:
                    _writer = ok.Value;
                    break;
                case WriteResult<ITempWriter>.Failed f:
                    digest.Dispose();
                    _failed = true;
                    Post(new TransferEvent.WriteFailed(index, f.Detail));
                    return false;
            }

            _cur = index;
            _temp = r;
            _md = digest;
            _persisted = offset;
            _ackedBytes = offset;
            _ackedAt = _owner._clock.MonotonicMs();
            return true;
        }

        private void SendAck(bool force = false)
        {
            if (_cur < 0 || (!force && _persisted <= _ackedBytes))
            {
                return;
            }

            Session.Send(new FileAck(Id, (uint)_cur, (ulong)_persisted));
            _ackedBytes = _persisted;
            _ackedAt = _owner._clock.MonotonicMs();
        }

        private async Task VerifyAsync(WriteCmd.Verify v)
        {
            if (_failed || Dropped.ContainsKey(v.Index))
            {
                return;
            }

            if ((_cur != v.Index || _writer is null) && !EnsureOpen(v.Index, v.Start))
            {
                return;
            }

            if (_writer!.FlushSync() is IoResult.Failed f)
            {
                _failed = true;
                Post(new TransferEvent.WriteFailed(v.Index, f.Detail));
                return;
            }

            var ok = _persisted == v.Size && Bytes.Of(_md!.GetHashAndReset()) == v.Sha256;
            var r = _temp!.Value;
            CloseWriter();
            VerifyOutcome outcome = !ok ? new VerifyOutcome.ChecksumMismatch() : await CommitPlannedAsync(v, r).ConfigureAwait(false);
            if (outcome is VerifyOutcome.Committed)
            {
                Committed[v.Index] = true;
            }

            Post(new TransferEvent.VerifyDone(v.Index, outcome));
        }

        /// <summary>
        /// 改名之前先选定最终名称、写进任务记录（经 actor 保存到数据库），再按这个名称不覆盖地改名（AU-D17）。
        /// 进程在改名之后、“已完成”写库之前被结束时，续传按记录的名称找回文件（ClaimCommitted），不再整个重收。
        /// 名称在改名前被占用时换下一个序号。
        /// </summary>
        private async Task<VerifyOutcome> CommitPlannedAsync(WriteCmd.Verify v, TempRef r)
        {
            // RV-D4：改名时被占用的名称记下来，之后按已占用处理，序号仍取最小可用的（16.11）。以前改为从下一个序号开始，
            // 基础名被占用时会跳过 “(1)”；名称查询与改名结果不一致时，每次都选回同一个名称，重试满 256 次才失败
            var taken = new HashSet<string>(_owner._profile == FsProfile.Windows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            for (var attempt = 0; attempt < MaxCommitAttempts; attempt++)
            {
                var name = NameCollisionResolver.Resolve(v.Name, _owner._profile, n => taken.Contains(n) || _owner._storage.Exists(_dir, n));
                var ack = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _owner.Post(new Cmd.PlanCommit(Id, v.Index, name, ack));
                if (!await ack.Task.ConfigureAwait(false))
                {
                    return new VerifyOutcome.CommitFailed("任务已结束");
                }

                switch (_owner._storage.CommitAs(r, name))
                {
                    case CommitResult.Ok c:
                        return new VerifyOutcome.Committed(c.FinalName, c.FullPath, c.StoredRef);
                    case CommitResult.NameTaken:
                        taken.Add(name);
                        break;
                    case CommitResult.Failed c:
                        return new VerifyOutcome.CommitFailed(c.Detail);
                    default:
                        return new VerifyOutcome.CommitFailed("unknown");
                }
            }

            return new VerifyOutcome.CommitFailed("重名冲突次数过多");
        }

        private void CloseWriter()
        {
            _writer?.Close();
            _writer = null;
            _cur = -1;
            _md?.Dispose();
            _md = null;
        }
    }
}
