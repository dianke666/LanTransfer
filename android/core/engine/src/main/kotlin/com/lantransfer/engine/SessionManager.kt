package com.lantransfer.engine

import com.lantransfer.domain.AddressRules
import com.lantransfer.domain.DeviceIdentity
import com.lantransfer.domain.Ipv4
import com.lantransfer.domain.LocalInterface
import com.lantransfer.domain.Route
import com.lantransfer.domain.TrustedDevice
import com.lantransfer.engine.ports.Clock
import com.lantransfer.engine.ports.NetworkMonitor
import com.lantransfer.engine.ports.SocketAddr
import com.lantransfer.engine.ports.TcpConn
import com.lantransfer.engine.ports.TcpListener
import com.lantransfer.engine.ports.Transport
import com.lantransfer.engine.ports.TrustStore
import com.lantransfer.protocol.Bytes
import com.lantransfer.protocol.DeviceId
import com.lantransfer.protocol.DeviceType
import com.lantransfer.protocol.EphemeralKeySource
import com.lantransfer.protocol.Fingerprint
import com.lantransfer.protocol.Heartbeat
import com.lantransfer.protocol.Intent
import com.lantransfer.protocol.ProtocolConstants
import com.lantransfer.protocol.ProtocolMessage
import com.lantransfer.protocol.ProtocolVersion
import com.lantransfer.protocol.QrPayload
import com.lantransfer.protocol.Role
import com.lantransfer.protocol.SessionClose
import com.lantransfer.protocol.SessionCloseReason
import com.lantransfer.protocol.SessionResult
import com.lantransfer.protocol.SessionResultCode
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Deferred
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.channels.ReceiveChannel
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.MutableSharedFlow
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.SharedFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.flow.receiveAsFlow
import kotlinx.coroutines.launch

/** 已注册的 Session：与一个对端设备之间唯一的已认证连接（C1.11）。 */
class Session internal constructor(
    val peer: PeerIdentity,
    /** 发起方设备 ID（同时互连去重用）。 */
    val initiator: DeviceId,
    internal val connection: Connection,
    /** 连接所在的本地接口；找不到时为 null。 */
    val via: LocalInterface?,
    val initiatedLocally: Boolean,
) {
    val info: SessionInfo get() = SessionInfo(peer, connection.remote, initiatedLocally, connection.version)

    /** 应用消息（单一消费者，通常是 EngineHost 的分发器）；Session 关闭后通道关闭。 */
    val incoming: ReceiveChannel<ProtocolMessage> get() = connection.incoming

    val closed: Deferred<CloseReason> get() = connection.closed

    val isOpen: Boolean get() = connection.state.value !is ConnState.Closed

    /** 关闭后已从 SessionManager 注销（或被取代后不再登记）。 */
    internal val unregistered = CompletableDeferred<Unit>()

    val version: ProtocolVersion get() = connection.version

    fun send(msg: ProtocolMessage, priority: Priority = Priority.CONTROL): Boolean = connection.enqueue(msg, priority)

    fun attachChunkSource(src: ChunkSource): ChunkSourceHandle = connection.attachChunkSource(src)

    override fun toString(): String = "Session(${peer.deviceId}, initiator=$initiator)"
}

/** 握手完成、intent 为 PAIR / QR_PAIR 的连接（Pending），由 PairingService 驱动。 */
class PendingConnection internal constructor(
    val peer: PeerIdentity,
    val intent: Intent,
    val role: Role,
    internal val connection: Connection,
    val via: LocalInterface?,
    private val manager: SessionManager,
) {
    /** 收到的配对消息（只有一个消费者）。 */
    val incoming: ReceiveChannel<ProtocolMessage> get() = connection.incoming

    val closed: Deferred<CloseReason> get() = connection.closed

    val remote: SocketAddr get() = connection.remote

    fun send(msg: ProtocolMessage): Boolean = connection.enqueue(msg, Priority.CONTROL)

    /** 写出 [last]（可为 null）后关闭。 */
    fun close(last: ProtocolMessage? = null) = connection.sendAndClose(last, CloseReason.Local(SessionCloseReason.NORMAL))

    /** 配对状态机开始等待对方的 PAIR_COMPLETE（接收方 / 显示方，D3）；在此之前收到的 PAIR_COMPLETE 按协议错误关闭连接。 */
    internal fun expectComplete() = connection.expectPairComplete()

    /** 配对完成（对方此时已是 Trusted_Device）：转为 Session 并注册；连接已关闭时返回 null。 */
    fun promote(): Session? = manager.promote(this)
}

/**
 * 会话管理（设计 C4.1、C1.11）：监听与入站握手、出站 open（Device / Address / Qr 目标、10 s 共用预算、扫码每地址 5 s）、
 * 同一对端的 open 合并、同时互连去重、SESSION_RESULT 处理，以及接口消失检测。
 *
 * 同时互连的判定（C1.11 的具体化，两端一致）：
 * - 对端 P 发来 intent = SESSION 的入站连接 N，本机已注册与 P 的 Session S：S 由 P 发起，或 P 的设备 ID 小于本机 → P 已丢失 S，
 *   关闭 S（Superseded）并接受 N；否则回复 DUPLICATE（并在 S 上发 1 次 HEARTBEAT 探测）。
 * - 未注册 S，但本机有到 P 的出站尝试 O 且 O 已读完 msg2：P 的设备 ID 小于本机 → 接受 N 并放弃 O（O 的调用方得到 N 的 Session）；
 *   否则回复 DUPLICATE。O 尚未读完 msg2 时直接接受 N 并放弃 O。
 * - 发起方收到 DUPLICATE 时不算失败：在剩余预算内等待保留下来的那条连接注册完成。
 */
class SessionManager(
    private val transport: Transport,
    private val network: NetworkMonitor,
    private val identity: DeviceIdentity,
    private val deviceType: DeviceType,
    private val trust: TrustStore,
    private val clock: Clock,
    private val scope: CoroutineScope,
    private val keys: EphemeralKeySource = EphemeralKeySource.secure(),
    private val displayName: () -> String = { identity.displayName },
    /** 设备列表中的地址（DiscoveryService 提供）；不在列表中时取 TrustStore 记录的最近成功地址。 */
    private val addressBook: (DeviceId) -> SocketAddr? = { null },
    private val version: ProtocolVersion = ProtocolVersion.CURRENT,
    private val timings: SessionTimings = SessionTimings(),
) {
    private val guard = LocalNetworkGuard(transport, network)
    private val lock = Any()
    private val registered = HashMap<DeviceId, Session>()
    private val outgoing = HashMap<DeviceId, Attempt>()
    private val live = LinkedHashSet<Live>()

    /**
     * 网络已停止（AU-D16）：[shutdown] 之后、下一次 [startListening] 之前为 true，期间不再建立连接、不再注册 Session。
     * 以前正在进行的握手在停止后照常完成，并注册新的 Session。只在 [lock] 内读写。
     */
    private var stopped = false

    /** 正在握手的套接字（尚未成为 Connection）；[shutdown] 时一并关闭，让握手立即失败（AU-D16）。只在 [lock] 内访问。 */
    private val handshaking = HashSet<TcpConn>()
    private val sessionsFlow = MutableStateFlow<Map<DeviceId, SessionInfo>>(emptyMap())
    private val eventsFlow = MutableSharedFlow<SessionEvent>(extraBufferCapacity = 256)
    private val failuresFlow = MutableSharedFlow<InboundFailure>(extraBufferCapacity = 64)
    private val pending = Channel<PendingConnection>(Channel.UNLIMITED)
    private var listener: TcpListener? = null

    // R1：尚未成为 Session 的入站连接（握手中与 Pending）占用的名额，总数与按来源 IP 计；只在 [lock] 内访问
    private var preTrustTotal = 0
    private val preTrustByIp = HashMap<Ipv4, Int>()

    /** 已建立 Connection、仍占用名额的入站连接及其来源 IP；注册为 Session 或关闭时归还。 */
    private val preTrustConns = HashMap<Connection, Ipv4>()

    /**
     * R2：每次 [close]（按对端关闭，解除配对走这里）加 1，只在 [lock] 内修改。注册前在锁外读信任，
     * 读之前记下它；进入注册临界区时若已变化，说明读信任期间可能发生了解除配对，改为在锁内重读（见 [TrustRead]）。
     */
    @Volatile
    private var closeEpoch = 0L

    /** 一次出站尝试（同一对端的并发 open 共用）。 */
    private class Attempt {
        val result = CompletableDeferred<OpenResult>()

        @Volatile
        var authenticated = false

        @Volatile
        var aborted = false

        @Volatile
        var sock: TcpConn? = null

        @Volatile
        var connection: Connection? = null
    }

    /** 一条存活的连接及其本地地址（接口消失检测用）。 */
    private class Live(val connection: Connection, val localIp: Ipv4)

    init {
        scope.launch {
            network.interfaces.collect { ifaces ->
                val addresses = ifaces.mapTo(HashSet()) { it.address }
                val lost = synchronized(lock) { live.filter { it.localIp !in addresses } }
                lost.forEach { it.connection.close(CloseReason.LocalNetworkLost) }
            }
        }
    }

    val sessions: StateFlow<Map<DeviceId, SessionInfo>> get() = sessionsFlow

    val events: SharedFlow<SessionEvent> get() = eventsFlow

    val inboundFailures: SharedFlow<InboundFailure> get() = failuresFlow

    /** 入站的配对连接（intent = PAIR / QR_PAIR），交给 PairingService。 */
    val pendingInbound: Flow<PendingConnection> get() = pending.receiveAsFlow()

    fun session(peer: DeviceId): Session? = synchronized(lock) { registered[peer] }

    /**
     * 在 [lock] 内调用。已登记且连接未关闭的 Session：连接关闭后要等关闭回调运行才注销，这段时间里旧 Session 仍在表中，
     * 不能再当作可用的 Session 返回给调用方或用来判定重复连接。
     */
    private fun liveLocked(peer: DeviceId): Session? = registered[peer]?.takeIf { it.isOpen }

    private val localIdentity: LocalIdentity get() = LocalIdentity(identity.deviceId, identity.keyPair, displayName(), deviceType)

    private val selfId: DeviceId get() = identity.deviceId

    // ---- 监听 ----

    /** 依次尝试 42580、42590–42599，最后由系统分配（5.7、5.9）。 */
    fun startListening(): ListenResult {
        synchronized(lock) { stopped = false }
        val l = transport.listen(LISTEN_PORTS) ?: return ListenResult.Failed
        listener = l
        scope.launch {
            while (true) {
                val c = l.accept() ?: break
                scope.launch {
                    try {
                        handleInbound(c)
                    } catch (e: CancellationException) {
                        c.close()
                        throw e
                    } catch (_: Exception) {
                        // 入站处理中的任何异常只关闭这条连接，不能逃逸到外层作用域。名额照常归还一次：
                        // 尚未移交给 Connection 时由 handleInbound 的 finally 归还，已移交的随连接关闭归还
                        c.close()
                    }
                }
            }
        }
        return ListenResult.Ok(l.port)
    }

    /** 停止监听并主动关闭全部 Session 与 Pending 连接（21.4、21.9）。 */
    suspend fun shutdown(reason: SessionCloseReason) {
        listener?.close()
        listener = null
        // 置位之后新建的连接一律被拒绝（newConnection），所以这里取到的就是全部连接
        val (all, raw) = synchronized(lock) {
            stopped = true
            live.map { it.connection } to handshaking.toList()
        }
        raw.forEach { it.close() }
        all.forEach { it.sendAndClose(SessionClose(reason), CloseReason.Local(reason)) }
        all.forEach { it.closed.await() }
    }

    /** 主动关闭与 [peer] 的 Session（先发 SESSION_CLOSE）。 */
    suspend fun close(peer: DeviceId, reason: SessionCloseReason) {
        val s = synchronized(lock) {
            closeEpoch++
            registered[peer]
        }
        s?.connection?.closeGracefully(reason)
    }

    /**
     * 锁外读到的信任记录（R2）。解除配对先删除信任、再调用 [close]：
     * - 删除在读之前完成：读到 null，拒绝；
     * - 删除与读重叠、[close] 在注册临界区之前：epoch 已变，[current] 在锁内重读，读到 null，拒绝；
     * - [close] 在注册临界区之后：它在表中找到刚注册的 Session 并关闭。
     * 因此不必在锁内读信任库（Windows 的 SQLite 读写共用一把锁，长写事务期间会让锁内等待）；只有 epoch 变化时才在锁内重读。
     */
    private inner class TrustRead(private val peer: DeviceId) {
        private val epoch = closeEpoch
        private val value = trust.get(peer)

        /** 在 [lock] 内调用。 */
        fun current(): TrustedDevice? = if (closeEpoch == epoch) value else trust.get(peer)
    }

    private suspend fun handleInbound(conn: TcpConn) {
        val route = guard.acceptInbound(conn)
        if (route == null) {
            conn.close() // 来源不在本地子网内：静默关闭（2.9）
            return
        }
        val from = conn.remote.ip
        if (!reserveInbound(from)) {
            conn.close() // R1：未建立信任的入站连接总数或该来源 IP 的数量已满：不做握手，直接关闭
            return
        }
        var handedOver = false
        try {
            val deadline = clock.monotonicMs() + timings.inboundHandshakeMs
            if (!beginHandshake(conn)) {
                conn.close() // 网络已停止（AU-D16）
                return
            }
            val h = try {
                Handshake.respond(conn, localIdentity, keys, clock, deadline, version)
            } finally {
                endHandshake(conn)
            }
            val done = when (h) {
                is HandshakeOutcome.Done -> h
                is HandshakeOutcome.Failed -> {
                    conn.close()
                    if (h.failure is OpenFailure.VersionIncompatible || h.failure == OpenFailure.HandshakeAuthFailed) {
                        failuresFlow.tryEmit(InboundFailure(conn.remote, null, h.failure))
                    }
                    return
                }
                is HandshakeOutcome.Merged -> {
                    conn.close()
                    return
                }
            }
            val peer = done.peer
            if (peer.deviceId == selfId) {
                conn.close()
                return
            }
            // 名额随连接移交：注册为 Session 或连接关闭时归还
            val c = newConnection(conn, done, Role.RESPONDER, inboundFrom = from)
            if (c == null) {
                conn.close() // 网络已停止（AU-D16）
                return
            }
            handedOver = true
            when (done.intent) {
                Intent.PAIR, Intent.QR_PAIR -> {
                    // AU-L16：设备 ID 已在信任列表中、公钥却不同：不进入配对，按公钥不一致关闭并显示安全警告。
                    // 否则用户接受后旧公钥会被替换；发起方遇到同样情况时也是停止并警告
                    val trusted = trust.get(peer.deviceId)
                    if (trusted != null && trusted.publicKey != peer.publicKey) {
                        c.close(CloseReason.Local(SessionCloseReason.NORMAL))
                        failuresFlow.tryEmit(InboundFailure(conn.remote, peer.deviceId, OpenFailure.KeyMismatch(trusted.displayName)))
                    } else {
                        pending.trySend(PendingConnection(peer, done.intent, Role.RESPONDER, c, route.via, this))
                    }
                }
                Intent.SESSION -> acceptSession(c, peer, route.via)
            }
        } finally {
            if (!handedOver) synchronized(lock) { releaseInbound(from) }
        }
    }

    /** 占用 1 个入站名额（R1）；总数或 [ip] 的数量已到上限时返回 false。 */
    private fun reserveInbound(ip: Ipv4): Boolean = synchronized(lock) {
        val n = preTrustByIp[ip] ?: 0
        if (preTrustTotal >= MAX_PRETRUST_INBOUND || n >= MAX_PRETRUST_INBOUND_PER_IP) return false
        preTrustTotal++
        preTrustByIp[ip] = n + 1
        true
    }

    /** 在 [lock] 内调用：归还 [ip] 的 1 个名额。 */
    private fun releaseInbound(ip: Ipv4) {
        preTrustTotal--
        val n = (preTrustByIp[ip] ?: 1) - 1
        if (n <= 0) preTrustByIp.remove(ip) else preTrustByIp[ip] = n
    }

    /** 在 [lock] 内调用：[c] 注册为 Session 或已关闭时归还它占用的名额；每条连接只归还一次。 */
    private fun releaseInbound(c: Connection) {
        preTrustConns.remove(c)?.let { releaseInbound(it) }
    }

    /** 当前占用的入站名额数（测试用）。 */
    internal val preTrustCount: Int get() = synchronized(lock) { preTrustTotal }

    /** 接收方处理 intent = SESSION（C1.11）。 */
    private fun acceptSession(c: Connection, peer: PeerIdentity, via: LocalInterface?) {
        var refused: SessionResultCode? = null
        var mismatchName: String? = null
        var superseded: Session? = null
        var abandoned: Attempt? = null
        var duplicateOf: Session? = null
        var accepted: Session? = null
        var shuttingDown = false
        val read = TrustRead(peer.deviceId)
        synchronized(lock) {
            if (stopped) {
                shuttingDown = true // AU-D16：网络已停止，不再注册
                return@synchronized
            }
            val p = peer.deviceId
            // R2：信任在锁外读取，这里核对读取期间没有并发的解除配对（见 TrustRead）
            val trusted = read.current()
            if (trusted == null || trusted.publicKey != peer.publicKey) {
                refused = if (trusted == null) SessionResultCode.NOT_TRUSTED else SessionResultCode.KEY_MISMATCH
                mismatchName = trusted?.displayName
                return@synchronized
            }
            val peerSmaller = p.value.compareUnsigned(selfId.value) < 0
            val s = liveLocked(p)
            val o = outgoing[p]
            val accept = when {
                s != null -> s.initiator == p || peerSmaller
                o != null && o.authenticated -> peerSmaller
                else -> true
            }
            if (!accept) {
                duplicateOf = s
            } else {
                registered.remove(p)?.let { superseded = it }
                if (o != null) {
                    o.aborted = true
                    outgoing.remove(p)
                    abandoned = o
                }
                // 先转为 Active 再回复 ACCEPTED（AU-D1）：写循环可能立刻发出 ACCEPTED，对方随即发来应用消息，
                // 此时连接若仍是 Pending，读循环会把它当作违规而拒绝这个合法的 Session
                c.activate()
                c.enqueue(SessionResult(SessionResultCode.ACCEPTED), Priority.CONTROL)
                accepted = register(c, peer, initiator = p, via = via)
            }
        }
        if (shuttingDown) {
            c.close(CloseReason.Local(SessionCloseReason.NORMAL))
            return
        }
        refused?.let { code ->
            c.sendAndClose(SessionResult(code), CloseReason.Local(SessionCloseReason.NORMAL))
            mismatchName?.let { failuresFlow.tryEmit(InboundFailure(c.remote, peer.deviceId, OpenFailure.KeyMismatch(it))) }
            return
        }
        val session = accepted
        if (session == null) {
            c.sendAndClose(SessionResult(SessionResultCode.DUPLICATE), CloseReason.Local(SessionCloseReason.DUPLICATE))
            duplicateOf?.send(Heartbeat)
            return
        }
        superseded?.connection?.close(CloseReason.Superseded)
        abandoned?.let { a ->
            a.result.complete(OpenResult.Ok(session))
            abandon(a)
        }
        afterRegister(session)
    }

    /** 放弃一次出站尝试：已完成握手的发 SESSION_CLOSE(DUPLICATE)，否则直接关闭套接字。 */
    private fun abandon(a: Attempt) {
        val c = a.connection
        if (c != null) {
            c.sendAndClose(SessionClose(SessionCloseReason.DUPLICATE), CloseReason.Local(SessionCloseReason.DUPLICATE))
        } else {
            a.sock?.close()
        }
    }

    /** 在 [lock] 内调用。 */
    private fun register(c: Connection, peer: PeerIdentity, initiator: DeviceId, via: LocalInterface?): Session {
        val s = Session(peer, initiator, c, via, initiatedLocally = initiator == selfId)
        releaseInbound(c)
        registered[peer.deviceId] = s
        sessionsFlow.value = registered.mapValues { it.value.info }
        return s
    }

    /** 注册之后：发出事件、更新可信设备名称（9.6）与最近成功地址（C4.1）、存在 Session 时加快接口轮询（18.8）、关闭时注销。 */
    private fun afterRegister(s: Session) {
        eventsFlow.tryEmit(SessionEvent.Opened(s))
        trust.get(s.peer.deviceId)?.let { t ->
            if (t.displayName != s.peer.displayName) trust.updateName(s.peer.deviceId, s.peer.displayName)
        }
        if (s.initiatedLocally) trust.recordAddress(s.peer.deviceId, s.connection.remote.ip, s.connection.remote.port)
        network.setFastPolling(true)
        scope.launch {
            try {
                val reason = s.closed.await()
                val anyLeft = synchronized(lock) {
                    if (registered[s.peer.deviceId] === s) {
                        registered.remove(s.peer.deviceId)
                        sessionsFlow.value = registered.mapValues { it.value.info }
                    }
                    registered.isNotEmpty()
                }
                if (!anyLeft) network.setFastPolling(false)
                eventsFlow.tryEmit(SessionEvent.Closed(s, reason))
            } finally {
                s.unregistered.complete(Unit)
            }
        }
    }

    internal fun promote(p: PendingConnection): Session? {
        var old: Session? = null
        val s = synchronized(lock) {
            if (p.connection.state.value is ConnState.Closed) return null
            if (stopped) {
                // 网络已停止（AU-D16）：不注册，关闭连接（锁外关闭）
                null
            } else {
                old = registered.remove(p.peer.deviceId)
                p.connection.activate()
                register(p.connection, p.peer, initiator = if (p.role == Role.INITIATOR) selfId else p.peer.deviceId, via = p.via)
            }
        }
        if (s == null) {
            p.connection.close(CloseReason.Local(SessionCloseReason.NORMAL))
            return null
        }
        old?.connection?.close(CloseReason.Superseded)
        afterRegister(s)
        return s
    }

    /** 登记正在握手的套接字（AU-D16）；网络已停止时返回 false，调用方关闭套接字。 */
    private fun beginHandshake(conn: TcpConn): Boolean = synchronized(lock) {
        if (stopped) false else handshaking.add(conn).let { true }
    }

    private fun endHandshake(conn: TcpConn) {
        synchronized(lock) { handshaking.remove(conn) }
    }

    /**
     * [inboundFrom] 非 null 时，这条入站连接接过 handleInbound 占用的名额（R1）。
     * 网络已停止时返回 null（AU-D16），调用方关闭套接字：[shutdown] 置位之后不再有新的连接进入 [live]。
     */
    private fun newConnection(conn: TcpConn, done: HandshakeOutcome.Done, role: Role, inboundFrom: Ipv4? = null): Connection? {
        val c = Connection(conn, done.reader, role, done.version, done.send, done.receive, clock, scope, timings, done.intent)
        val entry = Live(c, conn.local.ip)
        synchronized(lock) {
            if (stopped) return null
            live += entry
            if (inboundFrom != null) preTrustConns[c] = inboundFrom
        }
        scope.launch {
            c.closed.await()
            synchronized(lock) {
                live -= entry
                releaseInbound(c)
            }
        }
        c.start()
        return c
    }

    // ---- 出站 ----

    /**
     * 建立连接。[intent] 为 null 时收到 msg2 后按信任关系选择 SESSION 或 PAIR；PAIR / QR_PAIR 由 PairingService 显式传入
     * （传入 SESSION 等同于 null）。Qr 目标总是 QR_PAIR。
     */
    suspend fun open(target: Target, intent: Intent? = null): OpenResult {
        val pairIntent = intent?.takeIf { it != Intent.SESSION }
        return when (target) {
            is Target.Device -> openDevice(target.id, pairIntent)
            is Target.Address -> connectTo(target.ip, target.port, expected = null, pairIntent, qr = null, deadline = clock.monotonicMs() + timings.openMs, preset = null)
            is Target.Qr -> openQr(target.payload)
        }
    }

    private suspend fun openDevice(id: DeviceId, pairIntent: Intent?): OpenResult {
        val deadline = clock.monotonicMs() + timings.openMs
        val announced = addressBook(id)
        val remembered = trust.get(id)?.let { t -> t.lastAddress?.let { ip -> t.lastPort?.let { SocketAddr(ip, it) } } }
        val address = announced ?: remembered
        if (pairIntent != null) {
            address ?: return OpenResult.Failed(OpenFailure.Unreachable)
            return connectTo(address.ip, address.port, id, pairIntent, qr = null, deadline = deadline, preset = null)
        }
        var fresh = false
        val attempt = synchronized(lock) {
            liveLocked(id)?.let { return OpenResult.Ok(it) }
            outgoing[id] ?: Attempt().also {
                outgoing[id] = it
                fresh = true
            }
        }
        if (fresh) {
            scope.launch {
                var r: OpenResult = OpenResult.Failed(OpenFailure.Timeout)
                try {
                    // AU-L17：先用最近一次成功连接（已认证）的地址，连接层失败时再用发现公告中的地址
                    r = connectCandidates(listOfNotNull(remembered, announced).distinct(), id, deadline, attempt)
                } catch (e: CancellationException) {
                    throw e
                } catch (_: Exception) {
                    r = OpenResult.Failed(OpenFailure.Unreachable) // 兜底：未预期的异常不让等待者无限等待
                } finally {
                    attempt.result.complete(r)
                    synchronized(lock) { if (outgoing[id] === attempt) outgoing.remove(id) }
                }
            }
            return attempt.result.await()
        }
        // 加入同一对端进行中的尝试：在本次预算（另加关闭宽限）内等待，发起者异常结束时也不会无限等待（S4）
        return when (val r = withDeadline(clock, deadline + timings.closeGraceMs) { attempt.result.await() }) {
            Timed.Expired -> OpenResult.Failed(OpenFailure.Timeout)
            is Timed.Value -> r.value
        }
    }

    /**
     * 按顺序尝试可信设备的候选地址（AU-L17）。以前只用发现公告中的地址：公告未经认证，地址错误或被伪造时连接失败，
     * 也不回退到已知可用的地址。除最后一个外，每个地址最多用剩余预算的一半；只在连接层失败（对方不可达、拒绝、
     * 超时、不是本协议）且尚未认证对方时换下一个地址。公钥不一致等认证结果直接返回，照常提示。
     */
    private suspend fun connectCandidates(candidates: List<SocketAddr>, id: DeviceId, deadline: Long, attempt: Attempt): OpenResult {
        var last: OpenResult = OpenResult.Failed(OpenFailure.Unreachable)
        for ((i, a) in candidates.withIndex()) {
            val now = clock.monotonicMs()
            if (now >= deadline) return OpenResult.Failed(OpenFailure.Timeout)
            val isLast = i == candidates.lastIndex
            val until = if (isLast) deadline else now + (deadline - now) / 2
            // RV-D7：认证对方之后（等 SESSION_RESULT）用总预算，不受本地址的一半预算限制
            last = connectTo(a.ip, a.port, id, null, qr = null, deadline = until, preset = attempt, resultDeadline = deadline)
            if (isLast || attempt.aborted || attempt.authenticated || !retriesNextAddress(last)) return last
        }
        return last
    }

    /**
     * 这个地址上没有要找的设备、可以换下一个地址的失败。RV-D6：最近地址可能已分配给本机（SelfConnection），
     * 或上面是另一个服务、另一个版本的程序（ProtocolError、VersionIncompatible），以前这几种直接返回，换了地址的设备一直连不上。
     * 是否已认证对方由调用方另外判断。
     */
    private fun retriesNextAddress(r: OpenResult): Boolean {
        val f = (r as? OpenResult.Failed)?.failure ?: return false
        return f == OpenFailure.Unreachable || f == OpenFailure.Refused || f == OpenFailure.Timeout ||
            f == OpenFailure.NoVersionResponse || f == OpenFailure.NotLocal || f == OpenFailure.SelfConnection ||
            f == OpenFailure.ProtocolError || f is OpenFailure.VersionIncompatible
    }

    private suspend fun openQr(p: QrPayload): OpenResult {
        val ifaces = network.interfaces.value
        val ips = p.ipv4List.map { Ipv4(it) }
        val candidates = AddressRules.qrCandidates(ips, ifaces)
        if (candidates.isEmpty()) {
            val self = ips.any { AddressRules.classify(it, ifaces) == Route.Self }
            return OpenResult.Failed(if (self) OpenFailure.SelfConnection else OpenFailure.NotLocal)
        }
        var last: OpenFailure = OpenFailure.Unreachable
        for ((ip, _) in candidates) {
            val r = connectTo(ip, p.port, expected = null, Intent.QR_PAIR, qr = p, deadline = clock.monotonicMs() + timings.qrPerAddressMs, preset = null)
            if (r !is OpenResult.Failed) return r
            last = r.failure
            if (stopsQr(r.failure)) break
        }
        return OpenResult.Failed(last)
    }

    /**
     * 一次连接尝试：LocalNetworkGuard → 前导 → NoiseXX（msg2 后做身份检查）→ SESSION_RESULT。
     * [preset] 是 Device 目标预先登记的尝试；Address 目标在 msg2 之后（知道对端设备 ID 时）才登记。
     */
    private suspend fun connectTo(
        ip: Ipv4,
        port: Int,
        expected: DeviceId?,
        pairIntent: Intent?,
        qr: QrPayload?,
        deadline: Long,
        preset: Attempt?,
        resultDeadline: Long = deadline,
    ): OpenResult {
        val sock = when (val g = guard.connect(ip, port, deadline - clock.monotonicMs())) {
            is LocalNetworkGuard.Outcome.Failed -> return OpenResult.Failed(g.failure)
            is LocalNetworkGuard.Outcome.Connected -> g
        }
        val conn = sock.conn
        preset?.sock = conn
        if (preset?.aborted == true) {
            conn.close()
            return preset.result.await()
        }
        val track = Tracked(preset)
        var result: OpenResult? = null
        try {
            val r = handshakeAndResult(sock, expected, pairIntent, qr, deadline, maxOf(deadline, resultDeadline), track)
            result = r
            return r
        } finally {
            // 每条退出路径（含写 msg3 失败、异常与取消）都注销本次登记的出站尝试（S4）；
            // Address 目标的尝试由这里登记，加入它的 openDevice 也在这里得到结果
            val a = track.attempt
            val p = track.registered
            if (a != null && p != null) {
                synchronized(lock) { if (outgoing[p] === a) outgoing.remove(p) }
                if (a !== preset) a.result.complete(result ?: OpenResult.Failed(OpenFailure.Timeout))
            }
        }
    }

    /** [connectTo] 中 msg2 之后由 [decide] 选定（或登记）的尝试。 */
    private class Tracked(var attempt: Attempt?) {
        /** [decide] 以 SESSION 继续、把 [attempt] 登记到 outgoing 时的对端设备 ID。 */
        var registered: DeviceId? = null
    }

    private suspend fun handshakeAndResult(
        sock: LocalNetworkGuard.Outcome.Connected,
        expected: DeviceId?,
        pairIntent: Intent?,
        qr: QrPayload?,
        deadline: Long,
        resultDeadline: Long,
        track: Tracked,
    ): OpenResult {
        val conn = sock.conn
        if (!beginHandshake(conn)) {
            conn.close() // 网络已停止（AU-D16）
            return OpenResult.Failed(OpenFailure.Unreachable)
        }
        val outcome = try {
            Handshake.initiate(conn, localIdentity, keys, clock, deadline, version) { peer ->
                val d = decide(peer, expected, pairIntent, qr, track.attempt)
                track.attempt = d.attempt
                if (d.decision == Msg2Decision.Proceed(Intent.SESSION)) track.registered = peer.deviceId
                d.decision
            }
        } finally {
            endHandshake(conn)
        }
        val done = when (outcome) {
            is HandshakeOutcome.Failed -> {
                conn.close()
                return track.attempt?.takeIf { it.aborted }?.result?.await() ?: OpenResult.Failed(outcome.failure)
            }
            is HandshakeOutcome.Merged -> {
                conn.close()
                return awaitRetained(outcome.peer.deviceId, track.attempt, resultDeadline)
            }
            is HandshakeOutcome.Done -> outcome
        }
        val c = newConnection(conn, done, Role.INITIATOR)
        if (c == null) {
            conn.close() // 网络已停止（AU-D16）
            return OpenResult.Failed(OpenFailure.Unreachable)
        }
        if (done.intent != Intent.SESSION) return OpenResult.Pairing(PendingConnection(done.peer, done.intent, Role.INITIATOR, c, sock.via, this))
        val a = track.attempt!!
        a.connection = c
        if (a.aborted) {
            abandon(a)
            return a.result.await()
        }
        val first = withDeadline(clock, resultDeadline) { c.incoming.receiveCatching().getOrNull() }
        return when {
            first == Timed.Expired -> {
                c.close(CloseReason.Local(SessionCloseReason.NORMAL))
                OpenResult.Failed(OpenFailure.Timeout)
            }
            a.aborted -> {
                abandon(a)
                a.result.await()
            }
            else -> onSessionResult(c, done.peer, (first as Timed.Value).value, a, sock.via, resultDeadline)
        }
    }

    private suspend fun onSessionResult(c: Connection, peer: PeerIdentity, first: ProtocolMessage?, a: Attempt, via: LocalInterface, deadline: Long): OpenResult {
        if (first !is SessionResult) {
            c.close(CloseReason.ProtocolError("expected SESSION_RESULT"))
            return OpenResult.Failed(OpenFailure.ProtocolError)
        }
        return when (first.result) {
            SessionResultCode.ACCEPTED -> {
                var old: Session? = null
                var untrusted = false
                var shuttingDown = false
                val read = TrustRead(peer.deviceId)
                val s = synchronized(lock) {
                    if (a.aborted) {
                        null
                    } else if (stopped) {
                        // 网络已停止（AU-D16）：不注册
                        if (outgoing[peer.deviceId] === a) outgoing.remove(peer.deviceId)
                        shuttingDown = true
                        null
                    } else {
                        if (outgoing[peer.deviceId] === a) outgoing.remove(peer.deviceId)
                        // R2：msg2 之后本机可能已解除配对（删除会话）：注册前再查一次信任（锁外读取、锁内核对，见 TrustRead）
                        val t = read.current()
                        if (t == null || t.publicKey != peer.publicKey) {
                            untrusted = true
                            null
                        } else {
                            old = registered.remove(peer.deviceId)
                            register(c, peer, initiator = selfId, via = via)
                        }
                    }
                }
                old?.connection?.close(CloseReason.Superseded)
                if (shuttingDown) {
                    c.close(CloseReason.Local(SessionCloseReason.NORMAL))
                    return OpenResult.Failed(OpenFailure.Unreachable)
                }
                if (untrusted) {
                    // 本机已不信任对方：不能报 NotTrusted（界面会提示“对方已解除配对”），按无法连接处理
                    c.sendAndClose(SessionClose(SessionCloseReason.UNPAIRED), CloseReason.Local(SessionCloseReason.UNPAIRED))
                    return OpenResult.Failed(OpenFailure.Unreachable)
                }
                if (s == null) {
                    abandon(a)
                    a.result.await()
                } else {
                    afterRegister(s)
                    OpenResult.Ok(s)
                }
            }
            SessionResultCode.NOT_TRUSTED -> {
                c.close(CloseReason.Local(SessionCloseReason.NORMAL))
                OpenResult.Failed(OpenFailure.NotTrusted)
            }
            SessionResultCode.KEY_MISMATCH -> {
                c.close(CloseReason.Local(SessionCloseReason.NORMAL))
                OpenResult.Failed(OpenFailure.PeerKeyMismatch(trust.get(peer.deviceId)?.displayName ?: peer.displayName))
            }
            SessionResultCode.DUPLICATE -> {
                c.close(CloseReason.Local(SessionCloseReason.DUPLICATE))
                synchronized(lock) { if (outgoing[peer.deviceId] === a) outgoing.remove(peer.deviceId) }
                awaitRetained(peer.deviceId, a, deadline)
            }
        }
    }

    /** 等待按 C1.11 保留下来的那条连接注册完成（在剩余预算内）。 */
    private suspend fun awaitRetained(peer: DeviceId, mine: Attempt?, deadline: Long): OpenResult {
        if (mine?.aborted == true) return mine.result.await()
        val other = synchronized(lock) {
            liveLocked(peer)?.let { return OpenResult.Ok(it) }
            outgoing[peer]?.takeIf { it !== mine }
        }
        if (other != null) {
            return when (val r = withDeadline(clock, deadline) { other.result.await() }) {
                Timed.Expired -> OpenResult.Failed(OpenFailure.Timeout)
                is Timed.Value -> r.value
            }
        }
        while (true) {
            if (withDeadline(clock, deadline) { sessionsFlow.first { peer in it } } is Timed.Expired) return OpenResult.Failed(OpenFailure.Timeout)
            var closing: Session? = null
            val live = synchronized(lock) { liveLocked(peer).also { if (it == null) closing = registered[peer] } }
            if (live != null) return OpenResult.Ok(live)
            // 表中还是已关闭、尚未注销的旧 Session：等它注销后再等新的注册
            val stale = closing ?: continue
            if (withDeadline(clock, deadline) { stale.unregistered.await() } is Timed.Expired) return OpenResult.Failed(OpenFailure.Timeout)
        }
    }

    private class Decided(val decision: Msg2Decision, val attempt: Attempt?)

    /** 发起方读完 msg2 后的身份检查（规范第 6 节）与 intent 选择、同一对端合并。 */
    private fun decide(peer: PeerIdentity, expected: DeviceId?, pairIntent: Intent?, qr: QrPayload?, attempt: Attempt?): Decided {
        fun stop(f: OpenFailure?) = Decided(Msg2Decision.Stop(f), attempt)
        if (peer.deviceId == selfId) return stop(OpenFailure.SelfConnection)
        if (qr != null && Bytes.of(Fingerprint.of(peer.publicKey.toByteArray())) != qr.fingerprint) return stop(OpenFailure.FingerprintMismatch)
        if (expected != null && peer.deviceId != expected) return stop(OpenFailure.Unreachable)
        val trusted = trust.get(peer.deviceId)
        if (trusted != null && trusted.publicKey != peer.publicKey) return stop(OpenFailure.KeyMismatch(trusted.displayName))
        val intent = pairIntent ?: if (trusted != null) Intent.SESSION else Intent.PAIR
        if (intent != Intent.SESSION) return Decided(Msg2Decision.Proceed(intent), attempt)
        synchronized(lock) {
            if (attempt?.aborted == true) return stop(null)
            if (liveLocked(peer.deviceId) != null) return stop(null)
            val other = outgoing[peer.deviceId]
            if (other != null && other !== attempt) return stop(null)
            val a = attempt ?: Attempt()
            outgoing[peer.deviceId] = a
            a.authenticated = true
            return Decided(Msg2Decision.Proceed(Intent.SESSION), a)
        }
    }

    companion object {
        /** 尚未成为 Session 的入站连接（握手中与 Pending）的总数上限（R1）。 */
        const val MAX_PRETRUST_INBOUND = 16

        /** 同一来源 IP 尚未成为 Session 的入站连接数上限（R1）。 */
        const val MAX_PRETRUST_INBOUND_PER_IP = 4

        /** 监听端口：42580 → 42590–42599 → 系统分配（5.7、5.9）。 */
        val LISTEN_PORTS: List<Int> = listOf(ProtocolConstants.DEFAULT_PORT) + (42590..42599) + 0

        /** 扫码时遇到这些失败不再尝试后面的候选地址：安全类失败、版本不兼容与自连接；网络类失败继续尝试下一个。 */
        private fun stopsQr(f: OpenFailure): Boolean = f is OpenFailure.FingerprintMismatch || f is OpenFailure.HandshakeAuthFailed ||
            f is OpenFailure.KeyMismatch || f is OpenFailure.VersionIncompatible || f is OpenFailure.SelfConnection
    }
}
