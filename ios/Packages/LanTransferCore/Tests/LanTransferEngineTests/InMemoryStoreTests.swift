import Foundation
import XCTest
import LanTransferDomain
import LanTransferEngine
import LanTransferProtocol
import LanTransferTesting

/// 内存测试存储与生产存储语义一致：list 返回最新的 limit 条（升序，D5），recentForPeer 与 deletePeerRecords（D6、D8）。
final class InMemoryStoreTests: XCTestCase {
    private let peerA = DeviceId(bytes: Data(repeating: 0xA1, count: 16))!
    private let peerB = DeviceId(bytes: Data(repeating: 0xB2, count: 16))!

    private func text(_ idByte: UInt8, peer: DeviceId, at utcMs: Int64) -> TextRecord {
        TextRecord(
            seq: 0,
            peer: peer,
            peerName: "peer",
            messageId: MessageId(bytes: Data(repeating: idByte, count: 16))!,
            direction: .receive,
            textUtf8: Data("t\(idByte)".utf8),
            sentAtUtcMs: utcMs,
            recordedAt: RecordTime(utcMs: utcMs, offsetMin: 0),
            status: .received
        )
    }

    private func task(_ idByte: UInt8, peer: DeviceId, at utcMs: Int64, state: TaskState) -> TransferTask {
        let tid = TransferId(bytes: Data(repeating: idByte, count: 16))!
        return TransferTask(
            transferId: tid,
            peer: peer,
            peerName: "peer",
            direction: .send,
            state: state,
            recordedAt: RecordTime(utcMs: utcMs, offsetMin: 0),
            updatedAtUtcMs: utcMs,
            files: [
                TransferFile(transferId: tid, index: 0, seq: 0, originalName: "f\(idByte)", size: 1, mime: "application/octet-stream", state: .completed, persisted: 1)
            ]
        )
    }

    func testListReturnsNewestRecordsInAscendingOrder() async throws {
        let store = InMemoryHistoryAndTaskStore()
        for i in 1...5 {
            _ = await store.appendText(text(UInt8(i), peer: peerA, at: Int64(i) * 1_000))
        }
        let result = await store.list(limit: 3)
        let records = try result.get()
        XCTAssertEqual(records.map(\.recordedAt.utcMs), [3_000, 4_000, 5_000])
    }

    func testRecentForPeerAndDeletePeerRecords() async {
        let store = InMemoryHistoryAndTaskStore()
        _ = await store.save(task(1, peer: peerA, at: 1_000, state: .completed))
        _ = await store.save(task(2, peer: peerA, at: 3_000, state: .cancelled))
        _ = await store.save(task(3, peer: peerA, at: 2_000, state: .interrupted))
        _ = await store.save(task(4, peer: peerB, at: 4_000, state: .completed))
        _ = await store.appendText(text(9, peer: peerA, at: 500))
        _ = await store.appendText(text(8, peer: peerB, at: 600))
        _ = await store.addPendingCancel(peer: peerA, transferId: TransferId(bytes: Data(repeating: 3, count: 16))!)

        let recent = await store.recentForPeer(peer: peerA, limit: 2)
        XCTAssertEqual(recent.map(\.recordedAt.utcMs), [2_000, 3_000])
        let all = await store.recentForPeer(peer: peerA, limit: 500)
        XCTAssertEqual(all.count, 3)

        let res = await store.deletePeerRecords(peer: peerA)
        XCTAssertEqual(res, .ok)
        let afterA = await store.recentForPeer(peer: peerA, limit: 500)
        XCTAssertTrue(afterA.isEmpty)
        let textA = await store.findText(peer: peerA, id: MessageId(bytes: Data(repeating: 9, count: 16))!)
        XCTAssertNil(textA)
        let cancels = await store.takePendingCancels(peer: peerA)
        XCTAssertTrue(cancels.isEmpty)
        // 其他对端的记录保留
        let afterB = await store.recentForPeer(peer: peerB, limit: 500)
        XCTAssertEqual(afterB.count, 1)
        let textB = await store.findText(peer: peerB, id: MessageId(bytes: Data(repeating: 8, count: 16))!)
        XCTAssertNotNil(textB)
    }
}
