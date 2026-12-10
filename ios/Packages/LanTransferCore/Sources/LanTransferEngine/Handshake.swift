import Foundation
import LanTransferDomain
import LanTransferProtocol

/// 带缓冲的 TCP 读取器：保留握手阶段多读到的后续 record 字节并移交给 Connection 读循环。
public actor ConnReader {
    private let conn: any TcpConn
    private var buffer: [UInt8] = []
    private var offset: Int = 0

    public init(conn: any TcpConn) {
        self.conn = conn
    }

    public func readExactly(_ count: Int) async -> Data? {
        if count == 0 { return Data() }
        var out: [UInt8] = []
        out.reserveCapacity(count)
        while out.count < count {
            if offset < buffer.count {
                let take = min(count - out.count, buffer.count - offset)
                out.append(contentsOf: buffer[offset..<(offset + take)])
                offset += take
                if offset == buffer.count {
                    buffer.removeAll(keepingCapacity: true)
                    offset = 0
                }
            } else {
                guard let chunk = await conn.read(maxBytes: 64 * 1024), !chunk.isEmpty else {
                    return nil
                }
                buffer = [UInt8](chunk)
                offset = 0
            }
        }
        return Data(out)
    }

    public func readSome(maxBytes: Int = 64 * 1024) async -> Data? {
        if offset < buffer.count {
            let take = min(maxBytes, buffer.count - offset)
            let data = Data(buffer[offset..<(offset + take)])
            offset += take
            if offset == buffer.count {
                buffer.removeAll(keepingCapacity: true)
                offset = 0
            }
            return data
        }
        return await conn.read(maxBytes: maxBytes)
    }
}

internal struct LocalHandshakeIdentity: Sendable {
    let deviceId: DeviceId
    let keyPair: X25519KeyPair
    let displayName: String
    let deviceType: DeviceType
}

internal enum Msg2Decision: Sendable {
    case proceed(Intent)
    case stop(OpenFailure?)
}

internal enum HandshakeOutcome: Sendable {
    case done(
        peer: PeerIdentity,
        intent: Intent,
        version: ProtocolVersion,
        send: RecordCipher,
        receive: RecordCipher,
        reader: ConnReader
    )
    case failed(OpenFailure)
    case merged(PeerIdentity)
}

/// 截止计时（握手与等待首条消息）：到期时执行 onExpire（关闭连接，使阻塞中的读取立即返回）。
/// finish() 与到期互斥：先 finish 则不再触发；先到期则 finish 返回 true。
internal final class DeadlineTimer: @unchecked Sendable {
    private let lock = NSLock()
    private var expired = false
    private var finished = false
    private var task: Task<Void, Never>?

    init(clock: any ClockPort, deadlineMs: Int64, onExpire: @escaping @Sendable () async -> Void) {
        let delay = deadlineMs - clock.monotonicMs()
        let t = Task {
            if delay > 0 {
                do {
                    try await clock.sleep(milliseconds: delay)
                } catch {
                    return
                }
            }
            if self.markExpired() {
                await onExpire()
            }
        }
        lock.withLock { task = t }
    }

    var isExpired: Bool {
        lock.withLock { expired }
    }

    /// 结束计时；返回是否已经到期。
    @discardableResult
    func finish() -> Bool {
        lock.withLock { () -> Bool in
            finished = true
            task?.cancel()
            task = nil
            return expired
        }
    }

    private func markExpired() -> Bool {
        lock.withLock { () -> Bool in
            if finished {
                return false
            }
            expired = true
            return true
        }
    }
}

/// 连接前导（"LANT" || major || minor）与 Noise_XX_25519_AESGCM_SHA256 三步握手（TCP 帧封装 `len:u16_be || noise_message`）。
/// 整个握手必须在 deadlineMs（单调时钟）之前完成：到期时关闭套接字，前导阶段报 NoVersionResponse，之后报 Timeout（与 Android/Windows 一致）。
/// 失败时由调用方关闭 conn。
internal enum Handshake {
    static func initiate(
        conn: any TcpConn,
        local: LocalHandshakeIdentity,
        ephemeral: any EphemeralKeySource,
        clock: any ClockPort,
        deadlineMs: Int64,
        version: ProtocolVersion = .current,
        decide: @Sendable (PeerIdentity) async -> Msg2Decision
    ) async -> HandshakeOutcome {
        let timer = DeadlineTimer(clock: clock, deadlineMs: deadlineMs) {
            await conn.close()
        }
        let outcome = await initiateSteps(conn: conn, local: local, ephemeral: ephemeral, version: version, timer: timer, decide: decide)
        let expired = timer.finish()
        if expired, case .done = outcome {
            return .failed(.timeout)
        }
        return outcome
    }

    private static func initiateSteps(
        conn: any TcpConn,
        local: LocalHandshakeIdentity,
        ephemeral: any EphemeralKeySource,
        version: ProtocolVersion,
        timer: DeadlineTimer,
        decide: @Sendable (PeerIdentity) async -> Msg2Decision
    ) async -> HandshakeOutcome {
        let reader = ConnReader(conn: conn)
        let mine = PreambleCodec.encode(version)
        guard await conn.write(mine) else {
            return stepFailed(.protocolError, timer: timer)
        }
        guard let theirs = await reader.readExactly(PreambleCodec.size) else {
            return .failed(timer.isExpired ? .noVersionResponse : .protocolError)
        }
        guard let remoteVer = PreambleCodec.decode(theirs) else {
            return .failed(.protocolError)
        }
        let negotiated: ProtocolVersion
        switch PreambleCodec.negotiate(local: version, remote: remoteVer) {
        case .compatible(let v):
            negotiated = v
        case .incompatible(let loc, let rem):
            return .failed(.versionIncompatible(local: loc, remote: rem))
        }

        let noise = NoiseXX(
            role: .initiator,
            localStatic: local.keyPair,
            prologue: NoiseXX.prologue(preambleI: mine, preambleR: theirs),
            ephemeral: ephemeral
        )

        do {
            let msg1 = try noise.writeMessage(payload: Data())
            guard await writeFramed(conn: conn, message: msg1) else {
                return stepFailed(.protocolError, timer: timer)
            }
            guard let msg2 = await readFramed(reader: reader) else {
                return stepFailed(.protocolError, timer: timer)
            }
            let payload2 = try noise.readMessage(msg2)
            // 身份载荷不合法与认证失败同样处理（与 Android/Windows 一致）
            guard let id2 = HandshakeIdentityCodec.decode(payload2, expectIntent: false, version: negotiated),
                  DisplayNameRules.isAcceptableRemote(id2.displayName),
                  let remoteStatic = noise.remoteStatic else {
                return .failed(.handshakeAuthFailed)
            }
            let peer = PeerIdentity(
                deviceId: id2.deviceId,
                displayName: id2.displayName,
                deviceType: id2.deviceType,
                publicKey: remoteStatic,
                remoteAddr: conn.remote
            )

            switch await decide(peer) {
            case .stop(let failure):
                if let failure {
                    return .failed(failure)
                }
                return .merged(peer)
            case .proceed(let intent):
                let id3 = HandshakeIdentity(
                    deviceId: local.deviceId,
                    displayName: local.displayName,
                    deviceType: local.deviceType,
                    intent: intent
                )
                let msg3 = try noise.writeMessage(payload: HandshakeIdentityCodec.encode(id3))
                guard await writeFramed(conn: conn, message: msg3) else {
                    return stepFailed(.protocolError, timer: timer)
                }
                let (sendCipher, recvCipher) = noise.split()
                return .done(
                    peer: peer,
                    intent: intent,
                    version: negotiated,
                    send: sendCipher,
                    receive: recvCipher,
                    reader: reader
                )
            }
        } catch is HandshakeAuthError {
            return .failed(.handshakeAuthFailed)
        } catch {
            return stepFailed(.protocolError, timer: timer)
        }
    }

    static func respond(
        conn: any TcpConn,
        local: LocalHandshakeIdentity,
        ephemeral: any EphemeralKeySource,
        clock: any ClockPort,
        deadlineMs: Int64,
        version: ProtocolVersion = .current
    ) async -> HandshakeOutcome {
        let timer = DeadlineTimer(clock: clock, deadlineMs: deadlineMs) {
            await conn.close()
        }
        let outcome = await respondSteps(conn: conn, local: local, ephemeral: ephemeral, version: version, timer: timer)
        let expired = timer.finish()
        if expired, case .done = outcome {
            return .failed(.timeout)
        }
        return outcome
    }

    private static func respondSteps(
        conn: any TcpConn,
        local: LocalHandshakeIdentity,
        ephemeral: any EphemeralKeySource,
        version: ProtocolVersion,
        timer: DeadlineTimer
    ) async -> HandshakeOutcome {
        let reader = ConnReader(conn: conn)
        guard let theirs = await reader.readExactly(PreambleCodec.size) else {
            return .failed(timer.isExpired ? .noVersionResponse : .protocolError)
        }
        guard let remoteVer = PreambleCodec.decode(theirs) else {
            return .failed(.protocolError)
        }
        let mine = PreambleCodec.encode(version)
        guard await conn.write(mine) else {
            return stepFailed(.protocolError, timer: timer)
        }
        let negotiated: ProtocolVersion
        switch PreambleCodec.negotiate(local: version, remote: remoteVer) {
        case .compatible(let v):
            negotiated = v
        case .incompatible(let loc, let rem):
            return .failed(.versionIncompatible(local: loc, remote: rem))
        }

        let noise = NoiseXX(
            role: .responder,
            localStatic: local.keyPair,
            prologue: NoiseXX.prologue(preambleI: theirs, preambleR: mine),
            ephemeral: ephemeral
        )

        do {
            guard let msg1 = await readFramed(reader: reader) else {
                return stepFailed(.protocolError, timer: timer)
            }
            let payload1 = try noise.readMessage(msg1)
            // msg1 载荷必须为空；不为空与认证失败同样处理（与 Android/Windows 一致）
            guard payload1.isEmpty else {
                return .failed(.handshakeAuthFailed)
            }
            let id2 = HandshakeIdentity(
                deviceId: local.deviceId,
                displayName: local.displayName,
                deviceType: local.deviceType,
                intent: nil
            )
            let msg2 = try noise.writeMessage(payload: HandshakeIdentityCodec.encode(id2))
            guard await writeFramed(conn: conn, message: msg2) else {
                return stepFailed(.protocolError, timer: timer)
            }
            guard let msg3 = await readFramed(reader: reader) else {
                return stepFailed(.protocolError, timer: timer)
            }
            let payload3 = try noise.readMessage(msg3)
            guard let id3 = HandshakeIdentityCodec.decode(payload3, expectIntent: true, version: negotiated),
                  let intent = id3.intent,
                  DisplayNameRules.isAcceptableRemote(id3.displayName),
                  let remoteStatic = noise.remoteStatic else {
                return .failed(.handshakeAuthFailed)
            }
            let peer = PeerIdentity(
                deviceId: id3.deviceId,
                displayName: id3.displayName,
                deviceType: id3.deviceType,
                publicKey: remoteStatic,
                remoteAddr: conn.remote
            )
            let (sendCipher, recvCipher) = noise.split()
            return .done(
                peer: peer,
                intent: intent,
                version: negotiated,
                send: sendCipher,
                receive: recvCipher,
                reader: reader
            )
        } catch is HandshakeAuthError {
            return .failed(.handshakeAuthFailed)
        } catch {
            return stepFailed(.protocolError, timer: timer)
        }
    }

    /// 前导之后的步骤失败：截止时刻已到（套接字已被关闭）时报 Timeout，否则报给定原因。
    private static func stepFailed(_ failure: OpenFailure, timer: DeadlineTimer) -> HandshakeOutcome {
        .failed(timer.isExpired ? .timeout : failure)
    }

    private static func writeFramed(conn: any TcpConn, message: Data) async -> Bool {
        guard message.count <= Int(UInt16.max) else { return false }
        let len = UInt16(message.count)
        var out = Data(capacity: 2 + message.count)
        out.append(UInt8((len >> 8) & 0xFF))
        out.append(UInt8(len & 0xFF))
        out.append(message)
        return await conn.write(out)
    }

    private static func readFramed(reader: ConnReader) async -> Data? {
        guard let lenData = await reader.readExactly(2) else { return nil }
        let b = [UInt8](lenData)
        let len = (Int(b[0]) << 8) | Int(b[1])
        guard len > 0 else { return nil }
        return await reader.readExactly(len)
    }
}
