import Foundation
import XCTest
@testable import LanTransferEngine
import LanTransferDomain
import LanTransferProtocol
import LanTransferTesting

/// 握手截止时刻与 Pending 连接规则（D3）：意外的 PAIR_COMPLETE、发给接收方的 SESSION_RESULT(ACCEPTED)、白名单以外的消息、Pending 收件箱上限。
final class ConnectionPendingTests: XCTestCase {
    private let clock = SystemClock()
    private let addrI = SocketAddr(ip: Ipv4(192, 168, 1, 10), port: 50_001)
    private let addrR = SocketAddr(ip: Ipv4(192, 168, 1, 20), port: 42_580)

    private func identity(_ byte: UInt8, _ name: String, _ type: DeviceType) -> LocalHandshakeIdentity {
        LocalHandshakeIdentity(
            deviceId: DeviceId(bytes: Data(repeating: byte, count: 16))!,
            keyPair: .generate(),
            displayName: name,
            deviceType: type
        )
    }

    /// 在内存管道上完成一次 intent = PAIR 的握手，返回双方已启动的 Pending 连接（发起方、接收方）。
    /// initiatorIntent 是交给发起方 Connection 的 intent（R4）。
    private func pairedConnections(initiatorIntent: Intent = .session) async throws -> (initiator: Connection, responder: Connection) {
        let (client, server) = InMemoryTcpConn.pair(a: addrI, b: addrR)
        let idI = identity(0x11, "iPhone-A", .ios)
        let idR = identity(0x22, "Win-B", .windows)
        let deadline = clock.monotonicMs() + 5_000
        let responderClock = clock
        async let responded = Handshake.respond(
            conn: server,
            local: idR,
            ephemeral: EphemeralKeySources.secure,
            clock: responderClock,
            deadlineMs: deadline
        )
        let initiated = await Handshake.initiate(
            conn: client,
            local: idI,
            ephemeral: EphemeralKeySources.secure,
            clock: clock,
            deadlineMs: deadline
        ) { _ in
            .proceed(.pair)
        }
        let respondedOutcome = await responded

        guard case .done(let peerR, let intentI, let versionI, let sendI, let recvI, let readerI) = initiated else {
            XCTFail("initiator handshake failed: \(initiated)")
            throw CancellationError()
        }
        guard case .done(let peerI, let intentR, let versionR, let sendR, let recvR, let readerR) = respondedOutcome else {
            XCTFail("responder handshake failed: \(respondedOutcome)")
            throw CancellationError()
        }
        XCTAssertEqual(intentI, .pair)
        XCTAssertEqual(intentR, .pair)
        let initiator = Connection(
            sock: client,
            reader: readerI,
            peer: peerR,
            role: .initiator,
            version: versionI,
            sendCipher: sendI,
            receiveCipher: recvI,
            clock: clock,
            intent: initiatorIntent
        )
        let responder = Connection(
            sock: server,
            reader: readerR,
            peer: peerI,
            role: .responder,
            version: versionR,
            sendCipher: sendR,
            receiveCipher: recvR,
            clock: clock
        )
        await initiator.start()
        await responder.start()
        return (initiator, responder)
    }

    /// 只建立接收方 Connection：发起方保留套接字与发送密钥，可以写出任意明文（例如只有帧头的 Frame，R1）。
    private func rawInitiatorAndResponder() async throws -> (client: InMemoryTcpConn, send: RecordCipher, responder: Connection) {
        let (client, server) = InMemoryTcpConn.pair(a: addrI, b: addrR)
        let idI = identity(0x13, "iPhone-C", .ios)
        let idR = identity(0x24, "Win-D", .windows)
        let deadline = clock.monotonicMs() + 5_000
        let responderClock = clock
        async let responded = Handshake.respond(
            conn: server,
            local: idR,
            ephemeral: EphemeralKeySources.secure,
            clock: responderClock,
            deadlineMs: deadline
        )
        let initiated = await Handshake.initiate(
            conn: client,
            local: idI,
            ephemeral: EphemeralKeySources.secure,
            clock: clock,
            deadlineMs: deadline
        ) { _ in
            .proceed(.pair)
        }
        let respondedOutcome = await responded
        guard case .done(_, _, _, let sendI, _, _) = initiated else {
            XCTFail("initiator handshake failed: \(initiated)")
            throw CancellationError()
        }
        guard case .done(let peerI, _, let versionR, let sendR, let recvR, let readerR) = respondedOutcome else {
            XCTFail("responder handshake failed: \(respondedOutcome)")
            throw CancellationError()
        }
        let responder = Connection(
            sock: server,
            reader: readerR,
            peer: peerI,
            role: .responder,
            version: versionR,
            sendCipher: sendR,
            receiveCipher: recvR,
            clock: clock
        )
        await responder.start()
        return (client, sendI, responder)
    }

    /// 只有帧头、声明载荷长度为 length 的明文（载荷不发送）。
    private func frameHeader(_ type: MessageType, length: Int) -> Data {
        let len = UInt32(length)
        return Data([
            0x4C, 0x54, type.rawValue,
            UInt8((len >> 24) & 0xFF), UInt8((len >> 16) & 0xFF), UInt8((len >> 8) & 0xFF), UInt8(len & 0xFF),
        ])
    }

    private func waitClosed(_ c: Connection) async -> CloseReason? {
        for _ in 0..<150 {
            let st = await c.currentState()
            if case .closed(let reason) = st {
                return reason
            }
            try? await Task.sleep(nanoseconds: 20_000_000)
        }
        return nil
    }

    private func waitState(_ c: Connection, _ wanted: ConnectionState) async -> Bool {
        for _ in 0..<150 {
            let st = await c.currentState()
            if st == wanted {
                return true
            }
            try? await Task.sleep(nanoseconds: 20_000_000)
        }
        return false
    }

    private var sampleText: ProtocolMessage {
        .text(messageId: MessageId(bytes: Data(repeating: 0x42, count: 16))!, sentAt: 1, body: Data("hi".utf8))
    }

    func testResponderHandshakeWithoutPreambleTimesOut() async {
        let (client, server) = InMemoryTcpConn.pair(a: addrI, b: addrR)
        let started = clock.monotonicMs()
        let outcome = await Handshake.respond(
            conn: server,
            local: identity(0x22, "Win-B", .windows),
            ephemeral: EphemeralKeySources.secure,
            clock: clock,
            deadlineMs: started + 200
        )
        guard case .failed(let failure) = outcome else {
            return XCTFail("expected failure, got \(outcome)")
        }
        XCTAssertEqual(failure, .noVersionResponse)
        let elapsed = clock.monotonicMs() - started
        XCTAssertLessThan(elapsed, 3_000)
        await client.close()
    }

    func testUnexpectedPairCompleteClosesWithProtocolError() async throws {
        let (initiator, responder) = try await pairedConnections()
        await initiator.send(.pairComplete, priority: .control)
        let reason = await waitClosed(responder)
        XCTAssertEqual(reason, .protocolError)
        await initiator.close(reason: .local(.normal))
    }

    func testExpectedPairCompleteActivatesResponder() async throws {
        let (initiator, responder) = try await pairedConnections()
        await responder.expectPairComplete()
        await initiator.send(.pairComplete, priority: .control)
        await initiator.send(sampleText, priority: .text)
        let first = await responder.nextMessage()
        let second = await responder.nextMessage()
        XCTAssertEqual(first, .pairComplete)
        XCTAssertEqual(second, sampleText)
        let active = await waitState(responder, .active)
        XCTAssertTrue(active)
        await initiator.close(reason: .local(.normal))
        await responder.close(reason: .local(.normal))
    }

    func testSessionResultAcceptedDoesNotActivateResponder() async throws {
        let (initiator, responder) = try await pairedConnections()
        await initiator.send(.sessionResult(result: .accepted), priority: .control)
        await initiator.send(sampleText, priority: .text)
        let reason = await waitClosed(responder)
        XCTAssertEqual(reason, .pendingViolation)
        await initiator.close(reason: .local(.normal))
    }

    func testPendingViolationRepliesNotTrusted() async throws {
        let (initiator, responder) = try await pairedConnections()
        await initiator.send(sampleText, priority: .text)
        let reply = await initiator.nextMessage()
        XCTAssertEqual(reply, .sessionResult(result: .notTrusted))
        let reason = await waitClosed(responder)
        XCTAssertEqual(reason, .pendingViolation)
    }

    func testPendingRejectsForbiddenTypeAtHeaderBeforePayloadArrives() async throws {
        let (client, send, responder) = try await rawInitiatorAndResponder()
        _ = await client.write(send.seal(frameHeader(.fileChunk, length: 2 * 1024 * 1024)))
        let reason = await waitClosed(responder)
        XCTAssertEqual(reason, .pendingViolation)
        await client.close()
    }

    func testPendingRejectsOversizedWhitelistedFrameAtHeader() async throws {
        let (client, send, responder) = try await rawInitiatorAndResponder()
        _ = await client.write(send.seal(frameHeader(.pairRequest, length: Connection.pendingMaxPayload + 1)))
        let reason = await waitClosed(responder)
        XCTAssertEqual(reason, .protocolError)
        await client.close()
    }

    func testPairIntentInitiatorDoesNotActivateOnAccepted() async throws {
        let (initiator, responder) = try await pairedConnections(initiatorIntent: .pair)
        await responder.send(.sessionResult(result: .accepted), priority: .control)
        await responder.send(sampleText, priority: .text)
        let reason = await waitClosed(initiator)
        XCTAssertEqual(reason, .pendingViolation)
        await responder.close(reason: .local(.normal))
    }

    func testPendingInboxIsBounded() async throws {
        let (initiator, responder) = try await pairedConnections()
        for _ in 0..<(Connection.pendingInboxLimit + 8) {
            await initiator.send(.pairCancel(reason: .user), priority: .control)
        }
        let reason = await waitClosed(responder)
        XCTAssertEqual(reason, .protocolError)
        await initiator.close(reason: .local(.normal))
    }
}
