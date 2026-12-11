import Foundation
import LanTransferDomain
import LanTransferProtocol

/// 握手完成、等待配对升级的挂起连接。
public struct PendingConnection: Sendable {
    public let connId: ConnId
    public let connection: Connection
    public let peer: PeerIdentity
    public let intent: Intent
    public let role: HandshakeRole
}

/// 已建立并认证的加密会话句柄。
public struct ActiveSession: Sendable {
    public let peer: PeerIdentity
    public let connection: Connection
    public let role: HandshakeRole

    public var isOpen: Bool { !connection.isClosed }
}

public enum OpenResult: Sendable {
    case ok(ActiveSession)
    case pairing(PendingConnection)
    case failed(OpenFailure)
}

/// 会话与监听管理器（actor）：管理 TCP 监听（42580 -> 42590..42599 -> 0）、双向并发建连消重与信任校验。
///
/// 同时互连的判定（C1.11，与 Android/Windows 一致）：
/// - 对端 P 发来 intent = SESSION 的入站连接 N，本机已注册与 P 的 Session S：S 由 P 发起，或 P 的设备 ID 小于本机 → 关闭 S 并接受 N；
///   否则回复 DUPLICATE（并在 S 上发 1 次 HEARTBEAT 探测）。
/// - 未注册 S，但本机有到 P 的出站尝试 O 且 O 已读完 msg2：P 的设备 ID 小于本机 → 接受 N 并放弃 O（O 的调用方得到 N 的 Session）；
///   否则回复 DUPLICATE。O 尚未读完 msg2 时直接接受 N 并放弃 O。
/// - 发起方收到 DUPLICATE 时不算失败：在剩余预算内等待保留下来的那条连接注册完成。
public actor SessionManager {
    public static let candidatePorts: [Int] = [ProtocolConstants.defaultPort] + Array(ProtocolConstants.fallbackPortRange) + [0]

    /// 尚未成为 Session 的入站连接（握手中与 Pending）的总数上限（R1）。
    internal static let maxPreTrustInbound = 16
    /// 同一来源 IP 尚未成为 Session 的入站连接数上限（R1）。
    internal static let maxPreTrustInboundPerIp = 4

    /// 一次出站会话尝试（同一对端的并发 open 共用一次尝试）。
    private struct OutgoingAttempt {
        /// 对端设备 ID；Address 目标在读完 msg2 之后才知道。
        var peer: DeviceId? = nil
        /// 已读完 msg2 并选择了 intent = SESSION。
        var authenticated: Bool = false
        var sock: (any TcpConn)? = nil
        var connection: Connection? = nil
        /// 被入站连接取代时的结果（入站 Session）；非 nil 表示本次尝试已放弃。
        var abortedResult: OpenResult? = nil
        var waiters: [CheckedContinuation<OpenResult, Never>] = []
    }

    private let transport: any Transport
    private let networkGuard: LocalNetworkGuard
    private let networkMonitor: any NetworkMonitor
    private let trustStore: any TrustStore
    private let clock: any ClockPort
    private let ephemeral: any EphemeralKeySource
    private let timings: SessionTimings
    private let deviceType: DeviceType

    private var localIdentity: DeviceIdentity?
    private var listener: (any TcpListener)?
    private var acceptTask: Task<Void, Never>?
    /// 每次开始或停止监听加 1；用于区分 accept 结束是主动停止还是监听意外失效。
    private var listenGeneration: Int64 = 0
    private var sessions: [DeviceId: ActiveSession] = [:]
    private var nextConnId: Int64 = 1
    private var attempts: [Int64: OutgoingAttempt] = [:]
    private var outgoingByPeer: [DeviceId: Int64] = [:]
    private var nextAttemptId: Int64 = 1
    private var addressLookup: (@Sendable (DeviceId) async -> (Ipv4, Int)?)?

    // R1：尚未成为 Session 的入站连接占用的名额，总数与按来源 IP 计
    private var preTrustTotal = 0
    private var preTrustByIp: [Ipv4: Int] = [:]
    /// 已建立 Connection、仍占用名额的入站连接及其来源 IP；登记为 Session 或关闭时归还。
    private var preTrustConns: [ObjectIdentifier: Ipv4] = [:]

    /// 已解除配对（删除会话）的对端（R2）：重新配对成功之前拒绝登记 intent = SESSION 的 Session。
    /// 解除配对先在本 actor 内登记、再删除信任，所以与读取信任的先后无关；检查与登记之间没有挂起点。
    private var revokedPeers: Set<DeviceId> = []

    /// SC2：连接已关闭、关闭尚未交给引擎的 Session（等它的消息全部分发完）。
    private var closedUndrained: [ObjectIdentifier: (peer: DeviceId, reason: CloseReason)] = [:]
    /// SC2：消息已全部分发、关闭回调尚未处理的 Session。
    private var drainedUnclosed: Set<ObjectIdentifier> = []

    private var onSessionOpened: (@Sendable (ActiveSession) async -> Void)?
    private var onSessionClosed: (@Sendable (DeviceId, CloseReason) async -> Void)?
    private var onInboundMessage: (@Sendable (DeviceId, ProtocolMessage) async -> Void)?
    private var onInboundPairing: (@Sendable (PendingConnection) async -> Void)?
    private var onInboundFailure: (@Sendable (InboundFailure) async -> Void)?
    private var onListenerEnded: (@Sendable () async -> Void)?

    public init(
        transport: any Transport,
        networkGuard: LocalNetworkGuard,
        networkMonitor: any NetworkMonitor,
        trustStore: any TrustStore,
        clock: any ClockPort,
        ephemeral: any EphemeralKeySource = EphemeralKeySources.secure,
        timings: SessionTimings = .default,
        deviceType: DeviceType = .ios
    ) {
        self.transport = transport
        self.networkGuard = networkGuard
        self.networkMonitor = networkMonitor
        self.trustStore = trustStore
        self.clock = clock
        self.ephemeral = ephemeral
        self.timings = timings
        self.deviceType = deviceType
    }

    /// onListenerEnded：监听在未调用 stopAll 的情况下结束（accept 返回 nil）时调用，此时已标记为未监听。
    public func configure(
        identity: DeviceIdentity,
        addressLookup: @escaping @Sendable (DeviceId) async -> (Ipv4, Int)?,
        onSessionOpened: @escaping @Sendable (ActiveSession) async -> Void,
        onSessionClosed: @escaping @Sendable (DeviceId, CloseReason) async -> Void,
        onInboundMessage: @escaping @Sendable (DeviceId, ProtocolMessage) async -> Void,
        onInboundPairing: @escaping @Sendable (PendingConnection) async -> Void,
        onInboundFailure: @escaping @Sendable (InboundFailure) async -> Void,
        onListenerEnded: (@Sendable () async -> Void)? = nil
    ) {
        self.localIdentity = identity
        self.addressLookup = addressLookup
        self.onSessionOpened = onSessionOpened
        self.onSessionClosed = onSessionClosed
        self.onInboundMessage = onInboundMessage
        self.onInboundPairing = onInboundPairing
        self.onInboundFailure = onInboundFailure
        self.onListenerEnded = onListenerEnded
    }

    public func updateLocalDisplayName(_ name: String) {
        localIdentity?.displayName = name
    }

    public var listeningPort: Int? {
        listener?.port
    }

    public func startListening() async -> Int? {
        if let existing = listener {
            return existing.port
        }
        guard let tcpListener = await transport.listen(candidatePorts: Self.candidatePorts) else {
            return nil
        }
        if let existing = listener {
            // 等待期间已有另一次调用开始监听
            await tcpListener.close()
            return existing.port
        }
        listenGeneration += 1
        let generation = listenGeneration
        listener = tcpListener
        acceptTask = Task { [weak self] in
            while !Task.isCancelled {
                guard let conn = await tcpListener.accept() else { break }
                guard let manager = self else {
                    await conn.close()
                    return
                }
                Task { await manager.handleInbound(conn) }
            }
            await self?.listenerEnded(generation: generation)
        }
        return tcpListener.port
    }

    /// accept 返回 nil 且不是 stopAll 造成的（监听失效）：标记为未监听，并通知 EngineHost 按退避重新启动。
    private func listenerEnded(generation: Int64) async {
        guard generation == listenGeneration, let ended = listener else { return }
        listener = nil
        acceptTask = nil
        await ended.close()
        await onListenerEnded?()
    }

    public func stopAll(reason: SessionCloseReason) async {
        listenGeneration += 1
        acceptTask?.cancel()
        acceptTask = nil
        let closing = listener
        listener = nil
        await closing?.close()
        let active = Array(sessions.values)
        sessions.removeAll()
        for s in active {
            forgetCloseTracking(s.connection)
            await s.connection.closeGracefully(reason: reason)
            // 已从表中移除，连接的关闭回调不会再报告：这里直接通知（进行中的任务据此转为已中断）
            await onSessionClosed?(s.peer.deviceId, .local(reason))
        }
        await networkMonitor.setFastPolling(false)
    }

    public func session(for peer: DeviceId) -> ActiveSession? {
        sessions[peer]
    }

    /// 已登记且连接未关闭的 Session。连接关闭后，关闭回调要经过一次 actor 切换才把它移出表，这段时间里旧 Session 仍在表中：
    /// 不能再当作可用的 Session 返回给调用方或用来判定重复连接（与 Android / Windows 一致）。没有挂起点。
    private func liveSession(_ peer: DeviceId) -> ActiveSession? {
        guard let s = sessions[peer], s.isOpen else { return nil }
        return s
    }

    public func connectedPeerIds() -> Set<DeviceId> {
        Set(sessions.keys)
    }

    public func closeSession(peer: DeviceId, reason: SessionCloseReason) async {
        guard let s = sessions.removeValue(forKey: peer) else { return }
        forgetCloseTracking(s.connection)
        await s.connection.closeGracefully(reason: reason)
        // 已从表中移除，连接的关闭回调不会再报告：这里直接通知
        await onSessionClosed?(peer, .local(reason))
        if sessions.isEmpty {
            await networkMonitor.setFastPolling(false)
        }
    }

    /// 解除配对之前调用（R2）：重新配对成功（promote）之前拒绝与该对端登记 Session。
    public func revoke(peer: DeviceId) {
        revokedPeers.insert(peer)
    }

    /// 解除配对未能删除信任时调用：信任仍在，不再拒绝登记。
    public func unrevoke(peer: DeviceId) {
        revokedPeers.remove(peer)
    }

    /// 当前占用的入站名额数（测试用）。
    internal func preTrustCount() -> Int {
        preTrustTotal
    }

    /// 供配对完成后将 PendingConnection 升级为正式 ActiveSession。
    public func promote(_ pending: PendingConnection) async -> ActiveSession {
        revokedPeers.remove(pending.peer.deviceId)
        await pending.connection.promoteToActive()
        let session = ActiveSession(peer: pending.peer, connection: pending.connection, role: pending.role)
        await registerSession(session, recordAddress: pending.role == .initiator)
        return session
    }

    /// 打开到指定目标的会话或配对连接。Device / Address 目标从调用起共用 10 s 预算（含 TCP 连接、握手与等待 SESSION_RESULT）。
    public func open(target: ConnectTarget, forcePair: Bool = false) async -> OpenResult {
        guard let local = localIdentity else {
            return .failed(.protocolError)
        }
        let deadline = clock.monotonicMs() + timings.connectBudgetMs

        switch target {
        case .device(let peerId):
            if forcePair {
                guard let addr = await resolveAddress(peerId) else {
                    return .failed(.unreachable)
                }
                return await connectAndOpen(
                    ip: addr.ip,
                    port: addr.port,
                    local: local,
                    expectedPeerId: peerId,
                    expectedFingerprint: nil,
                    explicitIntent: .pair,
                    deadline: deadline,
                    attemptId: nil
                )
            }
            if let existing = liveSession(peerId) {
                return .ok(existing)
            }
            // 同一对端的并发 open 共用一次尝试
            if let running = outgoingByPeer[peerId] {
                return await waitAttempt(running)
            }
            let aid = beginAttempt(peer: peerId)
            let result: OpenResult
            if let addr = await resolveAddress(peerId) {
                result = await connectAndOpen(
                    ip: addr.ip,
                    port: addr.port,
                    local: local,
                    expectedPeerId: peerId,
                    expectedFingerprint: nil,
                    explicitIntent: nil,
                    deadline: deadline,
                    attemptId: aid
                )
            } else {
                result = .failed(.unreachable)
            }
            return finishAttempt(aid, result)

        case .address(let ip, let port):
            if forcePair {
                return await connectAndOpen(
                    ip: ip,
                    port: port,
                    local: local,
                    expectedPeerId: nil,
                    expectedFingerprint: nil,
                    explicitIntent: .pair,
                    deadline: deadline,
                    attemptId: nil
                )
            }
            let aid = beginAttempt(peer: nil)
            let result = await connectAndOpen(
                ip: ip,
                port: port,
                local: local,
                expectedPeerId: nil,
                expectedFingerprint: nil,
                explicitIntent: nil,
                deadline: deadline,
                attemptId: aid
            )
            return finishAttempt(aid, result)

        case .qr(let payload):
            let ips = payload.ipv4List.map { Ipv4(rawValue: $0) }
            let sockResult = await networkGuard.connectQr(ips: ips, port: Int(payload.port), perAddressTimeoutMs: timings.qrPerAddressMs)
            switch sockResult {
            case .failed(let failure):
                return .failed(failure)
            case .ok(let sock):
                return await openOver(
                    sock: sock,
                    local: local,
                    expectedPeerId: payload.deviceId,
                    expectedFingerprint: payload.fingerprint,
                    explicitIntent: .qrPair,
                    deadline: clock.monotonicMs() + timings.qrPerAddressMs,
                    attemptId: nil
                )
            }
        }
    }

    // MARK: - Outbound

    /// 设备列表中的地址；不在列表中时取 TrustStore 记录的最近成功地址。
    private func resolveAddress(_ peerId: DeviceId) async -> (ip: Ipv4, port: Int)? {
        if let discovered = await addressLookup?(peerId) {
            return (ip: discovered.0, port: discovered.1)
        }
        if let trusted = await trustStore.get(peerId), let ip = trusted.lastAddress, let port = trusted.lastPort {
            return (ip: ip, port: port)
        }
        return nil
    }

    private func connectAndOpen(
        ip: Ipv4,
        port: Int,
        local: DeviceIdentity,
        expectedPeerId: DeviceId?,
        expectedFingerprint: Data?,
        explicitIntent: Intent?,
        deadline: Int64,
        attemptId: Int64?
    ) async -> OpenResult {
        let remaining = deadline - clock.monotonicMs()
        guard remaining > 0 else {
            return .failed(.timeout)
        }
        let sockResult = await networkGuard.connect(ip: ip, port: port, timeoutMs: remaining)
        switch sockResult {
        case .failed(let failure):
            if let aborted = abortedResult(attemptId) {
                return aborted
            }
            return .failed(failure)
        case .ok(let sock):
            return await openOver(
                sock: sock,
                local: local,
                expectedPeerId: expectedPeerId,
                expectedFingerprint: expectedFingerprint,
                explicitIntent: explicitIntent,
                deadline: deadline,
                attemptId: attemptId
            )
        }
    }

    /// 一次连接尝试：前导 → NoiseXX（msg2 后做身份检查与同时互连判定）→ SESSION_RESULT。全部步骤在 deadline 之前完成。
    private func openOver(
        sock: any TcpConn,
        local: DeviceIdentity,
        expectedPeerId: DeviceId?,
        expectedFingerprint: Data?,
        explicitIntent: Intent?,
        deadline: Int64,
        attemptId: Int64?
    ) async -> OpenResult {
        if let aid = attemptId {
            attempts[aid]?.sock = sock
            if let aborted = attempts[aid]?.abortedResult {
                await sock.close()
                return aborted
            }
        }

        let localHandshake = LocalHandshakeIdentity(
            deviceId: local.deviceId,
            keyPair: local.keyPair,
            displayName: local.displayName,
            deviceType: deviceType
        )
        let localId = local.deviceId

        let outcome = await Handshake.initiate(
            conn: sock,
            local: localHandshake,
            ephemeral: ephemeral,
            clock: clock,
            deadlineMs: deadline
        ) { peer in
            await self.decideAfterMsg2(
                peer: peer,
                localId: localId,
                expectedPeerId: expectedPeerId,
                expectedFingerprint: expectedFingerprint,
                explicitIntent: explicitIntent,
                attemptId: attemptId
            )
        }

        switch outcome {
        case .failed(let failure):
            await sock.close()
            if let aborted = abortedResult(attemptId) {
                return aborted
            }
            return .failed(failure)
        case .merged(let peer):
            await sock.close()
            return await awaitRetained(peer: peer.deviceId, attemptId: attemptId, deadline: deadline)
        case .done(let peer, let intent, let version, let sendCipher, let recvCipher, let reader):
            let conn = Connection(
                sock: sock,
                reader: reader,
                peer: peer,
                role: .initiator,
                version: version,
                sendCipher: sendCipher,
                receiveCipher: recvCipher,
                clock: clock,
                timings: timings,
                intent: intent
            )
            await conn.start()

            if intent == .pair || intent == .qrPair {
                let cid = allocateConnId()
                return .pairing(PendingConnection(connId: cid, connection: conn, peer: peer, intent: intent, role: .initiator))
            }
            if let aid = attemptId {
                attempts[aid]?.connection = conn
            }
            if let aborted = abortedResult(attemptId) {
                await abandon(conn)
                return aborted
            }
            return await awaitSessionResult(conn: conn, peer: peer, attemptId: attemptId, deadline: deadline)
        }
    }

    /// 发起方读完 msg2 后的身份检查（规范第 6 节）与 intent 选择、同一对端合并。
    private func decideAfterMsg2(
        peer: PeerIdentity,
        localId: DeviceId,
        expectedPeerId: DeviceId?,
        expectedFingerprint: Data?,
        explicitIntent: Intent?,
        attemptId: Int64?
    ) async -> Msg2Decision {
        if peer.deviceId == localId {
            return .stop(.selfConnection)
        }
        if let expectedFp = expectedFingerprint, Fingerprint.of(peer.publicKey) != expectedFp {
            return .stop(.fingerprintMismatch)
        }
        if let expId = expectedPeerId, peer.deviceId != expId {
            return .stop(.unreachable)
        }
        // 对方是可信设备但公钥与保存的不一致：无论是否强制配对都停止（9.4，与 Android/Windows 一致）
        let trusted = await trustStore.get(peer.deviceId)
        if let trusted, trusted.publicKey != peer.publicKey {
            return .stop(.keyMismatch(peerName: trusted.displayName))
        }
        let intent: Intent = explicitIntent ?? (trusted != nil ? .session : .pair)
        guard intent == .session, let aid = attemptId else {
            return .proceed(intent)
        }
        // 以下没有挂起点：同时互连判定与登记在 actor 内原子完成（C1.11）
        if attempts[aid]?.abortedResult != nil {
            return .stop(nil)
        }
        if liveSession(peer.deviceId) != nil {
            return .stop(nil)
        }
        if let other = outgoingByPeer[peer.deviceId], other != aid {
            return .stop(nil)
        }
        outgoingByPeer[peer.deviceId] = aid
        attempts[aid]?.peer = peer.deviceId
        attempts[aid]?.authenticated = true
        return .proceed(.session)
    }

    /// 发起方等待 SESSION_RESULT（在剩余预算内；到期时关闭连接）。
    private func awaitSessionResult(conn: Connection, peer: PeerIdentity, attemptId: Int64?, deadline: Int64) async -> OpenResult {
        let timer = DeadlineTimer(clock: clock, deadlineMs: deadline) {
            await conn.close(reason: .local(.normal))
        }
        let first = await conn.nextMessage()
        let expired = timer.finish()
        if let aborted = abortedResult(attemptId) {
            await abandon(conn)
            return aborted
        }
        guard let first else {
            await conn.close(reason: .peerClosed(nil))
            return .failed(expired ? .timeout : .unreachable)
        }
        guard case .sessionResult(let code) = first else {
            await conn.close(reason: .protocolError)
            return .failed(.protocolError)
        }
        switch code {
        case .accepted:
            // R2：msg2 之后本机可能已解除配对（删除会话）：再查一次信任
            let storedTrust = await trustStore.get(peer.deviceId)
            // 以下到登记之间没有挂起点：放弃判定、信任判定与登记在 actor 内原子完成
            if let aborted = abortedResult(attemptId) {
                await abandon(conn)
                return aborted
            }
            if let aid = attemptId, outgoingByPeer[peer.deviceId] == aid {
                outgoingByPeer.removeValue(forKey: peer.deviceId)
            }
            guard let t = storedTrust, t.publicKey == peer.publicKey, !revokedPeers.contains(peer.deviceId) else {
                // 本机已不信任对方：不能报 notTrusted（界面会提示“对方已解除配对”），按无法连接处理
                await conn.sendAndClose(.sessionClose(reason: .unpaired), reason: .local(.unpaired))
                return .failed(.unreachable)
            }
            let session = ActiveSession(peer: peer, connection: conn, role: .initiator)
            let superseded = sessions.updateValue(session, forKey: peer.deviceId)
            await conn.promoteToActive()
            await finishRegistration(session, superseded: superseded, recordAddress: true)
            return .ok(session)
        case .notTrusted:
            await conn.close(reason: .peerClosed(nil))
            return .failed(.notTrusted(peer: peer.deviceId))
        case .keyMismatch:
            await conn.close(reason: .peerClosed(nil))
            return .failed(.keyMismatch(peerName: peer.displayName))
        case .duplicate:
            await conn.close(reason: .peerClosed(.duplicate))
            if let aid = attemptId, outgoingByPeer[peer.deviceId] == aid {
                outgoingByPeer.removeValue(forKey: peer.deviceId)
            }
            return await awaitRetained(peer: peer.deviceId, attemptId: attemptId, deadline: deadline)
        }
    }

    /// 等待按 C1.11 保留下来的那条连接注册完成（在剩余预算内）。
    private func awaitRetained(peer: DeviceId, attemptId: Int64?, deadline: Int64) async -> OpenResult {
        while true {
            if let aborted = abortedResult(attemptId) {
                return aborted
            }
            // 表中仍是已关闭、尚未移出的旧 Session 时继续等待：它移出后再等新的登记
            if let s = liveSession(peer) {
                return .ok(s)
            }
            if let other = outgoingByPeer[peer], other != attemptId {
                return await waitAttempt(other)
            }
            if clock.monotonicMs() >= deadline {
                return .failed(.timeout)
            }
            do {
                try await clock.sleep(milliseconds: 50)
            } catch {
                return .failed(.timeout)
            }
        }
    }

    private func beginAttempt(peer: DeviceId?) -> Int64 {
        let aid = nextAttemptId
        nextAttemptId += 1
        attempts[aid] = OutgoingAttempt(peer: peer)
        if let peer {
            outgoingByPeer[peer] = aid
        }
        return aid
    }

    /// 结束一次出站尝试：任何结果（含失败）都移除登记并唤醒共用这次尝试的调用方。被放弃的尝试以入站 Session 作为结果。
    private func finishAttempt(_ aid: Int64, _ result: OpenResult) -> OpenResult {
        guard let attempt = attempts.removeValue(forKey: aid) else {
            return result
        }
        let final = attempt.abortedResult ?? result
        if let peer = attempt.peer, outgoingByPeer[peer] == aid {
            outgoingByPeer.removeValue(forKey: peer)
        }
        for waiter in attempt.waiters {
            waiter.resume(returning: final)
        }
        return final
    }

    private func waitAttempt(_ aid: Int64) async -> OpenResult {
        await withCheckedContinuation { (cont: CheckedContinuation<OpenResult, Never>) in
            if attempts[aid] != nil {
                attempts[aid]?.waiters.append(cont)
            } else {
                cont.resume(returning: .failed(.timeout))
            }
        }
    }

    private func abortedResult(_ attemptId: Int64?) -> OpenResult? {
        guard let aid = attemptId else { return nil }
        return attempts[aid]?.abortedResult
    }

    /// 放弃一次出站尝试：已完成握手的发送 SESSION_CLOSE(DUPLICATE) 后关闭，否则直接关闭套接字，使其流程尽快结束。
    private func abandonAttempt(_ aid: Int64) {
        guard let attempt = attempts[aid] else { return }
        if let c = attempt.connection {
            Task { await c.sendAndClose(.sessionClose(reason: .duplicate), reason: .local(.duplicate)) }
        } else if let s = attempt.sock {
            Task { await s.close() }
        }
    }

    private func abandon(_ conn: Connection) async {
        await conn.sendAndClose(.sessionClose(reason: .duplicate), reason: .local(.duplicate))
    }

    // MARK: - Inbound

    private func handleInbound(_ sock: any TcpConn) async {
        guard let local = localIdentity else {
            await sock.close()
            return
        }
        let interfaces = await networkMonitor.currentInterfaces()
        // 按本地地址找到连接所在的接口，只接受该接口子网内的私有地址（2.9）
        let via = interfaces.first(where: { $0.address == sock.local.ip })
        guard AddressRules.acceptsInbound(src: sock.remote.ip, via: via, interfaces: interfaces) else {
            await sock.close()
            return
        }
        let from = sock.remote.ip
        guard reserveInbound(from) else {
            // R1：未建立信任的入站连接总数或该来源 IP 的数量已满：不做握手，直接关闭
            await sock.close()
            return
        }
        // 名额在建立 Connection 时移交给它（登记为 Session 或关闭时归还）；其余退出路径在这里归还
        var handedOver = false
        defer {
            if !handedOver {
                releaseInbound(from)
            }
        }

        let localHandshake = LocalHandshakeIdentity(
            deviceId: local.deviceId,
            keyPair: local.keyPair,
            displayName: local.displayName,
            deviceType: deviceType
        )
        let outcome = await Handshake.respond(
            conn: sock,
            local: localHandshake,
            ephemeral: ephemeral,
            clock: clock,
            deadlineMs: clock.monotonicMs() + timings.inboundHandshakeMs
        )
        switch outcome {
        case .failed(let failure):
            await sock.close()
            switch failure {
            case .versionIncompatible(let loc, let rem):
                await onInboundFailure?(.versionIncompatible(local: loc, remote: rem))
            case .handshakeAuthFailed:
                await onInboundFailure?(.handshakeAuthFailed)
            default:
                break
            }
        case .merged:
            await sock.close()
        case .done(let peer, let intent, let version, let sendCipher, let recvCipher, let reader):
            if peer.deviceId == local.deviceId {
                await sock.close()
                return
            }
            let conn = Connection(
                sock: sock,
                reader: reader,
                peer: peer,
                role: .responder,
                version: version,
                sendCipher: sendCipher,
                receiveCipher: recvCipher,
                clock: clock,
                timings: timings,
                intent: intent
            )
            preTrustConns[ObjectIdentifier(conn)] = from
            handedOver = true
            await conn.onClose { [weak self] _ in
                guard let manager = self else { return }
                Task { await manager.releaseInbound(conn: conn) }
            }
            await conn.start()

            switch intent {
            case .pair, .qrPair:
                let cid = allocateConnId()
                await onInboundPairing?(PendingConnection(connId: cid, connection: conn, peer: peer, intent: intent, role: .responder))

            case .session:
                await acceptSession(conn: conn, peer: peer, localId: local.deviceId)
            }
        }
    }

    /// 占用 1 个入站名额（R1）；总数或该来源 IP 的数量已到上限时返回 false。
    private func reserveInbound(_ ip: Ipv4) -> Bool {
        let n = preTrustByIp[ip] ?? 0
        if preTrustTotal >= Self.maxPreTrustInbound || n >= Self.maxPreTrustInboundPerIp {
            return false
        }
        preTrustTotal += 1
        preTrustByIp[ip] = n + 1
        return true
    }

    private func releaseInbound(_ ip: Ipv4) {
        preTrustTotal -= 1
        let n = (preTrustByIp[ip] ?? 1) - 1
        if n <= 0 {
            preTrustByIp.removeValue(forKey: ip)
        } else {
            preTrustByIp[ip] = n
        }
    }

    /// 连接登记为 Session 或已关闭时归还它占用的名额；每条连接只归还一次。
    private func releaseInbound(conn: Connection) {
        if let ip = preTrustConns.removeValue(forKey: ObjectIdentifier(conn)) {
            releaseInbound(ip)
        }
    }

    /// 接收方处理 intent = SESSION（C1.11）。
    private func acceptSession(conn: Connection, peer: PeerIdentity, localId: DeviceId) async {
        // R2：读取信任之后、登记之前没有挂起点；已解除配对的对端在重新配对之前一律拒绝
        guard let trusted = await trustStore.get(peer.deviceId), !revokedPeers.contains(peer.deviceId) else {
            await conn.sendAndClose(.sessionResult(result: .notTrusted), reason: .local(.normal))
            return
        }
        if trusted.publicKey != peer.publicKey {
            await conn.sendAndClose(.sessionResult(result: .keyMismatch), reason: .local(.normal))
            await onInboundFailure?(.keyMismatch(peerName: trusted.displayName))
            return
        }
        // 同时互连判定：从这里到登记之间没有挂起点，判定、放弃出站尝试与登记在 actor 内原子完成
        let p = peer.deviceId
        let peerSmaller = p.bytes.lexicographicallyPrecedes(localId.bytes)
        let existing = liveSession(p)
        let pendingAttempt = outgoingByPeer[p]
        let accept: Bool
        if let existing {
            accept = existing.role == .responder || peerSmaller
        } else if let aid = pendingAttempt, attempts[aid]?.authenticated == true {
            accept = peerSmaller
        } else {
            accept = true
        }
        guard accept else {
            await conn.sendAndClose(.sessionResult(result: .duplicate), reason: .local(.duplicate))
            if let existing {
                await existing.connection.send(.heartbeat, priority: .control)
            }
            return
        }
        let session = ActiveSession(peer: peer, connection: conn, role: .responder)
        let superseded = sessions.updateValue(session, forKey: p)
        if let aid = pendingAttempt {
            // 放弃本机到同一对端的出站尝试：其调用方得到这条入站 Session
            outgoingByPeer.removeValue(forKey: p)
            attempts[aid]?.abortedResult = .ok(session)
        }
        // 先转为 Active 再回复 ACCEPTED：对方收到后立即发来的应用消息不会被当成 Pending 违规
        await conn.promoteToActive()
        await conn.send(.sessionResult(result: .accepted), priority: .control)
        if let aid = pendingAttempt {
            abandonAttempt(aid)
        }
        await finishRegistration(session, superseded: superseded, recordAddress: false)
    }

    // MARK: - Registration

    private func registerSession(
        _ session: ActiveSession,
        recordAddress: Bool
    ) async {
        let superseded = sessions.updateValue(session, forKey: session.peer.deviceId)
        await finishRegistration(session, superseded: superseded, recordAddress: recordAddress)
    }

    /// 登记之后：关闭被取代的旧 Session、更新可信设备名称与最近成功地址、启动消息分发并通知 Session 建立。
    private func finishRegistration(
        _ session: ActiveSession,
        superseded: ActiveSession?,
        recordAddress: Bool
    ) async {
        let peerId = session.peer.deviceId
        releaseInbound(conn: session.connection)
        // 同一对端的旧 Session 已关闭、但它的消息还没分发完：先把它的关闭交给引擎，再登记新的 Session。
        // 引擎按对端处理关闭（把该对端未结束的任务转为已中断），迟到的关闭不能落在新 Session 上的任务上
        let stale = closedUndrained.filter { $0.value.peer == peerId }
        for (id, entry) in stale {
            closedUndrained.removeValue(forKey: id)
            await onSessionClosed?(peerId, entry.reason)
        }
        if let old = superseded, old.connection !== session.connection {
            forgetCloseTracking(old.connection)
            // 旧连接可能已经自行关闭、只是关闭回调还没把它移出表：按它实际的关闭原因通知
            var reason = CloseReason.superseded
            let oldState = await old.connection.currentState()
            if case .closed(let actual) = oldState {
                reason = actual
            }
            await old.connection.close(reason: .superseded)
            // 旧连接已不在表中，关闭回调不会再报告：先通知旧 Session 关闭（其上的任务转为已中断），再通知新 Session 建立
            await onSessionClosed?(peerId, reason)
        }
        _ = await trustStore.updateName(peerId, name: session.peer.displayName)
        if recordAddress {
            _ = await trustStore.recordAddress(peerId, ip: session.peer.remoteAddr.ip, port: session.peer.remoteAddr.port)
        }
        await networkMonitor.setFastPolling(true)

        let conn = session.connection
        await conn.onClose { [weak self] reason in
            guard let manager = self else { return }
            Task { await manager.handleSessionClosed(peerId: peerId, conn: conn, reason: reason) }
        }

        let handler = self.onInboundMessage
        Task {
            while let msg = await conn.nextMessage() {
                // 已关闭（或已被取代）的 Session 上迟到的 FILE_OFFER 不再创建任务（SC2）
                if case .fileOffer = msg {
                    let open = await self.isCurrentOpen(peerId: peerId, conn: conn)
                    if !open {
                        continue
                    }
                }
                await handler?(peerId, msg)
            }
            // 该 Session 已收到的消息全部分发之后，才把它的关闭交给引擎（SC2，与 Android/Windows 的 S3 一致）
            await self.sessionDrained(peerId: peerId, conn: conn)
        }

        await onSessionOpened?(session)
    }

    /// 连接自行关闭（对方关闭、无响应、出错）：立即从表中移除；关闭等消息泵把已收到的消息分发完之后再交给引擎（SC2）。
    private func handleSessionClosed(peerId: DeviceId, conn: Connection, reason: CloseReason) async {
        guard let current = sessions[peerId], current.connection === conn else { return }
        sessions.removeValue(forKey: peerId)
        let id = ObjectIdentifier(conn)
        let drained = drainedUnclosed.remove(id) != nil
        if !drained {
            closedUndrained[id] = (peer: peerId, reason: reason)
        }
        if sessions.isEmpty {
            await networkMonitor.setFastPolling(false)
        }
        if drained {
            await onSessionClosed?(peerId, reason)
        }
    }

    /// 消息泵结束（连接已关闭、已收到的消息都已分发）。关闭回调已处理时由这里通知引擎；
    /// 被本机主动移除的 Session（closeSession、stopAll、被取代）已直接通知过，这里不再通知。
    private func sessionDrained(peerId: DeviceId, conn: Connection) async {
        let id = ObjectIdentifier(conn)
        if let entry = closedUndrained.removeValue(forKey: id) {
            await onSessionClosed?(peerId, entry.reason)
        } else if let current = sessions[peerId], current.connection === conn {
            drainedUnclosed.insert(id)
        }
    }

    /// 本机主动移除 Session 并直接通知引擎时调用：之后的关闭回调与消息泵结束不再重复通知。
    private func forgetCloseTracking(_ conn: Connection) {
        let id = ObjectIdentifier(conn)
        closedUndrained.removeValue(forKey: id)
        drainedUnclosed.remove(id)
    }

    private func isCurrentOpen(peerId: DeviceId, conn: Connection) async -> Bool {
        guard let current = sessions[peerId], current.connection === conn else { return false }
        let state = await conn.currentState()
        if case .closed = state {
            return false
        }
        return true
    }

    private func allocateConnId() -> ConnId {
        let id = ConnId(nextConnId)
        nextConnId += 1
        return id
    }
}
