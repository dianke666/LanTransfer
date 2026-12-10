import Foundation
import XCTest
@testable import LanTransferEngine
import LanTransferDomain
import LanTransferProtocol
import LanTransferTesting

/// 引擎层端到端集成测试：在内存管道上验证 QR 快速配对、加密无损文字传输与文件分片 SHA-256 校验落盘。
final class EngineFlowTests: XCTestCase {
    /// 轮询等待接收方提交指定文件（最多 timeoutMs）。
    private func waitCommitted(_ storage: InMemoryReceiveStorage, _ name: String, timeoutMs: Int) async -> Data? {
        var waited = 0
        while waited < timeoutMs {
            if let data = await storage.committedFile(name) {
                return data
            }
            try? await Task.sleep(nanoseconds: 50_000_000)
            waited += 50
        }
        return await storage.committedFile(name)
    }

    /// 轮询等待引擎内存中的任务数达到 count 且全部完成（提交文件之后状态才写入）。
    private func waitAllCompleted(_ host: EngineHost, count: Int, timeoutMs: Int) async -> Bool {
        var waited = 0
        while waited <= timeoutMs {
            let tasks = await host.fileTransferEngine.allTasks()
            if tasks.count == count && tasks.allSatisfy({ $0.state == .completed }) {
                return true
            }
            try? await Task.sleep(nanoseconds: 50_000_000)
            waited += 50
        }
        return false
    }

    func testQrPairTextAndFileTransferEndToEnd() async throws {
        let hub = InMemoryNetworkHub()
        let ipA = Ipv4(192, 168, 1, 10)
        let ipB = Ipv4(192, 168, 1, 20)
        let ifaceA = LocalInterface(name: "en0", kind: .wifi, address: ipA, prefixLength: 24)
        let ifaceB = LocalInterface(name: "en0", kind: .wifi, address: ipB, prefixLength: 24)

        let idA = DeviceIdentity(deviceId: DeviceId(bytes: Data(repeating: 0xAA, count: 16))!, keyPair: .generate(), displayName: "iPhone-A")
        let idB = DeviceIdentity(deviceId: DeviceId(bytes: Data(repeating: 0xBB, count: 16))!, keyPair: .generate(), displayName: "Win-B")

        let storeA = InMemoryHistoryAndTaskStore()
        let storeB = InMemoryHistoryAndTaskStore()
        let trustA = InMemoryTrustStore()
        let trustB = InMemoryTrustStore()
        let recvA = InMemoryReceiveStorage()
        let recvB = InMemoryReceiveStorage()
        let srcA = InMemorySourceFiles()
        let srcB = InMemorySourceFiles()

        let hostA = EngineHost(
            networkMonitor: FakeNetworkMonitor(interfaces: [ifaceA]),
            transport: InMemoryTransport(hub: hub, primaryIp: ipA),
            receiveStorage: recvA,
            sourceFiles: srcA,
            identityStore: InMemoryIdentityStore(identity: idA),
            trustStore: trustA,
            historyStore: storeA,
            taskStore: storeA,
            settingsStore: InMemorySettingsStore(),
            clipboard: InMemoryClipboard(),
            notifier: InMemoryNotifier(),
            lifecycle: FakeAppLifecycle(),
            deviceType: .ios
        )
        let hostB = EngineHost(
            networkMonitor: FakeNetworkMonitor(interfaces: [ifaceB]),
            transport: InMemoryTransport(hub: hub, primaryIp: ipB),
            receiveStorage: recvB,
            sourceFiles: srcB,
            identityStore: InMemoryIdentityStore(identity: idB),
            trustStore: trustB,
            historyStore: storeB,
            taskStore: storeB,
            settingsStore: InMemorySettingsStore(),
            clipboard: InMemoryClipboard(),
            notifier: InMemoryNotifier(),
            lifecycle: FakeAppLifecycle(),
            deviceType: .windows
        )

        await hostA.start()
        await hostB.start()

        // 1. B 展示二维码，A 扫码配对
        let rawQr = await hostB.currentQrText()
        let qrText = try XCTUnwrap(rawQr)
        let qrErr = await hostA.pairingService.pairByQr(text: qrText)
        XCTAssertNil(qrErr)

        // 等待双方完成信任写入与会话升级
        try await Task.sleep(nanoseconds: 250_000_000)
        let trustedOnA = await trustA.get(idB.deviceId)
        let trustedOnB = await trustB.get(idA.deviceId)
        XCTAssertNotNil(trustedOnA)
        XCTAssertNotNil(trustedOnB)

        // 2. A 向 B 发送无损文字（含 CRLF、NUL、Emoji）
        let payloadText = "Hello\r\n世界\u{0000}🚀"
        let textRes = await hostA.textService.sendText(peer: idB.deviceId, text: payloadText)
        guard case .sent(let msgId) = textRes else {
            return XCTFail("Expected text sent")
        }
        try await Task.sleep(nanoseconds: 250_000_000)
        let receivedTextRecord = await storeB.findText(peer: idA.deviceId, id: msgId)
        XCTAssertNotNil(receivedTextRecord)
        XCTAssertEqual(receivedTextRecord.flatMap { StrictUtf8.decode($0.textUtf8) }, payloadText)

        // 3. B 开启自动接收，A 发送 150 KiB 二进制文件（跨多个 64 KiB 分片）
        await hostB.setAutoAccept(peer: idA.deviceId, enabled: true)
        let fileData = Data((0..<(150 * 1024)).map { UInt8($0 & 0xFF) })
        let srcRef = SourceRef("mem://photo.bin")
        await srcA.add(ref: srcRef, name: "photo.bin", data: fileData, mime: "application/octet-stream")
        let sendFileRes = await hostA.fileTransferEngine.sendFiles(peer: idB.deviceId, sources: [srcRef])
        guard case .started = sendFileRes else {
            return XCTFail("Expected file transfer started, got \(sendFileRes)")
        }

        let committed = await waitCommitted(recvB, "photo.bin", timeoutMs: 5_000)
        XCTAssertEqual(committed, fileData)

        // 4. 超过 4 MiB 未确认窗口的大文件：发送方按 FILE_ACK 推进，不会卡住，接收方逐块校验 offset 连续
        var bigData = Data(count: 5 * 1024 * 1024 + 123)
        bigData[0] = 0x01
        bigData[bigData.count / 2] = 0x7F
        bigData[bigData.count - 1] = 0x02
        let bigRef = SourceRef("mem://big.bin")
        await srcA.add(ref: bigRef, name: "big.bin", data: bigData, mime: "application/octet-stream")
        let sendBigRes = await hostA.fileTransferEngine.sendFiles(peer: idB.deviceId, sources: [bigRef])
        guard case .started = sendBigRes else {
            return XCTFail("Expected big file transfer started, got \(sendBigRes)")
        }
        let bigCommitted = await waitCommitted(recvB, "big.bin", timeoutMs: 30_000)
        XCTAssertEqual(bigCommitted?.count, bigData.count)
        XCTAssertTrue(bigCommitted == bigData)

        // 5. 会话界面读取 TaskStore 中已结束的任务（D6）
        let bothDone = await waitAllCompleted(hostB, count: 2, timeoutMs: 5_000)
        XCTAssertTrue(bothDone)
        let storedOnB = await hostB.storedTasks(peer: idA.deviceId, limit: 500)
        XCTAssertEqual(storedOnB.count, 2)
        XCTAssertTrue(storedOnB.allSatisfy { $0.state == .completed })

        // 6. B 删除与 A 的会话（D8）：信任、文字、任务全部移除，已保存的接收文件保留
        let deleted = await hostB.deleteConversation(peer: idA.deviceId)
        XCTAssertTrue(deleted)
        let trustAfter = await trustB.get(idA.deviceId)
        XCTAssertNil(trustAfter)
        let textAfter = await storeB.findText(peer: idA.deviceId, id: msgId)
        XCTAssertNil(textAfter)
        let liveAfter = await hostB.fileTransferEngine.allTasks()
        XCTAssertTrue(liveAfter.isEmpty)
        let storedAfter = await hostB.storedTasks(peer: idA.deviceId, limit: 500)
        XCTAssertTrue(storedAfter.isEmpty)
        let kept = await recvB.committedFile("photo.bin")
        XCTAssertEqual(kept, fileData)

        await hostA.stopNetworking(reason: .normal)
        await hostB.stopNetworking(reason: .normal)
    }
}
