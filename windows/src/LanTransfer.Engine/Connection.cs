using System.Threading.Channels;
using LanTransfer.Engine.Ports;
using LanTransfer.Protocol;

namespace LanTransfer.Engine;

// 连接驱动（设计 C4.2、并发模型），与 Kotlin 侧 Connection.kt 对应：握手完成后的读循环、单写循环（P0 → P1 → P2）、
// 心跳与无响应判定。三个循环各是一个 Task，计时全部经 IClock.Time（测试中为 FakeClock）。

/// <summary>出站优先级：P0 控制（心跳、ACK、配对、取消、结果），P1 文字。文件块走 <see cref="IChunkSource"/>（P2）。</summary>
public enum Priority
{
    Control,
    Text,
}

public abstract record ConnState
{
    private ConnState()
    {
    }

    /// <summary>握手已完成，尚未成为 Session：只接受 C1.11 白名单中的消息。</summary>
    public sealed record Pending : ConnState
    {
        public static Pending Instance { get; } = new();
    }

    public sealed record Active : ConnState
    {
        public static Active Instance { get; } = new();
    }

    public sealed record Closed(CloseReason Reason) : ConnState;
}

/// <summary>文件块来源（P2）。写循环每次最多从一个源拉取 1 条消息；没有可写的数据时返回 null。Poll 不得阻塞。</summary>
public interface IChunkSource
{
    ProtocolMessage? Poll();
}

/// <summary><see cref="Connection.AttachChunkSource"/> 的句柄。</summary>
public sealed class ChunkSourceHandle
{
    private readonly Connection _owner;

    internal ChunkSourceHandle(Connection owner, IChunkSource source)
    {
        _owner = owner;
        Source = source;
    }

    internal IChunkSource Source { get; }

    /// <summary>源有新数据可写时调用，唤醒写循环。</summary>
    public void Signal() => _owner.Wake();

    public void Detach() => _owner.Detach(this);
}

public sealed class Connection
{
    /// <summary>Pending 阶段允许的消息（C1.11 白名单，另加 HEARTBEAT 与 SESSION_CLOSE）。</summary>
    internal static readonly IReadOnlySet<MessageType> PendingAllowed = new HashSet<MessageType>
    {
        MessageType.SessionResult,
        MessageType.SessionClose,
        MessageType.Heartbeat,
        MessageType.PairRequest,
        MessageType.PairNonce,
        MessageType.PairReveal,
        MessageType.PairDecision,
        MessageType.PairCancel,
        MessageType.PairComplete,
        MessageType.QrPairRequest,
        MessageType.QrPairResult,
    };

    /// <summary>Pending 阶段最多交付的消息数（HEARTBEAT 与 SESSION_CLOSE 不计）。</summary>
    internal const int PendingInboxLimit = 32;

    /// <summary>Pending 阶段单帧载荷上限（R1）：白名单中最大的配对消息只有几十字节。</summary>
    internal const int PendingMaxPayload = 64 * 1024;

    private const int ReadBuffer = 64 * 1024;

    private readonly ITcpConn _sock;
    private readonly ConnReader _reader;
    private readonly RecordCipher _sendCipher;
    private readonly RecordReader _receiveStream;
    private readonly IClock _clock;
    private readonly SessionTimings _timings;
    private readonly Intent _intent;
    private readonly CancellationTokenSource _cts = new();
    private readonly Channel<Outgoing> _p0 = Channel.CreateUnbounded<Outgoing>();
    private readonly Channel<Outgoing> _p1 = Channel.CreateUnbounded<Outgoing>();

    // P0、P1 中尚未写出的消息的估算字节数（AU-M5）
    private long _queuedBytes;
    private readonly List<ChunkSourceHandle> _sources = [];
    private readonly Channel<bool> _wakeup = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private readonly Channel<bool> _timerKick = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private readonly Channel<ProtocolMessage> _inbox = Channel.CreateUnbounded<ProtocolMessage>();
    private readonly ObservableState<ConnState> _state = new(ConnState.Pending.Instance);
    private readonly TaskCompletionSource<CloseReason> _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock _gate = new();
    private int _nextSource;
    private int _closing;
    private long _lastSentMs;
    private long _lastReceivedMs;
    private int _heartbeatQueued;

    // 配对状态机正在等待 PAIR_COMPLETE（接收方 / 显示方进入 AwaitingComplete，D3）；只有这时收到的 PAIR_COMPLETE 才切换为 Active
    private int _completeExpected;

    // Pending 阶段已交付的消息数（只在读循环中访问）
    private int _pendingDelivered;

    // 测试观测点（只在测试中读取）：见 IsQuiescent
    private int _writerIdle;
    private long _framesReceived;
    private long _kickGen;
    private long _armedGen = -1;
    private long _armedAt = -1;

    internal Connection(
        ITcpConn sock,
        ConnReader reader,
        Role role,
        ProtocolVersion version,
        RecordCipher sendCipher,
        RecordCipher receiveCipher,
        IClock clock,
        SessionTimings? timings = null,
        Intent intent = Intent.Session)
    {
        _sock = sock;
        _reader = reader;
        Role = role;
        Version = version;
        _sendCipher = sendCipher;
        _receiveStream = receiveCipher.OpenStream();
        _clock = clock;
        _timings = timings ?? SessionTimings.Default;
        // 握手时协商的 intent：只有 SESSION 的发起方连接在收到 SESSION_RESULT(ACCEPTED) 时切换为 Active（R4）
        _intent = intent;
        _lastSentMs = clock.MonotonicMs();
        _lastReceivedMs = _lastSentMs;
    }

    private sealed record Outgoing(ProtocolMessage? Message, CloseReason? CloseAfter, long Bytes = 0);

    public Role Role { get; }

    public ProtocolVersion Version { get; }

    public IObservableState<ConnState> State => _state;

    /// <summary>收到的消息（HEARTBEAT 与 SESSION_CLOSE 由连接自己处理，不出现在这里）；连接关闭后通道完成。只能有一个消费者。</summary>
    public ChannelReader<ProtocolMessage> Incoming => _inbox.Reader;

    public Task<CloseReason> Closed => _closed.Task;

    public SocketAddr Local => _sock.Local;

    public SocketAddr Remote => _sock.Remote;

    internal bool IsClosedState => _state.Value is ConnState.Closed;

    /// <summary>已处理的完整帧数（测试观测点）。</summary>
    internal long FramesReceived => Interlocked.Read(ref _framesReceived);

    /// <summary>
    /// 测试观测点：写循环空闲（队列与各源都没有可写的数据），计时循环已按最近一次写出重新挂起到将来的时刻，且已处理 <paramref name="framesReceived"/> 个帧。
    /// FakeClock 推进到下一个定时器之前用它等待连接稳定，保证记录到的时刻精确。
    /// </summary>
    internal bool IsQuiescent(long framesReceived) =>
        IsClosedState || (Volatile.Read(ref _writerIdle) == 1 && Interlocked.Read(ref _armedGen) == Interlocked.Read(ref _kickGen)
            && Interlocked.Read(ref _armedAt) > _clock.MonotonicMs() && FramesReceived == framesReceived);

    internal void Start()
    {
        var ct = _cts.Token;
        _ = Task.Run(() => ReadLoopAsync(ct), CancellationToken.None);
        _ = Task.Run(() => WriteLoopAsync(ct), CancellationToken.None);
        _ = Task.Run(() => TimerLoopAsync(ct), CancellationToken.None);
    }

    /// <summary>Pending → Active（SESSION_RESULT(ACCEPTED) 或配对完成）。</summary>
    public bool Activate()
    {
        lock (_gate)
        {
            if (_state.Value is not ConnState.Pending)
            {
                return false;
            }

            _state.Value = ConnState.Active.Instance;
            return true;
        }
    }

    /// <summary>配对状态机已进入 AwaitingComplete：之后收到的 PAIR_COMPLETE 由读循环切换为 Active。须在发出让对方发送 PAIR_COMPLETE 的消息之前调用。</summary>
    internal void ExpectPairComplete() => Volatile.Write(ref _completeExpected, 1);

    /// <summary>入队一条消息；连接正在关闭或已关闭时返回 false。</summary>
    public bool Enqueue(ProtocolMessage msg, Priority priority)
    {
        if (Volatile.Read(ref _closing) == 1)
        {
            return false;
        }

        // 积压超过上限时以“对方无响应”关闭（AU-M5）：对端只发不收时写出一直阻塞，回复会无限堆积
        var bytes = ApproxBytes(msg);
        if (Interlocked.Add(ref _queuedBytes, bytes) > MaxQueuedBytes)
        {
            Interlocked.Add(ref _queuedBytes, -bytes);
            Terminate(new CloseReason.PeerUnresponsive());
            return false;
        }

        var ok = (priority == Priority.Control ? _p0 : _p1).Writer.TryWrite(new Outgoing(msg, null, bytes));
        if (!ok)
        {
            Interlocked.Add(ref _queuedBytes, -bytes);
        }

        Wake();
        return ok;
    }

    /// <summary>发送队列（P0 + P1）积压的估算字节数上限（AU-M5）。正常情况下队列很快清空，文字最多积压 10 s（11.6）。</summary>
    internal const long MaxQueuedBytes = 32L * 1024 * 1024;

    /// <summary>估算消息大小时每条消息（及每个列表项）的固定开销。</summary>
    private const long MessageOverhead = 64;

    /// <summary>估算一条消息编码后的字节数，只用于积压上限，不需要精确。</summary>
    private static long ApproxBytes(ProtocolMessage m) => MessageOverhead + m switch
    {
        Text t => t.Body.Length,
        FileOffer o => o.Files.Sum(f => (f.Name.Length * 3L) + f.Mime.Length + MessageOverhead),
        ResumeState r => r.Files.Count * MessageOverhead,
        ResumePlan r => r.Files.Count * MessageOverhead,
        _ => 0L,
    };

    public ChunkSourceHandle AttachChunkSource(IChunkSource src)
    {
        var h = new ChunkSourceHandle(this, src);
        lock (_sources)
        {
            _sources.Add(h);
        }

        Wake();
        return h;
    }

    internal void Wake()
    {
        Volatile.Write(ref _writerIdle, 0); // 有新数据：在写循环取走之前不算空闲
        _wakeup.Writer.TryWrite(true);
    }

    private void KickTimer()
    {
        Interlocked.Increment(ref _kickGen);
        _timerKick.Writer.TryWrite(true);
    }

    internal void Detach(ChunkSourceHandle h)
    {
        lock (_sources)
        {
            var i = _sources.IndexOf(h);
            if (i < 0)
            {
                return;
            }

            _sources.RemoveAt(i);
            if (i < _nextSource)
            {
                _nextSource--;
            }

            if (_nextSource >= _sources.Count)
            {
                _nextSource = 0;
            }
        }
    }

    /// <summary>写出已入队的 P0 消息和 <paramref name="last"/> 之后以 <paramref name="reason"/> 关闭；此后不再接受新的出站消息。超过 CloseGraceMs 仍未写出时强制关闭。</summary>
    internal void SendAndClose(ProtocolMessage? last, CloseReason reason)
    {
        if (Interlocked.Exchange(ref _closing, 1) == 1)
        {
            return;
        }

        _p0.Writer.TryWrite(new Outgoing(last, reason));
        Wake();
        var ct = _cts.Token;
        _ = Task.Run(
            async () =>
            {
                try
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(_timings.CloseGraceMs), _clock.Time, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                Terminate(reason);
            },
            CancellationToken.None);
    }

    /// <summary>主动关闭：先发送 SESSION_CLOSE(reason)，再关闭 TCP 连接（C1.11）。</summary>
    public Task<CloseReason> CloseGracefullyAsync(SessionCloseReason reason)
    {
        SendAndClose(new SessionClose(reason), new CloseReason.Local(reason));
        return Closed;
    }

    /// <summary>立即关闭，不发送任何消息。</summary>
    public void Close(CloseReason reason) => Terminate(reason);

    private void Terminate(CloseReason reason)
    {
        lock (_gate)
        {
            if (_state.Value is ConnState.Closed)
            {
                return;
            }

            _state.Value = new ConnState.Closed(reason);
        }

        Volatile.Write(ref _closing, 1);
        _sock.Close();
        _inbox.Writer.TryComplete();
        _closed.TrySetResult(reason);
        _cts.Cancel();
    }

    // ---- 读循环：socket → RecordReader → FrameDecoder → 分发 ----

    private async Task ReadLoopAsync(CancellationToken ct)
    {
        var decoder = new FrameDecoder(Version) { Gate = PendingGate };
        var buf = new byte[ReadBuffer];
        try
        {
            while (true)
            {
                var n = await _reader.ReadSomeAsync(buf, ct).ConfigureAwait(false);
                if (n < 0)
                {
                    Terminate(new CloseReason.PeerClosed(null));
                    return;
                }

                var r = _receiveStream.Feed(buf.AsSpan(0, n));
                foreach (var c in r.Chunks)
                {
                    if (!Handle(decoder.Feed(c.Span)))
                    {
                        return;
                    }
                }

                if (r.IntegrityError)
                {
                    Terminate(new CloseReason.IntegrityFailed());
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>处理一批解码结果；返回 false 表示连接已关闭或正在关闭，读循环应停止（之后不再解析任何字节）。</summary>
    private bool Handle(DecodeBatch batch)
    {
        foreach (var m in batch.Messages)
        {
            Interlocked.Exchange(ref _lastReceivedMs, _clock.MonotonicMs());
            var keepGoing = Dispatch(m);
            Interlocked.Increment(ref _framesReceived);
            if (!keepGoing)
            {
                return false;
            }
        }

        if (batch.Rejected is { } h)
        {
            RejectPending(h);
            return false;
        }

        if (batch.Error is { } e)
        {
            Terminate(new CloseReason.ProtocolError(e.ToString()));
            return false;
        }

        return true;
    }

    /// <summary>
    /// Pending 阶段在帧头就检查（R1）：类型不在白名单或载荷超过 <see cref="PendingMaxPayload"/> 时拒绝，不缓存载荷。
    /// 本次输入中排在前面、尚未分发的消息会让连接切换为 Active 时照常放行（与 <see cref="Dispatch"/> 的判断一致）。
    /// </summary>
    private bool PendingGate(FrameHeader h, IReadOnlyList<ProtocolMessage> decoded)
    {
        if (_state.Value is not ConnState.Pending || (PendingAllowed.Contains(h.Type) && h.Length <= PendingMaxPayload))
        {
            return true;
        }

        foreach (var m in decoded)
        {
            if (Activates(m))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>帧头被 <see cref="PendingGate"/> 拒绝：白名单以外的类型按 Pending 违规处理（同 <see cref="Dispatch"/>），超长按协议错误关闭。</summary>
    private void RejectPending(FrameHeader h)
    {
        if (Volatile.Read(ref _closing) == 1)
        {
            return;
        }

        if (!PendingAllowed.Contains(h.Type))
        {
            SendAndClose(new SessionResult(SessionResultCode.NotTrusted), new CloseReason.PendingViolation());
        }
        else
        {
            Terminate(new CloseReason.ProtocolError("frame too large while pending"));
        }
    }

    /// <summary>
    /// 由读循环原子地切换为 Active 的消息，使对方紧随其后的应用消息不会被当成 Pending 违规：intent 为 SESSION 的发起方收到 ACCEPTED（R4）；
    /// 接收方在等待 PAIR_COMPLETE 时收到它（之后的信任提交失败时由 PairingService 关闭连接）。配对连接的发起方由 PendingConnection.Promote 切换。
    /// </summary>
    private bool Activates(ProtocolMessage m) =>
        (Role == Role.Initiator && _intent == Intent.Session && m is SessionResult { Result: SessionResultCode.Accepted }) ||
        (m is PairComplete && Role == Role.Responder && Volatile.Read(ref _completeExpected) == 1);

    private bool Dispatch(ProtocolMessage m)
    {
        if (Volatile.Read(ref _closing) == 1)
        {
            return false;
        }

        switch (m)
        {
            case Heartbeat:
                return true;
            case SessionClose sc:
                Terminate(new CloseReason.PeerClosed(sc.Reason));
                return false;
        }

        if (_state.Value is ConnState.Pending)
        {
            if (!PendingAllowed.Contains(m.Type))
            {
                SendAndClose(new SessionResult(SessionResultCode.NotTrusted), new CloseReason.PendingViolation());
                return false;
            }

            // Pending 阶段的合法消息只有寥寥几条（配对 4–5 条、SESSION_RESULT 1 条）：超过上限即按协议错误关闭，
            // 对方无法在无人读取的 Pending 连接上堆积数据（D3）
            if (++_pendingDelivered > PendingInboxLimit)
            {
                Terminate(new CloseReason.ProtocolError("too many messages while pending"));
                return false;
            }

            // 配对状态机不在等待 PAIR_COMPLETE 时（例如接收方仍在等用户确认）收到 PAIR_COMPLETE：协议错误（D3）
            if (m is PairComplete && !(Role == Role.Responder && Volatile.Read(ref _completeExpected) == 1))
            {
                Terminate(new CloseReason.ProtocolError("unexpected PAIR_COMPLETE"));
                return false;
            }

            if (Activates(m))
            {
                Activate();
            }
        }

        _inbox.Writer.TryWrite(m);
        return true;
    }

    // ---- 写循环：P0 → P1 → P2（各源轮流各取 1 块） ----

    private async Task WriteLoopAsync(CancellationToken ct)
    {
        try
        {
            while (true)
            {
                var item = NextOutgoing();
                if (item is null)
                {
                    // 先公布“空闲”再复查一次，避免与 Wake() 交错时漏掉刚入队的数据
                    Volatile.Write(ref _writerIdle, 1);
                    item = NextOutgoing();
                    if (item is null)
                    {
                        await _wakeup.Reader.ReadAsync(ct).ConfigureAwait(false);
                        continue;
                    }

                    Volatile.Write(ref _writerIdle, 0);
                }

                var msg = item.Message;
                if (msg is not null && !(msg is Heartbeat && SkipHeartbeat()))
                {
                    EncodeResult frame;
                    try
                    {
                        frame = FrameEncoder.Encode(msg, Version);
                    }
                    catch (ArgumentException)
                    {
                        // 消息无法编码（例如含孤立代理项的字符串，AU-L2）：关闭连接，不让写循环静默退出、连接看似仍然可用
                        Terminate(new CloseReason.ProtocolError($"cannot encode {msg.Type}"));
                        return;
                    }

                    if (frame.Bytes is { } bytes)
                    {
                        byte[] record;
                        try
                        {
                            record = _sendCipher.Seal(bytes);
                        }
                        catch (InvalidOperationException)
                        {
                            Terminate(new CloseReason.ProtocolError("record counter exhausted"));
                            return;
                        }

                        if (!await _sock.WriteAsync(record, ct).ConfigureAwait(false))
                        {
                            Terminate(new CloseReason.PeerClosed(null));
                            return;
                        }

                        Interlocked.Exchange(ref _lastSentMs, _clock.MonotonicMs());
                        KickTimer();
                    }

                    // 载荷超限（调用方保证不会发生）时只丢弃这一条
                }

                if (msg is Heartbeat)
                {
                    // 写出或跳过都要让计时循环重新计算：排队期间它只等无响应时刻
                    Volatile.Write(ref _heartbeatQueued, 0);
                    KickTimer();
                }

                if (item.CloseAfter is { } reason)
                {
                    Terminate(reason);
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>心跳出队时如果最近 HeartbeatMs 内已经发送过其他帧，就不再发送（只在空闲满 5 s 时发送 HEARTBEAT）。</summary>
    private bool SkipHeartbeat() => _clock.MonotonicMs() - Interlocked.Read(ref _lastSentMs) < _timings.HeartbeatMs;

    private Outgoing? NextOutgoing()
    {
        if (_p0.Reader.TryRead(out var a))
        {
            Interlocked.Add(ref _queuedBytes, -a.Bytes);
            return a;
        }

        if (_p1.Reader.TryRead(out var b))
        {
            Interlocked.Add(ref _queuedBytes, -b.Bytes);
            return b;
        }

        return PollSources() is { } m ? new Outgoing(m, null) : null;
    }

    private ProtocolMessage? PollSources()
    {
        lock (_sources)
        {
            var n = _sources.Count;
            for (var k = 0; k < n; k++)
            {
                var i = (_nextSource + k) % n;
                if (_sources[i].Source.Poll() is { } m)
                {
                    _nextSource = (i + 1) % n;
                    return m;
                }
            }

            return null;
        }
    }

    // ---- 计时：空闲 5 s 发送 HEARTBEAT；15 s 未收到任何帧以“对方无响应”关闭 ----

    private async Task TimerLoopAsync(CancellationToken ct)
    {
        try
        {
            while (true)
            {
                // 先清掉积压的唤醒，再读代数：之后的每次写出都会留下新的唤醒，不会被这里吞掉
                while (_timerKick.Reader.TryRead(out _))
                {
                }

                var gen = Interlocked.Read(ref _kickGen);

                var now = _clock.MonotonicMs();
                var deadAt = Interlocked.Read(ref _lastReceivedMs) + _timings.UnresponsiveMs;
                if (now >= deadAt)
                {
                    Terminate(new CloseReason.PeerUnresponsive());
                    return;
                }

                var beatAt = Interlocked.Read(ref _lastSentMs) + _timings.HeartbeatMs;
                if (now >= beatAt && Volatile.Read(ref _heartbeatQueued) == 0 && Volatile.Read(ref _closing) == 0)
                {
                    Volatile.Write(ref _heartbeatQueued, 1);
                    _p0.Writer.TryWrite(new Outgoing(Heartbeat.Instance, null));
                    Wake();
                }

                var next = Volatile.Read(ref _heartbeatQueued) == 1 ? deadAt : Math.Min(beatAt, deadAt);
                using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var delay = Task.Delay(TimeSpan.FromMilliseconds(Math.Max(1, next - now)), _clock.Time, delayCts.Token);
                var kick = _timerKick.Reader.WaitToReadAsync(delayCts.Token).AsTask();
                // 还有积压的唤醒时不公布“已挂起”：马上会重新计算，否则测试可能在重新计算之前推进时钟
                if (_timerKick.Reader.Count == 0)
                {
                    Interlocked.Exchange(ref _armedGen, gen);
                    Interlocked.Exchange(ref _armedAt, next);
                }
                await Task.WhenAny(delay, kick).ConfigureAwait(false);
                Interlocked.Exchange(ref _armedAt, -1);
                await delayCts.CancelAsync().ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
            }
        }
        catch (OperationCanceledException)
        {
        }
    }
}
