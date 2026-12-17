using System.Threading.Channels;
using LanTransfer.Domain;
using LanTransfer.Engine.Ports;
using LanTransfer.Protocol;

namespace LanTransfer.Engine;

/// <summary>已注册的 Session：与一个对端设备之间唯一的已认证连接（C1.11）。</summary>
public sealed class Session
{
    private readonly TaskCompletionSource _unregistered = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal Session(PeerIdentity peer, DeviceId initiator, Connection connection, LocalInterface? via, bool initiatedLocally)
    {
        Peer = peer;
        Initiator = initiator;
        Connection = connection;
        Via = via;
        InitiatedLocally = initiatedLocally;
    }

    public PeerIdentity Peer { get; }

    /// <summary>发起方设备 ID（同时互连去重用）。</summary>
    public DeviceId Initiator { get; }

    /// <summary>连接所在的本地接口；找不到时为 null。</summary>
    public LocalInterface? Via { get; }

    public bool InitiatedLocally { get; }

    internal Connection Connection { get; }

    internal Task Unregistered => _unregistered.Task;

    public SessionInfo Info => new(Peer, Connection.Remote, InitiatedLocally, Connection.Version);

    /// <summary>应用消息（单一消费者，通常是 EngineHost 的分发器）；Session 关闭后通道完成。</summary>
    public ChannelReader<ProtocolMessage> Incoming => Connection.Incoming;

    public Task<CloseReason> Closed => Connection.Closed;

    public bool IsOpen => !Connection.IsClosedState;

    public ProtocolVersion Version => Connection.Version;

    public bool Send(ProtocolMessage msg, Priority priority = Priority.Control) => Connection.Enqueue(msg, priority);

    public ChunkSourceHandle AttachChunkSource(IChunkSource src) => Connection.AttachChunkSource(src);

    public override string ToString() => $"Session({Peer.DeviceId}, initiator={Initiator})";

    internal void MarkUnregistered() => _unregistered.TrySetResult();
}

/// <summary>握手完成、intent 为 PAIR / QR_PAIR 的连接（Pending），由 PairingService 驱动。</summary>
public sealed class PendingConnection
{
    private readonly SessionManager _manager;

    internal PendingConnection(PeerIdentity peer, Intent intent, Role role, Connection connection, LocalInterface? via, SessionManager manager)
    {
        Peer = peer;
        Intent = intent;
        Role = role;
        Connection = connection;
        Via = via;
        _manager = manager;
    }

    public PeerIdentity Peer { get; }

    public Intent Intent { get; }

    public Role Role { get; }

    public LocalInterface? Via { get; }

    internal Connection Connection { get; }

    /// <summary>收到的配对消息（只有一个消费者）。</summary>
    public ChannelReader<ProtocolMessage> Incoming => Connection.Incoming;

    public Task<CloseReason> Closed => Connection.Closed;

    public SocketAddr Remote => Connection.Remote;

    public bool Send(ProtocolMessage msg) => Connection.Enqueue(msg, Priority.Control);

    /// <summary>写出 <paramref name="last"/>（可为 null）后关闭。</summary>
    public void Close(ProtocolMessage? last = null) => Connection.SendAndClose(last, new CloseReason.Local(SessionCloseReason.Normal));

    /// <summary>配对完成（对方此时已是 Trusted_Device）：转为 Session 并注册；连接已关闭时返回 null。</summary>
    public Session? Promote() => _manager.Promote(this);

    /// <summary>配对状态机开始等待对方的 PAIR_COMPLETE（接收方 / 显示方，D3）；在此之前收到的 PAIR_COMPLETE 按协议错误关闭连接。</summary>
    internal void ExpectComplete() => Connection.ExpectPairComplete();
}

/// <summary>
/// 会话管理（设计 C4.1、C1.11），与 Kotlin 侧 <c>SessionManager</c> 同名镜像：监听与入站握手、出站 open（Device / Address / Qr 目标、
/// 10 s 共用预算、扫码每地址 5 s）、同一对端的 open 合并、同时互连去重、SESSION_RESULT 处理，以及接口消失检测。
/// 同时互连的判定规则与 Kotlin 侧的类注释相同（见 progress.md“任务 15 记录”）。
/// </summary>
public sealed class SessionManager : IDisposable
{
    /// <summary>尚未成为 Session 的入站连接（握手中与 Pending）的总数上限（R1）。</summary>
    internal const int MaxPreTrustInbound = 16;

    /// <summary>同一来源 IP 尚未成为 Session 的入站连接数上限（R1）。</summary>
    internal const int MaxPreTrustInboundPerIp = 4;

    /// <summary>监听端口：42580 → 42590–42599 → 系统分配（5.7、5.9）。</summary>
    public static readonly IReadOnlyList<int> ListenPorts = [ProtocolConstants.DefaultPort, .. Enumerable.Range(42590, 10), 0];

    private readonly ITransport _transport;
    private readonly INetworkMonitor _network;
    private readonly DeviceIdentity _identity;
    private readonly DeviceType _deviceType;
    private readonly ITrustStore _trust;
    private readonly IClock _clock;
    private readonly IEphemeralKeySource _keys;
    private readonly Func<string> _displayName;
    private readonly Func<DeviceId, SocketAddr?> _addressBook;
    private readonly ProtocolVersion _version;
    private readonly SessionTimings _timings;
    private readonly LocalNetworkGuard _guard;
    private readonly Lock _gate = new();
    private readonly Dictionary<DeviceId, Session> _registered = new();
    private readonly Dictionary<DeviceId, Attempt> _outgoing = new();
    private readonly HashSet<Live> _live = [];

    /// <summary>正在握手的套接字（尚未成为 Connection）；ShutdownAsync 时一并关闭，让握手立即失败（AU-D16）。只在 _gate 内访问。</summary>
    private readonly HashSet<ITcpConn> _handshaking = [];

    /// <summary>
    /// 网络已停止（AU-D16）：ShutdownAsync 之后、下一次 StartListening 之前为 true，期间不再建立连接、不再注册 Session。
    /// 以前正在进行的握手在停止后照常完成，并注册新的 Session。只在 _gate 内读写。
    /// </summary>
    private bool _stopped;
    private readonly ObservableState<ValueMap<DeviceId, SessionInfo>> _sessions = new(ValueMap<DeviceId, SessionInfo>.Empty);
    private readonly Subject<SessionEvent> _events = new();
    private readonly Subject<InboundFailure> _failures = new();
    private readonly Channel<PendingConnection> _pending = Channel.CreateUnbounded<PendingConnection>();

    // R1：尚未成为 Session 的入站连接（握手中与 Pending）占用的名额，总数与按来源 IP 计；只在 _gate 内访问
    private readonly Dictionary<Ipv4, int> _preTrustByIp = new();

    // 已建立 Connection、仍占用名额的入站连接及其来源 IP；注册为 Session 或关闭时归还
    private readonly Dictionary<Connection, Ipv4> _preTrustConns = new(ReferenceEqualityComparer.Instance);
    private int _preTrustTotal;

    // R2：每次 CloseAsync（按对端关闭，解除配对走这里）加 1，只在 _gate 内修改。注册前在锁外读信任，
    // 读之前记下它；进入注册临界区时若已变化，说明读信任期间可能发生了解除配对，改为在锁内重读（见 TrustRead）
    private long _closeEpoch;
    private readonly CancellationTokenSource _cts = new();
    private readonly IDisposable _interfaceWatch;
    private ITcpListener? _listener;

    public SessionManager(
        ITransport transport,
        INetworkMonitor network,
        DeviceIdentity identity,
        DeviceType deviceType,
        ITrustStore trust,
        IClock clock,
        IEphemeralKeySource? keys = null,
        Func<string>? displayName = null,
        Func<DeviceId, SocketAddr?>? addressBook = null,
        ProtocolVersion? version = null,
        SessionTimings? timings = null)
    {
        _transport = transport;
        _network = network;
        _identity = identity;
        _deviceType = deviceType;
        _trust = trust;
        _clock = clock;
        _keys = keys ?? EphemeralKeySource.Secure;
        _displayName = displayName ?? (() => identity.DisplayName);
        _addressBook = addressBook ?? (_ => null);
        _version = version ?? ProtocolVersion.Current;
        _timings = timings ?? SessionTimings.Default;
        _guard = new LocalNetworkGuard(transport, network);
        _interfaceWatch = network.Interfaces.Subscribe(OnInterfaces);
    }

    /// <summary>一次出站尝试（同一对端的并发 open 共用）。</summary>
    private sealed class Attempt
    {
        public TaskCompletionSource<OpenResult> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public volatile bool Authenticated;

        public volatile bool Aborted;

        public volatile ITcpConn? Sock;

        public volatile Connection? Connection;
    }

    /// <summary>ConnectToAsync 中 msg2 之后由 Decide 选定（或登记）的尝试。</summary>
    private sealed class Tracked
    {
        public Attempt? Attempt { get; set; }

        /// <summary>Decide 以 SESSION 继续、把 Attempt 登记到 _outgoing 时的对端设备 ID。</summary>
        public DeviceId? Registered { get; set; }
    }

    /// <summary>一条存活的连接及其本地地址（接口消失检测用）。</summary>
    private sealed record Live(Connection Connection, Ipv4 LocalIp, Task Removed);

    public IObservableState<ValueMap<DeviceId, SessionInfo>> Sessions => _sessions;

    public IObservable<SessionEvent> Events => _events;

    public IObservable<InboundFailure> InboundFailures => _failures;

    /// <summary>入站的配对连接（intent = PAIR / QR_PAIR），交给 PairingService。</summary>
    public ChannelReader<PendingConnection> PendingInbound => _pending.Reader;

    private LocalIdentity Local => new(_identity.DeviceId, _identity.KeyPair, _displayName(), _deviceType);

    private DeviceId SelfId => _identity.DeviceId;

    public Session? GetSession(DeviceId peer)
    {
        lock (_gate)
        {
            return _registered.GetValueOrDefault(peer);
        }
    }

    /// <summary>
    /// 在锁内调用。已登记且连接未关闭的 Session：连接关闭后要等关闭回调运行才注销，这段时间里旧 Session 仍在表中，
    /// 不能再当作可用的 Session 返回给调用方或用来判定重复连接。
    /// </summary>
    private Session? LiveLocked(DeviceId peer) => _registered.GetValueOrDefault(peer) is { IsOpen: true } s ? s : null;

    public void Dispose()
    {
        _interfaceWatch.Dispose();
        _cts.Cancel();
    }

    private void OnInterfaces(ValueList<LocalInterface> ifaces)
    {
        var addresses = ifaces.Select(i => i.Address).ToHashSet();
        List<Live> lost;
        lock (_gate)
        {
            lost = [.. _live.Where(l => !addresses.Contains(l.LocalIp))];
        }

        foreach (var l in lost)
        {
            l.Connection.Close(new CloseReason.LocalNetworkLost());
        }
    }

    // ---- 监听 ----

    /// <summary>依次尝试 42580、42590–42599，最后由系统分配（5.7、5.9）。</summary>
    public ListenResult StartListening()
    {
        lock (_gate)
        {
            _stopped = false;
        }

        if (_transport.Listen(ListenPorts) is not { } l)
        {
            return new ListenResult.Failed();
        }

        _listener = l;
        var ct = _cts.Token;
        _ = Task.Run(
            async () =>
            {
                try
                {
                    while (await l.AcceptAsync(ct).ConfigureAwait(false) is { } c)
                    {
                        _ = Task.Run(() => HandleInboundAsync(c, ct), CancellationToken.None);
                    }
                }
                catch (OperationCanceledException)
                {
                }
            },
            CancellationToken.None);
        return new ListenResult.Ok(l.Port);
    }

    /// <summary>停止监听并主动关闭全部 Session 与 Pending 连接（21.4、21.9）。</summary>
    public async Task ShutdownAsync(SessionCloseReason reason)
    {
        _listener?.Close();
        _listener = null;
        List<Live> all;
        List<Session> sessions;
        List<ITcpConn> raw;
        lock (_gate)
        {
            // 置位之后新建的连接一律被拒绝（NewConnection），所以这里取到的就是全部连接
            _stopped = true;
            all = [.. _live];
            sessions = [.. _registered.Values];
            raw = [.. _handshaking];
        }

        foreach (var r in raw)
        {
            r.Close();
        }

        foreach (var l in all)
        {
            l.Connection.SendAndClose(new SessionClose(reason), new CloseReason.Local(reason));
        }

        foreach (var s in sessions)
        {
            s.Connection.SendAndClose(new SessionClose(reason), new CloseReason.Local(reason));
        }

        await Task.WhenAll([.. all.Select(l => l.Removed), .. sessions.Select(s => s.Unregistered)]).ConfigureAwait(false);
    }

    /// <summary>主动关闭与 <paramref name="peer"/> 的 Session（先发 SESSION_CLOSE）。</summary>
    public async Task CloseAsync(DeviceId peer, SessionCloseReason reason)
    {
        Session? s;
        lock (_gate)
        {
            Volatile.Write(ref _closeEpoch, _closeEpoch + 1);
            s = _registered.GetValueOrDefault(peer);
        }

        if (s is not null)
        {
            await s.Connection.CloseGracefullyAsync(reason).ConfigureAwait(false);
            await s.Unregistered.ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 锁外读到的信任记录（R2）。解除配对先删除信任、再调用 <see cref="CloseAsync"/>：
    /// 删除在读之前完成时读到 null，拒绝；删除与读重叠、CloseAsync 在注册临界区之前时 epoch 已变，<see cref="Current"/> 在锁内重读，读到 null，拒绝；
    /// CloseAsync 在注册临界区之后时，它在表中找到刚注册的 Session 并关闭。
    /// 因此不必在锁内读信任库（SQLite 读写共用一把锁，长写事务期间会让锁内等待）；只有 epoch 变化时才在锁内重读。
    /// </summary>
    private readonly struct TrustRead
    {
        private readonly SessionManager _owner;
        private readonly DeviceId _peer;
        private readonly long _epoch;
        private readonly TrustedDevice? _value;

        public TrustRead(SessionManager owner, DeviceId peer)
        {
            _owner = owner;
            _peer = peer;
            _epoch = Volatile.Read(ref owner._closeEpoch);
            _value = owner._trust.Get(peer);
        }

        /// <summary>在 _gate 内调用。</summary>
        public TrustedDevice? Current() => _owner._closeEpoch == _epoch ? _value : _owner._trust.Get(_peer);
    }

    private async Task HandleInboundAsync(ITcpConn conn, CancellationToken ct)
    {
        Ipv4? reserved = null;
        var handedOver = false;
        try
        {
            if (_guard.AcceptInbound(conn) is not { } route)
            {
                conn.Close(); // 来源不在本地子网内：静默关闭（2.9）
                return;
            }

            var from = conn.Remote.Ip;
            if (!ReserveInbound(from))
            {
                conn.Close(); // R1：未建立信任的入站连接总数或该来源 IP 的数量已满：不做握手，直接关闭
                return;
            }

            reserved = from;
            var deadline = _clock.MonotonicMs() + _timings.InboundHandshakeMs;
            if (!BeginHandshake(conn))
            {
                conn.Close(); // 网络已停止（AU-D16）
                return;
            }

            HandshakeOutcome h;
            try
            {
                h = await Handshake.RespondAsync(conn, Local, _keys, _clock, deadline, _version, ct).ConfigureAwait(false);
            }
            finally
            {
                EndHandshake(conn);
            }

            if (h is not HandshakeOutcome.Done done)
            {
                conn.Close();
                if (h is HandshakeOutcome.Failed { Failure: OpenFailure.VersionIncompatible or OpenFailure.HandshakeAuthFailed } f)
                {
                    _failures.OnNext(new InboundFailure(conn.Remote, null, f.Failure));
                }

                return;
            }

            var peer = done.Peer;
            if (peer.DeviceId == SelfId)
            {
                conn.Close();
                return;
            }

            // 名额随连接移交：注册为 Session 或连接关闭时归还
            if (NewConnection(conn, done, Role.Responder, inboundFrom: from) is not { } c)
            {
                conn.Close(); // 网络已停止（AU-D16）
                return;
            }

            handedOver = true;
            if (done.Intent == Intent.Session)
            {
                AcceptSession(c, peer, route.Via);
            }
            else if (_trust.Get(peer.DeviceId) is { } trusted && trusted.PublicKey != peer.PublicKey)
            {
                // AU-L16：设备 ID 已在信任列表中、公钥却不同：不进入配对，按公钥不一致关闭并显示安全警告。
                // 否则用户接受后旧公钥会被替换；发起方遇到同样情况时也是停止并警告
                c.Close(new CloseReason.Local(SessionCloseReason.Normal));
                _failures.OnNext(new InboundFailure(conn.Remote, peer.DeviceId, new OpenFailure.KeyMismatch(trusted.DisplayName)));
            }
            else
            {
                _pending.Writer.TryWrite(new PendingConnection(peer, done.Intent, Role.Responder, c, route.Via, this));
            }
        }
        catch (OperationCanceledException)
        {
            conn.Close();
        }
        catch (Exception)
        {
            // 兜底：入站处理在后台任务里运行，未预期的异常不能让套接字一直留着；
            // 名额已随连接移交时，连接因套接字关闭而结束，由它的关闭回调归还名额
            conn.Close();
        }
        finally
        {
            // 名额只归还一次：移交之前由这里归还，移交之后由连接的关闭回调或注册归还
            if (reserved is { } ip && !handedOver)
            {
                lock (_gate)
                {
                    ReleaseInboundLocked(ip);
                }
            }
        }
    }

    /// <summary>占用 1 个入站名额（R1）；总数或 <paramref name="ip"/> 的数量已到上限时返回 false。</summary>
    private bool ReserveInbound(Ipv4 ip)
    {
        lock (_gate)
        {
            var n = _preTrustByIp.GetValueOrDefault(ip);
            if (_preTrustTotal >= MaxPreTrustInbound || n >= MaxPreTrustInboundPerIp)
            {
                return false;
            }

            _preTrustTotal++;
            _preTrustByIp[ip] = n + 1;
            return true;
        }
    }

    /// <summary>在锁内调用：归还 <paramref name="ip"/> 的 1 个名额。</summary>
    private void ReleaseInboundLocked(Ipv4 ip)
    {
        _preTrustTotal--;
        var n = _preTrustByIp.GetValueOrDefault(ip, 1) - 1;
        if (n <= 0)
        {
            _preTrustByIp.Remove(ip);
        }
        else
        {
            _preTrustByIp[ip] = n;
        }
    }

    /// <summary>在锁内调用：<paramref name="c"/> 注册为 Session 或已关闭时归还它占用的名额；每条连接只归还一次。</summary>
    private void ReleaseInboundLocked(Connection c)
    {
        if (_preTrustConns.Remove(c, out var ip))
        {
            ReleaseInboundLocked(ip);
        }
    }

    /// <summary>当前占用的入站名额数（测试用）。</summary>
    internal int PreTrustCount
    {
        get
        {
            lock (_gate)
            {
                return _preTrustTotal;
            }
        }
    }

    /// <summary>接收方处理 intent = SESSION（C1.11）。</summary>
    private void AcceptSession(Connection c, PeerIdentity peer, LocalInterface? via)
    {
        SessionResultCode? refused = null;
        string? mismatchName = null;
        Session? superseded = null;
        Attempt? abandoned = null;
        Session? duplicateOf = null;
        Session? accepted = null;
        var shuttingDown = false;
        var read = new TrustRead(this, peer.DeviceId);
        lock (_gate)
        {
            var p = peer.DeviceId;

            // R2：信任在锁外读取，这里核对读取期间没有并发的解除配对（见 TrustRead）
            var trusted = read.Current();
            if (_stopped)
            {
                shuttingDown = true; // AU-D16：网络已停止，不再注册
            }
            else if (trusted is null || trusted.PublicKey != peer.PublicKey)
            {
                refused = trusted is null ? SessionResultCode.NotTrusted : SessionResultCode.KeyMismatch;
                mismatchName = trusted?.DisplayName;
            }
            else
            {
                var peerSmaller = p.Value.CompareTo(SelfId.Value) < 0;
                var s = LiveLocked(p);
                var o = _outgoing.GetValueOrDefault(p);
                var accept = s is not null ? s.Initiator == p || peerSmaller
                    : o is { Authenticated: true } ? peerSmaller
                    : true;
                if (!accept)
                {
                    duplicateOf = s;
                }
                else
                {
                    if (_registered.Remove(p, out var old))
                    {
                        superseded = old;
                    }

                    if (o is not null)
                    {
                        o.Aborted = true;
                        _outgoing.Remove(p);
                        abandoned = o;
                    }

                    // 先转为 Active 再回复 ACCEPTED（AU-D1）：写循环可能立刻发出 ACCEPTED，对方随即发来应用消息，
                    // 此时连接若仍是 Pending，读循环会把它当作违规而拒绝这个合法的 Session
                    c.Activate();
                    c.Enqueue(new SessionResult(SessionResultCode.Accepted), Priority.Control);
                    accepted = Register(c, peer, initiator: p, via);
                }
            }
        }

        if (shuttingDown)
        {
            c.Close(new CloseReason.Local(SessionCloseReason.Normal));
            return;
        }

        if (refused is { } code)
        {
            c.SendAndClose(new SessionResult(code), new CloseReason.Local(SessionCloseReason.Normal));
            if (mismatchName is not null)
            {
                _failures.OnNext(new InboundFailure(c.Remote, peer.DeviceId, new OpenFailure.KeyMismatch(mismatchName)));
            }

            return;
        }

        if (accepted is null)
        {
            c.SendAndClose(new SessionResult(SessionResultCode.Duplicate), new CloseReason.Local(SessionCloseReason.Duplicate));
            duplicateOf?.Send(Heartbeat.Instance);
            return;
        }

        superseded?.Connection.Close(new CloseReason.Superseded());
        if (abandoned is not null)
        {
            abandoned.Result.TrySetResult(new OpenResult.Ok(accepted));
            Abandon(abandoned);
        }

        AfterRegister(accepted);
    }

    /// <summary>放弃一次出站尝试：已完成握手的发 SESSION_CLOSE(DUPLICATE)，否则直接关闭套接字。</summary>
    private static void Abandon(Attempt a)
    {
        if (a.Connection is { } c)
        {
            c.SendAndClose(new SessionClose(SessionCloseReason.Duplicate), new CloseReason.Local(SessionCloseReason.Duplicate));
        }
        else
        {
            a.Sock?.Close();
        }
    }

    /// <summary>在锁内调用。</summary>
    private Session Register(Connection c, PeerIdentity peer, DeviceId initiator, LocalInterface? via)
    {
        var s = new Session(peer, initiator, c, via, initiatedLocally: initiator == SelfId);
        ReleaseInboundLocked(c);
        _registered[peer.DeviceId] = s;
        PublishLocked();
        return s;
    }

    private void PublishLocked() => _sessions.Value = new ValueMap<DeviceId, SessionInfo>(_registered.Select(kv => KeyValuePair.Create(kv.Key, kv.Value.Info)));

    /// <summary>注册之后：发出事件、更新可信设备名称（9.6）与最近成功地址（C4.1）、存在 Session 时加快接口轮询（18.8）、关闭时注销。</summary>
    private void AfterRegister(Session s)
    {
        _events.OnNext(new SessionEvent.Opened(s));
        if (_trust.Get(s.Peer.DeviceId) is { } t && t.DisplayName != s.Peer.DisplayName)
        {
            _trust.UpdateName(s.Peer.DeviceId, s.Peer.DisplayName);
        }

        if (s.InitiatedLocally)
        {
            _trust.RecordAddress(s.Peer.DeviceId, s.Connection.Remote.Ip, s.Connection.Remote.Port);
        }

        _network.SetFastPolling(true);
        _ = s.Closed.ContinueWith(
            t =>
            {
                try
                {
                    bool anyLeft;
                    lock (_gate)
                    {
                        if (_registered.TryGetValue(s.Peer.DeviceId, out var cur) && ReferenceEquals(cur, s))
                        {
                            _registered.Remove(s.Peer.DeviceId);
                            PublishLocked();
                        }

                        anyLeft = _registered.Count > 0;
                    }

                    if (!anyLeft)
                    {
                        _network.SetFastPolling(false);
                    }

                    _events.OnNext(new SessionEvent.Closed(s, t.Result));
                }
                finally
                {
                    s.MarkUnregistered();
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    internal Session? Promote(PendingConnection p)
    {
        Session? old;
        Session? s;
        lock (_gate)
        {
            if (p.Connection.IsClosedState)
            {
                return null;
            }

            if (_stopped)
            {
                // 网络已停止（AU-D16）：不注册，关闭连接（锁外关闭）
                old = null;
                s = null;
            }
            else
            {
                _registered.Remove(p.Peer.DeviceId, out old);
                p.Connection.Activate();
                s = Register(p.Connection, p.Peer, initiator: p.Role == Role.Initiator ? SelfId : p.Peer.DeviceId, p.Via);
            }
        }

        if (s is null)
        {
            p.Connection.Close(new CloseReason.Local(SessionCloseReason.Normal));
            return null;
        }

        old?.Connection.Close(new CloseReason.Superseded());
        AfterRegister(s);
        return s;
    }

    /// <summary>登记正在握手的套接字（AU-D16）；网络已停止时返回 false，调用方关闭套接字。</summary>
    private bool BeginHandshake(ITcpConn conn)
    {
        lock (_gate)
        {
            if (_stopped)
            {
                return false;
            }

            _handshaking.Add(conn);
            return true;
        }
    }

    private void EndHandshake(ITcpConn conn)
    {
        lock (_gate)
        {
            _handshaking.Remove(conn);
        }
    }

    /// <summary>
    /// <paramref name="inboundFrom"/> 非 null 时，这条入站连接接过 HandleInboundAsync 占用的名额（R1）。
    /// 网络已停止时返回 null（AU-D16），调用方关闭套接字：ShutdownAsync 置位之后不再有新的连接进入 _live。
    /// </summary>
    private Connection? NewConnection(ITcpConn conn, HandshakeOutcome.Done done, Role role, Ipv4? inboundFrom = null)
    {
        lock (_gate)
        {
            if (_stopped)
            {
                return null;
            }
        }

        var c = new Connection(conn, done.Reader, role, done.Version, done.Send, done.Receive, _clock, _timings, done.Intent);
        var removed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entry = new Live(c, conn.Local.Ip, removed.Task);
        lock (_gate)
        {
            if (_stopped)
            {
                return null;
            }

            _live.Add(entry);
            if (inboundFrom is { } ip)
            {
                _preTrustConns[c] = ip;
            }
        }

        _ = c.Closed.ContinueWith(
            _ =>
            {
                try
                {
                    lock (_gate)
                    {
                        _live.Remove(entry);
                        ReleaseInboundLocked(c);
                    }
                }
                finally
                {
                    removed.TrySetResult();
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        c.Start();
        return c;
    }

    // ---- 出站 ----

    /// <summary>
    /// 建立连接。<paramref name="intent"/> 为 null 时收到 msg2 后按信任关系选择 SESSION 或 PAIR；PAIR / QR_PAIR 由 PairingService 显式传入
    /// （传入 SESSION 等同于 null）。Qr 目标总是 QR_PAIR。
    /// </summary>
    public Task<OpenResult> OpenAsync(Target target, Intent? intent = null)
    {
        var pairIntent = intent is Intent.Session ? null : intent;
        return target switch
        {
            Target.Device d => OpenDeviceAsync(d.Id, pairIntent),
            Target.Address a => ConnectToAsync(a.Ip, a.Port, expected: null, pairIntent, qr: null, _clock.MonotonicMs() + _timings.OpenMs, preset: null),
            Target.Qr q => OpenQrAsync(q.Payload),
            _ => throw new ArgumentOutOfRangeException(nameof(target)),
        };
    }

    private async Task<OpenResult> OpenDeviceAsync(DeviceId id, Intent? pairIntent)
    {
        var deadline = _clock.MonotonicMs() + _timings.OpenMs;
        var announced = _addressBook(id);
        SocketAddr? remembered = _trust.Get(id) is { LastAddress: { } ip, LastPort: { } port } ? new SocketAddr(ip, port) : null;
        var address = announced ?? remembered;
        if (pairIntent is not null)
        {
            return address is { } addr
                ? await ConnectToAsync(addr.Ip, addr.Port, id, pairIntent, qr: null, deadline, preset: null).ConfigureAwait(false)
                : new OpenResult.Failed(new OpenFailure.Unreachable());
        }

        Attempt attempt;
        var fresh = false;
        lock (_gate)
        {
            if (LiveLocked(id) is { } existing)
            {
                return new OpenResult.Ok(existing);
            }

            if (!_outgoing.TryGetValue(id, out attempt!))
            {
                attempt = new Attempt();
                _outgoing[id] = attempt;
                fresh = true;
            }
        }

        if (fresh)
        {
            _ = Task.Run(
                async () =>
                {
                    OpenResult r = new OpenResult.Failed(new OpenFailure.Timeout());
                    try
                    {
                        // AU-L17：先用最近一次成功连接（已认证）的地址，连接层失败时再用发现公告中的地址
                        var candidates = new List<SocketAddr>();
                        foreach (var c in new[] { remembered, announced })
                        {
                            if (c is { } v && !candidates.Contains(v))
                            {
                                candidates.Add(v);
                            }
                        }

                        r = await ConnectCandidatesAsync(candidates, id, deadline, attempt).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        r = new OpenResult.Failed(new OpenFailure.Timeout());
                    }
                    catch (Exception)
                    {
                        r = new OpenResult.Failed(new OpenFailure.Unreachable()); // 兜底：未预期的异常不让等待者无限等待
                    }
                    finally
                    {
                        attempt.Result.TrySetResult(r);
                        lock (_gate)
                        {
                            if (_outgoing.TryGetValue(id, out var cur) && ReferenceEquals(cur, attempt))
                            {
                                _outgoing.Remove(id);
                            }
                        }
                    }
                },
                CancellationToken.None);
            return await attempt.Result.Task.ConfigureAwait(false);
        }

        // 加入同一对端进行中的尝试：在本次预算（另加关闭宽限）内等待，发起者异常结束时也不会无限等待（S4）
        var joined = await Deadline.RunAsync(_clock, deadline + _timings.CloseGraceMs, t => attempt.Result.Task.WaitAsync(t), _cts.Token).ConfigureAwait(false);
        return joined.Expired ? new OpenResult.Failed(new OpenFailure.Timeout()) : joined.Value;
    }

    /// <summary>
    /// 按顺序尝试可信设备的候选地址（AU-L17）。以前只用发现公告中的地址：公告未经认证，地址错误或被伪造时连接失败，
    /// 也不回退到已知可用的地址。除最后一个外，每个地址最多用剩余预算的一半；只在连接层失败（对方不可达、拒绝、
    /// 超时、不是本协议）且尚未认证对方时换下一个地址。公钥不一致等认证结果直接返回，照常提示。
    /// </summary>
    private async Task<OpenResult> ConnectCandidatesAsync(IReadOnlyList<SocketAddr> candidates, DeviceId id, long deadline, Attempt attempt)
    {
        OpenResult last = new OpenResult.Failed(new OpenFailure.Unreachable());
        for (var i = 0; i < candidates.Count; i++)
        {
            var now = _clock.MonotonicMs();
            if (now >= deadline)
            {
                return new OpenResult.Failed(new OpenFailure.Timeout());
            }

            var isLast = i == candidates.Count - 1;
            var until = isLast ? deadline : now + ((deadline - now) / 2);
            // RV-D7：认证对方之后（等 SESSION_RESULT）用总预算，不受本地址的一半预算限制
            last = await ConnectToAsync(candidates[i].Ip, candidates[i].Port, id, null, qr: null, until, attempt, resultDeadline: deadline).ConfigureAwait(false);
            if (isLast || attempt.Aborted || attempt.Authenticated || !RetriesNextAddress(last))
            {
                return last;
            }
        }

        return last;
    }

    /// <summary>
    /// 这个地址上没有要找的设备、可以换下一个地址的失败。RV-D6：最近地址可能已分配给本机（SelfConnection），
    /// 或上面是另一个服务、另一个版本的程序（ProtocolError、VersionIncompatible），以前这几种直接返回，换了地址的设备一直连不上。
    /// 是否已认证对方由调用方另外判断。
    /// </summary>
    private static bool RetriesNextAddress(OpenResult r) =>
        r is OpenResult.Failed
        {
            Failure: OpenFailure.Unreachable or OpenFailure.Refused or OpenFailure.Timeout or OpenFailure.NoVersionResponse or OpenFailure.NotLocal
                or OpenFailure.SelfConnection or OpenFailure.ProtocolError or OpenFailure.VersionIncompatible,
        };

    private async Task<OpenResult> OpenQrAsync(QrPayload p)
    {
        var ifaces = _network.Interfaces.Value;
        var ips = p.Ipv4List.Select(b => new Ipv4(b)).ToList();
        var candidates = AddressRules.QrCandidates(ips, ifaces);
        if (candidates.Count == 0)
        {
            var self = ips.Any(ip => AddressRules.Classify(ip, ifaces) is Route.Self);
            return new OpenResult.Failed(self ? new OpenFailure.SelfConnection() : new OpenFailure.NotLocal());
        }

        OpenFailure last = new OpenFailure.Unreachable();
        foreach (var (ip, _) in candidates)
        {
            var r = await ConnectToAsync(ip, p.Port, expected: null, Intent.QrPair, p, _clock.MonotonicMs() + _timings.QrPerAddressMs, preset: null).ConfigureAwait(false);
            if (r is not OpenResult.Failed failed)
            {
                return r;
            }

            last = failed.Failure;
            if (StopsQr(last))
            {
                break;
            }
        }

        return new OpenResult.Failed(last);
    }

    /// <summary>扫码时遇到这些失败不再尝试后面的候选地址：安全类失败、版本不兼容与自连接；网络类失败继续尝试下一个。</summary>
    private static bool StopsQr(OpenFailure f) => f is OpenFailure.FingerprintMismatch or OpenFailure.HandshakeAuthFailed
        or OpenFailure.KeyMismatch or OpenFailure.VersionIncompatible or OpenFailure.SelfConnection;

    /// <summary>
    /// 一次连接尝试：LocalNetworkGuard → 前导 → NoiseXX（msg2 后做身份检查）→ SESSION_RESULT。
    /// <paramref name="preset"/> 是 Device 目标预先登记的尝试；Address 目标在 msg2 之后（知道对端设备 ID 时）才登记。
    /// </summary>
    private async Task<OpenResult> ConnectToAsync(Ipv4 ip, int port, DeviceId? expected, Intent? pairIntent, QrPayload? qr, long deadline, Attempt? preset, long? resultDeadline = null)
    {
        var ct = _cts.Token;
        var g = await _guard.ConnectAsync(ip, port, deadline - _clock.MonotonicMs(), ct).ConfigureAwait(false);
        if (g is not LocalNetworkGuard.Outcome.Connected connected)
        {
            return new OpenResult.Failed(((LocalNetworkGuard.Outcome.Failed)g).Failure);
        }

        var conn = connected.Conn;
        if (preset is not null)
        {
            preset.Sock = conn;
            if (preset.Aborted)
            {
                conn.Close();
                return await preset.Result.Task.ConfigureAwait(false);
            }
        }

        var track = new Tracked { Attempt = preset };
        OpenResult? result = null;
        try
        {
            result = await HandshakeAndResultAsync(connected, expected, pairIntent, qr, deadline, Math.Max(deadline, resultDeadline ?? deadline), track, ct).ConfigureAwait(false);
            return result;
        }
        finally
        {
            // 每条退出路径（含写 msg3 失败、异常与取消）都注销本次登记的出站尝试（S4）；
            // Address 目标的尝试由这里登记，加入它的 OpenDeviceAsync 也在这里得到结果
            if (track.Attempt is { } a && track.Registered is { } p)
            {
                lock (_gate)
                {
                    if (_outgoing.TryGetValue(p, out var cur) && ReferenceEquals(cur, a))
                    {
                        _outgoing.Remove(p);
                    }
                }

                if (!ReferenceEquals(a, preset))
                {
                    a.Result.TrySetResult(result ?? new OpenResult.Failed(new OpenFailure.Timeout()));
                }
            }
        }
    }

    private async Task<OpenResult> HandshakeAndResultAsync(
        LocalNetworkGuard.Outcome.Connected connected,
        DeviceId? expected,
        Intent? pairIntent,
        QrPayload? qr,
        long deadline,
        long resultDeadline,
        Tracked track,
        CancellationToken ct)
    {
        var conn = connected.Conn;
        if (!BeginHandshake(conn))
        {
            conn.Close(); // 网络已停止（AU-D16）
            return new OpenResult.Failed(new OpenFailure.Unreachable());
        }

        HandshakeOutcome outcome;
        try
        {
            outcome = await Handshake.InitiateAsync(
            conn,
            Local,
            _keys,
            _clock,
            deadline,
            _version,
            peer =>
            {
                var (decision, a) = Decide(peer, expected, pairIntent, qr, track.Attempt);
                track.Attempt = a;
                if (decision is Msg2Decision.Proceed { Intent: Intent.Session })
                {
                    track.Registered = peer.DeviceId;
                }

                return decision;
            },
            ct).ConfigureAwait(false);
        }
        finally
        {
            EndHandshake(conn);
        }

        HandshakeOutcome.Done done;
        switch (outcome)
        {
            case HandshakeOutcome.Failed f:
                conn.Close();
                return track.Attempt is { Aborted: true } aborted ? await aborted.Result.Task.ConfigureAwait(false) : new OpenResult.Failed(f.Failure);
            case HandshakeOutcome.Merged m:
                conn.Close();
                return await AwaitRetainedAsync(m.Peer.DeviceId, track.Attempt, resultDeadline).ConfigureAwait(false);
            default:
                done = (HandshakeOutcome.Done)outcome;
                break;
        }

        if (NewConnection(conn, done, Role.Initiator) is not { } c)
        {
            conn.Close(); // 网络已停止（AU-D16）
            return new OpenResult.Failed(new OpenFailure.Unreachable());
        }

        if (done.Intent != Intent.Session)
        {
            return new OpenResult.Pairing(new PendingConnection(done.Peer, done.Intent, Role.Initiator, c, connected.Via, this));
        }

        var at = track.Attempt!;
        at.Connection = c;
        if (at.Aborted)
        {
            Abandon(at);
            return await at.Result.Task.ConfigureAwait(false);
        }

        var first = await Deadline.RunAsync(_clock, resultDeadline, async t => await c.Incoming.WaitToReadAsync(t).ConfigureAwait(false) && c.Incoming.TryRead(out var m) ? m : null, ct)
            .ConfigureAwait(false);
        if (first.Expired)
        {
            c.Close(new CloseReason.Local(SessionCloseReason.Normal));
            return new OpenResult.Failed(new OpenFailure.Timeout());
        }

        if (at.Aborted)
        {
            Abandon(at);
            return await at.Result.Task.ConfigureAwait(false);
        }

        return await OnSessionResultAsync(c, done.Peer, first.Value, at, connected.Via, resultDeadline).ConfigureAwait(false);
    }

    private async Task<OpenResult> OnSessionResultAsync(Connection c, PeerIdentity peer, ProtocolMessage? first, Attempt a, LocalInterface via, long deadline)
    {
        if (first is not SessionResult sr)
        {
            c.Close(new CloseReason.ProtocolError("expected SESSION_RESULT"));
            return new OpenResult.Failed(new OpenFailure.ProtocolError());
        }

        switch (sr.Result)
        {
            case SessionResultCode.Accepted:
                Session? old = null;
                Session? s = null;
                var untrusted = false;
                var shuttingDown = false;
                var read = new TrustRead(this, peer.DeviceId);
                lock (_gate)
                {
                    if (!a.Aborted && _stopped)
                    {
                        // 网络已停止（AU-D16）：不注册
                        if (_outgoing.TryGetValue(peer.DeviceId, out var cur0) && ReferenceEquals(cur0, a))
                        {
                            _outgoing.Remove(peer.DeviceId);
                        }

                        shuttingDown = true;
                    }
                    else if (!a.Aborted)
                    {
                        if (_outgoing.TryGetValue(peer.DeviceId, out var cur) && ReferenceEquals(cur, a))
                        {
                            _outgoing.Remove(peer.DeviceId);
                        }

                        // R2：msg2 之后本机可能已解除配对（删除会话）：注册前再查一次信任（锁外读取、锁内核对，见 TrustRead）
                        var t = read.Current();
                        if (t is null || t.PublicKey != peer.PublicKey)
                        {
                            untrusted = true;
                        }
                        else
                        {
                            _registered.Remove(peer.DeviceId, out old);
                            s = Register(c, peer, initiator: SelfId, via);
                        }
                    }
                }

                old?.Connection.Close(new CloseReason.Superseded());
                if (shuttingDown)
                {
                    c.Close(new CloseReason.Local(SessionCloseReason.Normal));
                    return new OpenResult.Failed(new OpenFailure.Unreachable());
                }

                if (untrusted)
                {
                    // 本机已不信任对方：不能报 NotTrusted（界面会提示“对方已解除配对”），按无法连接处理
                    c.SendAndClose(new SessionClose(SessionCloseReason.Unpaired), new CloseReason.Local(SessionCloseReason.Unpaired));
                    return new OpenResult.Failed(new OpenFailure.Unreachable());
                }

                if (s is null)
                {
                    Abandon(a);
                    return await a.Result.Task.ConfigureAwait(false);
                }

                AfterRegister(s);
                return new OpenResult.Ok(s);
            case SessionResultCode.NotTrusted:
                c.Close(new CloseReason.Local(SessionCloseReason.Normal));
                return new OpenResult.Failed(new OpenFailure.NotTrusted());
            case SessionResultCode.KeyMismatch:
                c.Close(new CloseReason.Local(SessionCloseReason.Normal));
                return new OpenResult.Failed(new OpenFailure.PeerKeyMismatch(_trust.Get(peer.DeviceId)?.DisplayName ?? peer.DisplayName));
            default:
                c.Close(new CloseReason.Local(SessionCloseReason.Duplicate));
                lock (_gate)
                {
                    if (_outgoing.TryGetValue(peer.DeviceId, out var cur) && ReferenceEquals(cur, a))
                    {
                        _outgoing.Remove(peer.DeviceId);
                    }
                }

                return await AwaitRetainedAsync(peer.DeviceId, a, deadline).ConfigureAwait(false);
        }
    }

    /// <summary>等待按 C1.11 保留下来的那条连接注册完成（在剩余预算内）。</summary>
    private async Task<OpenResult> AwaitRetainedAsync(DeviceId peer, Attempt? mine, long deadline)
    {
        if (mine is { Aborted: true })
        {
            return await mine.Result.Task.ConfigureAwait(false);
        }

        Attempt? other;
        lock (_gate)
        {
            if (LiveLocked(peer) is { } s)
            {
                return new OpenResult.Ok(s);
            }

            other = _outgoing.GetValueOrDefault(peer);
            if (ReferenceEquals(other, mine))
            {
                other = null;
            }
        }

        if (other is not null)
        {
            Attempt o = other;
            var r = await Deadline.RunAsync(_clock, deadline, t => o.Result.Task.WaitAsync(t), _cts.Token).ConfigureAwait(false);
            return r.Expired ? new OpenResult.Failed(new OpenFailure.Timeout()) : r.Value;
        }

        while (true)
        {
            var w = await Deadline.RunAsync(_clock, deadline, t => _sessions.FirstAsync(m => m.ContainsKey(peer), t), _cts.Token).ConfigureAwait(false);
            if (w.Expired)
            {
                return new OpenResult.Failed(new OpenFailure.Timeout());
            }

            Session? live;
            Session? closing;
            lock (_gate)
            {
                live = LiveLocked(peer);
                closing = live is null ? _registered.GetValueOrDefault(peer) : null;
            }

            if (live is not null)
            {
                return new OpenResult.Ok(live);
            }

            // 表中还是已关闭、尚未注销的旧 Session：等它注销后再等新的注册
            if (closing is not null)
            {
                var gone = await Deadline.RunAsync(
                    _clock,
                    deadline,
                    async t =>
                    {
                        await closing.Unregistered.WaitAsync(t).ConfigureAwait(false);
                        return true;
                    },
                    _cts.Token).ConfigureAwait(false);
                if (gone.Expired)
                {
                    return new OpenResult.Failed(new OpenFailure.Timeout());
                }
            }
        }
    }

    /// <summary>发起方读完 msg2 后的身份检查（规范第 6 节）与 intent 选择、同一对端合并。</summary>
    private (Msg2Decision Decision, Attempt? Attempt) Decide(PeerIdentity peer, DeviceId? expected, Intent? pairIntent, QrPayload? qr, Attempt? attempt)
    {
        (Msg2Decision, Attempt?) Stop(OpenFailure? f) => (new Msg2Decision.Stop(f), attempt);
        if (peer.DeviceId == SelfId)
        {
            return Stop(new OpenFailure.SelfConnection());
        }

        if (qr is not null && Bytes.Of(Fingerprint.Of(peer.PublicKey.Span)) != qr.Fingerprint)
        {
            return Stop(new OpenFailure.FingerprintMismatch());
        }

        if (expected is { } e && peer.DeviceId != e)
        {
            return Stop(new OpenFailure.Unreachable());
        }

        var trusted = _trust.Get(peer.DeviceId);
        if (trusted is not null && trusted.PublicKey != peer.PublicKey)
        {
            return Stop(new OpenFailure.KeyMismatch(trusted.DisplayName));
        }

        var intent = pairIntent ?? (trusted is not null ? Intent.Session : Intent.Pair);
        if (intent != Intent.Session)
        {
            return (new Msg2Decision.Proceed(intent), attempt);
        }

        lock (_gate)
        {
            if (attempt is { Aborted: true } || LiveLocked(peer.DeviceId) is not null)
            {
                return Stop(null);
            }

            var other = _outgoing.GetValueOrDefault(peer.DeviceId);
            if (other is not null && !ReferenceEquals(other, attempt))
            {
                return Stop(null);
            }

            var a = attempt ?? new Attempt();
            _outgoing[peer.DeviceId] = a;
            a.Authenticated = true;
            return (new Msg2Decision.Proceed(Intent.Session), a);
        }
    }
}
