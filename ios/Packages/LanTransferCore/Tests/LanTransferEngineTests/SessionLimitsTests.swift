import Foundation
import XCTest
@testable import LanTransferEngine
import LanTransferDomain
import LanTransferProtocol
import LanTransferTesting

/// 未建立信任的入站连接名额（R1）：同一来源 IP 至多 4 条，超出的立即关闭；连接结束后归还名额。
final class SessionLimitsTests: XCTestCase {
    private func waitCount(_ manager: SessionManager, _ wanted: Int) async -> Int {
        var last = -1
        for _ in 0..<150 {
            last = await manager.preTrustCount()
            if last == wanted {
                return last
            }
            try? await Task.sleep(nanoseconds: 20_000_000)
        }
        return last
    }

    func testInboundHandshakesAreLimitedPerSourceIpAndSlotsAreReleased() async throws {
        let hub = InMemoryNetworkHub()
        let ipB = Ipv4(192, 168, 1, 20)
        let ipC = Ipv4(192, 168, 1, 30)
        let iface = LocalInterface(name: "en0", kind: .wifi, address: ipB, prefixLength: 24)
        let monitor = FakeNetworkMonitor(interfaces: [iface])
        let transport = InMemoryTransport(hub: hub, primaryIp: ipB)
        let manager = SessionManager(
            transport: transport,
            networkGuard: LocalNetworkGuard(transport: transport, networkMonitor: monitor),
            networkMonitor: monitor,
            trustStore: InMemoryTrustStore(),
            clock: SystemClock()
        )
        let idB = DeviceIdentity(deviceId: DeviceId(bytes: Data(repeating: 0xB2, count: 16))!, keyPair: .generate(), displayName: "B")
        await manager.configure(
            identity: idB,
            addressLookup: { _ in nil },
            onSessionOpened: { _ in },
            onSessionClosed: { _, _ in },
            onInboundMessage: { _, _ in },
            onInboundPairing: { _ in },
            onInboundFailure: { _ in }
        )
        let listened = await manager.startListening()
        let port = try XCTUnwrap(listened)

        var clients: [any TcpConn] = []
        for _ in 0..<(SessionManager.maxPreTrustInboundPerIp + 1) {
            let r = await hub.connect(from: ipC, to: SocketAddr(ip: ipB, port: port))
            guard case .ok(let c) = r else {
                return XCTFail("connect failed: \(r)")
            }
            clients.append(c)
        }
        let held = await waitCount(manager, SessionManager.maxPreTrustInboundPerIp)
        XCTAssertEqual(held, SessionManager.maxPreTrustInboundPerIp)
        // 第 5 条在握手之前就被关闭，名额数保持不变
        try await Task.sleep(nanoseconds: 200_000_000)
        let still = await manager.preTrustCount()
        XCTAssertEqual(still, SessionManager.maxPreTrustInboundPerIp)

        for c in clients {
            await c.close()
        }
        let released = await waitCount(manager, 0)
        XCTAssertEqual(released, 0)
        await manager.stopAll(reason: .normal)
    }
}
