import Foundation
import LanTransferDomain
import LanTransferProtocol

/// 出站消息优先级：P0 控制、P1 文字、P2 文件分片。
public enum SendPriority: Sendable {
    case control
    case text
    case fileChunk
}

public enum ConnectionState: Hashable, Sendable {
    case pending
    case active
    case closed(CloseReason)
}

/// 握手完成后的加密会话连接驱动：管理 P0/P1/P2 优先级单写循环、记录层解密+帧解码读循环、5 s 心跳与 15 s 无响应超时。
public actor Connection {
    private static let pendingAllowed: Set<MessageType> = [
        .sessionResult, .sessionClose, .heartbeat,
        .pairRequest, .pairNonce, .pairReveal, .pairDecision, .pairCancel, .pairComplete,
        .qrPairRequest, .qrPairResult,
    ]

    /// Pending 连接最多缓存这么多条尚未取走的消息；超过时按协议错误关闭，防止对方无限堆积数据（D3）。
    internal static let pendingInboxLimit = 32

    /// Pending 阶段单帧载荷上限（R1）：白名单中最大的配对消息只有几十字节。
    internal static let pendingMaxPayload = 64 * 1024

    public nonisolated let peer: PeerIdentity
    public nonisolated let role: HandshakeRole
    public nonisolated let version: ProtocolVersion

    private let sock: any TcpConn
    private let reader: ConnReader
    private let sendCipher: RecordCipher
    private let recvStream: RecordReader
    private let decoder: FrameDecoder
    private let clock: any ClockPort
    private let timings: SessionTimings
    /// 握手时协商的 intent：只有 SESSION 的发起方连接在收到 SESSION_RESULT(ACCEPTED) 时升级为 Active（R4）。
    private let intent: Intent

    private var state: ConnectionState = .pending
    /// 与 state 变为 closed 同步置位，不经过 actor 切换即可读取（见 isClosed）。
    private nonisolated let closedFlag = ClosedFlag()
    private var incomingQueue: [ProtocolMessage] = []
    private var incomingWaiter: CheckedContinuation<ProtocolMessage?, Never>?
    private var incomingFinished: Bool = false
    private var p0Queue: [ProtocolMessage] = []
    private var p1Queue: [ProtocolMessage] = []
    private var p2Queue: [ProtocolMessage] = []
    private var writerWaiter: CheckedContinuation<Void, Never>?
    private var lastSentMs: Int64
    private var lastReceivedMs: Int64
    private var readTask: Task<Void, Never>?
    private var writeTask: Task<Void, Never>?
    private var timerTask: Task<Void, Never>?
    private var closeCallbacks: [@Sendable (CloseReason) -> Void] = []
    /// 接收方 / 显示方的配对状态机正在等待 PAIR_COMPLETE（AwaitingComplete）；只有此时收到 PAIR_COMPLETE 才升级为 Active（D3）。
    private var pairCompleteExpected = false

    public init(
        sock: any TcpConn,
        reader: ConnReader,
        peer: PeerIdentity,
        role: HandshakeRole,
        version: ProtocolVersion,
        sendCipher: RecordCipher,
        receiveCipher: RecordCipher,
        clock: any ClockPort,
        timings: SessionTimings = .default,
        intent: Intent = .session
    ) {
        self.sock = sock
        self.reader = reader
        self.peer = peer
        self.role = role
        self.version = version
        self.sendCipher = sendCipher
        self.recvStream = receiveCipher.openStream()
        self.decoder = FrameDecoder(version: version)
        self.clock = clock
        self.timings = timings
        self.intent = intent
        let now = clock.monotonicMs()
        self.lastSentMs = now
        self.lastReceivedMs = now
    }

    /// 按到达顺序取出下一条消息；可在配对升级为会话时无缝交接给新消费者，不丢失任何在途消息。
    public func nextMessage() async -> ProtocolMessage? {
        if !incomingQueue.isEmpty {
            return incomingQueue.removeFirst()
        }
        if incomingFinished {
            return nil
        }
        return await withCheckedContinuation { cont in
            self.incomingWaiter = cont
        }
    }

    private func deliverIncoming(_ msg: ProtocolMessage) {
        if let waiter = incomingWaiter {
            incomingWaiter = nil
            waiter.resume(returning: msg)
        } else {
            incomingQueue.append(msg)
        }
    }

    private func finishIncoming() {
        incomingFinished = true
        if let waiter = incomingWaiter {
            incomingWaiter = nil
            waiter.resume(returning: nil)
        }
    }

    public func start() {
        guard readTask == nil else { return }
        readTask = Task { await self.runReadLoop() }
        writeTask = Task { await self.runWriteLoop() }
        timerTask = Task { await self.runTimerLoop() }
    }

    public func currentState() -> ConnectionState {
        state
    }

    /// 连接是否已关闭。不需要 await：SessionManager 在没有挂起点的判定中（同时互连判定、登记）用它排除已关闭的 Session。
    public nonisolated var isClosed: Bool {
        closedFlag.isSet
    }

    public func onClose(_ callback: @escaping @Sendable (CloseReason) -> Void) {
        if case .closed(let reason) = state {
            callback(reason)
        } else {
            closeCallbacks.append(callback)
        }
    }

    public func promoteToActive() {
        if case .pending = state {
            state = .active
        }
    }

    /// 配对状态机进入 AwaitingComplete（接收方已接受 / 显示方令牌已通过）时由 PairingService 调用，此后的 PAIR_COMPLETE 才有效。
    public func expectPairComplete() {
        pairCompleteExpected = true
    }

    /// 丢弃写队列中尚未写出的某个传输任务的 FILE_CHUNK / FILE_END（发送方停止该任务时调用）。
    public func dropQueuedChunks(transferId: TransferId) {
        p2Queue.removeAll { msg in
            switch msg {
            case .fileChunk(let tid, _, _, _):
                return tid == transferId
            case .fileEnd(let tid, _, _):
                return tid == transferId
            default:
                return false
            }
        }
    }

    public func send(_ message: ProtocolMessage, priority: SendPriority = .control) {
        if case .closed = state { return }
        switch priority {
        case .control: p0Queue.append(message)
        case .text: p1Queue.append(message)
        case .fileChunk: p2Queue.append(message)
        }
        wakeWriter()
    }

    public func sendAndClose(_ lastMessage: ProtocolMessage, reason: CloseReason) async {
        send(lastMessage, priority: .control)
        try? await clock.sleep(milliseconds: 50)
        await close(reason: reason)
    }

    public func closeGracefully(reason: SessionCloseReason) async {
        await sendAndClose(.sessionClose(reason: reason), reason: .local(reason))
    }

    public func close(reason: CloseReason) async {
        if case .closed = state { return }
        state = .closed(reason)
        closedFlag.set()
        decoder.close()
        wakeWriter()
        readTask?.cancel()
        writeTask?.cancel()
        timerTask?.cancel()
        await sock.close()
        finishIncoming()
        let callbacks = closeCallbacks
        closeCallbacks.removeAll()
        for cb in callbacks {
            cb(reason)
        }
    }

    // MARK: - Loops

    private func runReadLoop() async {
        while !Task.isCancelled {
            guard let encrypted = await reader.readSome(maxBytes: 64 * 1024), !encrypted.isEmpty else {
                await close(reason: .peerClosed(nil))
                return
            }
            let fed = recvStream.feed(encrypted)
            // 完整性错误之前已解密的记录照常处理（与 Android 一致），之后再关闭
            for plain in fed.chunks {
                let batch = decoder.feed([UInt8](plain)) { header, decoded in
                    self.admitsWhilePending(header, after: decoded)
                }
                for msg in batch.messages {
                    // 只有完整的帧才刷新“最近收到”时刻（18.6）：零散字节不能让连接一直保持
                    lastReceivedMs = clock.monotonicMs()
                    if !acceptIncoming(msg) {
                        return
                    }
                }
                if let rejected = batch.rejected {
                    await rejectPending(rejected)
                    return
                }
                if batch.error != nil {
                    await close(reason: .protocolError)
                    return
                }
            }
            if fed.integrityError {
                await close(reason: .integrityFailed)
                return
            }
        }
    }

    /// Pending 阶段在帧头就检查（R1）：类型不在白名单或载荷超过 pendingMaxPayload 时拒绝，不缓存载荷。
    /// 本次输入中排在前面、尚未分发的消息会让连接升级为 Active 时照常放行（与 acceptIncoming 的判断一致）。
    private func admitsWhilePending(_ header: FrameHeader, after decoded: [ProtocolMessage]) -> Bool {
        guard case .pending = state else { return true }
        if Self.pendingAllowed.contains(header.type) && Int(header.length) <= Self.pendingMaxPayload {
            return true
        }
        for msg in decoded where activates(msg) {
            return true
        }
        return false
    }

    /// 帧头被拒绝：白名单以外的类型按 Pending 违规处理（同 acceptIncoming），超长按协议错误关闭。
    private func rejectPending(_ header: FrameHeader) async {
        if case .closed = state { return }
        if !Self.pendingAllowed.contains(header.type) {
            Task { await self.sendAndClose(.sessionResult(result: .notTrusted), reason: .pendingViolation) }
        } else {
            await close(reason: .protocolError)
        }
    }

    /// 由读循环原子升级为 Active 的消息：intent 为 SESSION 的发起方收到 ACCEPTED（R4）；接收方在等待 PAIR_COMPLETE 时收到它。
    /// 配对连接的发起方由 SessionManager.promote 升级。
    private func activates(_ msg: ProtocolMessage) -> Bool {
        switch msg {
        case .sessionResult(let res):
            return res == .accepted && role == .initiator && intent == .session
        case .pairComplete:
            return role == .responder && pairCompleteExpected
        default:
            return false
        }
    }

    private func acceptIncoming(_ msg: ProtocolMessage) -> Bool {
        if case .closed = state {
            return false
        }
        if case .pending = state {
            if !Self.pendingAllowed.contains(msg.type) {
                // 白名单以外的消息：回复 SESSION_RESULT(NOT_TRUSTED) 后关闭（C1.11、10.4），与 Android/Windows 一致
                Task { await self.sendAndClose(.sessionResult(result: .notTrusted), reason: .pendingViolation) }
                return false
            }
            if incomingQueue.count >= Self.pendingInboxLimit {
                Task { await self.close(reason: .protocolError) }
                return false
            }
        }
        // 原子升级：防止对方紧随 SESSION_RESULT(ACCEPTED) / PAIR_COMPLETE 后的业务帧被误判为 Pending 违规。
        // 只有 intent 为 SESSION 的发起方收到 ACCEPTED（R4）、接收方在等待 PAIR_COMPLETE 时收到 PAIR_COMPLETE 才升级（D3）
        switch msg {
        case .sessionResult(let res):
            if res == .accepted, role == .initiator, intent == .session, case .pending = state {
                state = .active
            }
        case .pairComplete:
            if case .pending = state {
                guard role == .responder, pairCompleteExpected else {
                    // 意外的 PAIR_COMPLETE（例如仍在等待用户确认）：按协议错误关闭
                    Task { await self.close(reason: .protocolError) }
                    return false
                }
                state = .active
            }
        case .sessionClose(let reason):
            deliverIncoming(msg)
            Task { await self.close(reason: .peerClosed(reason)) }
            return false
        case .heartbeat:
            return true
        default:
            break
        }
        deliverIncoming(msg)
        return true
    }

    private func runWriteLoop() async {
        while !Task.isCancelled {
            guard let msg = dequeueNext() else {
                if case .closed = state { return }
                await withCheckedContinuation { (cont: CheckedContinuation<Void, Never>) in
                    self.writerWaiter = cont
                }
                continue
            }
            if msg == .heartbeat && (clock.monotonicMs() - lastSentMs) < timings.heartbeatMs {
                continue
            }
            let encoded: Data
            switch FrameEncoder.encode(msg, version: version) {
            case .ok(let data):
                encoded = data
            case .payloadTooLarge:
                continue
            }
            let sealed = sendCipher.seal(encoded)
            guard await sock.write(sealed) else {
                await close(reason: .peerClosed(nil))
                return
            }
            lastSentMs = clock.monotonicMs()
        }
    }

    private func runTimerLoop() async {
        while !Task.isCancelled {
            do {
                try await clock.sleep(milliseconds: 1_000)
            } catch {
                return
            }
            if case .closed = state { return }
            let now = clock.monotonicMs()
            if now - lastReceivedMs >= timings.idleTimeoutMs {
                await close(reason: .peerUnresponsive)
                return
            }
            if now - lastSentMs >= timings.heartbeatMs {
                send(.heartbeat, priority: .control)
            }
        }
    }

    private func dequeueNext() -> ProtocolMessage? {
        if !p0Queue.isEmpty { return p0Queue.removeFirst() }
        if !p1Queue.isEmpty { return p1Queue.removeFirst() }
        if !p2Queue.isEmpty { return p2Queue.removeFirst() }
        return nil
    }

    private func wakeWriter() {
        if let waiter = writerWaiter {
            writerWaiter = nil
            waiter.resume()
        }
    }
}

/// 只会从 false 变为 true 的线程安全标志。
internal final class ClosedFlag: @unchecked Sendable {
    private let lock = NSLock()
    private var value = false

    var isSet: Bool {
        lock.withLock { value }
    }

    func set() {
        lock.withLock { value = true }
    }
}
