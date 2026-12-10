import Foundation
import XCTest
@testable import LanTransferApp
import LanTransferDomain
import LanTransferEngine
import LanTransferProtocol

/// 平台存储与文件引用：SQLite 历史 / 任务存储、容器路径编码、发送暂存目录与分享交接批次标识。
final class LanTransferAppStorageTests: XCTestCase {
    // MARK: - SqliteDatabase

    func testHistoryListReturnsNewestRecordsInAscendingOrder() throws {
        let (db, dir) = try makeDatabase()
        defer { try? FileManager.default.removeItem(at: dir) }
        let peer = deviceId(1)
        for i in 1...5 {
            XCTAssertEqual(db.appendText(textRecord(peer: peer, id: UInt8(i), at: Int64(i) * 1000)), .ok)
        }

        guard case .success(let records) = db.list(limit: 3) else {
            return XCTFail("list failed")
        }
        XCTAssertEqual(records.map(\.recordedAt.utcMs), [3000, 4000, 5000])
    }

    func testHistoryListMergesTextsAndFilesByTime() throws {
        let (db, dir) = try makeDatabase()
        defer { try? FileManager.default.removeItem(at: dir) }
        let peer = deviceId(1)
        XCTAssertEqual(db.appendText(textRecord(peer: peer, id: 1, at: 1000)), .ok)
        XCTAssertEqual(db.save(task(peer: peer, id: 2, at: 2000)), .ok)
        XCTAssertEqual(db.appendText(textRecord(peer: peer, id: 3, at: 3000)), .ok)

        guard case .success(let records) = db.list(limit: 2) else {
            return XCTFail("list failed")
        }
        XCTAssertEqual(records.map(\.recordedAt.utcMs), [2000, 3000])
        guard case .file = records[0] else {
            return XCTFail("expected file record first")
        }
    }

    func testDuplicateTextDoesNotLeaveTransactionOpen() throws {
        let (db, dir) = try makeDatabase()
        defer { try? FileManager.default.removeItem(at: dir) }
        let peer = deviceId(1)
        let record = textRecord(peer: peer, id: 1, at: 1000)
        XCTAssertEqual(db.appendText(record), .ok)
        XCTAssertEqual(db.appendText(record), .duplicate)
        XCTAssertEqual(db.appendText(textRecord(peer: peer, id: 2, at: 2000)), .ok)
        XCTAssertEqual(db.save(task(peer: peer, id: 3, at: 3000)), .ok)
    }

    func testDeletePeerRecordsRemovesOnlyThatPeer() throws {
        let (db, dir) = try makeDatabase()
        defer { try? FileManager.default.removeItem(at: dir) }
        let peerA = deviceId(1)
        let peerB = deviceId(2)
        XCTAssertEqual(db.appendText(textRecord(peer: peerA, id: 1, at: 1000)), .ok)
        XCTAssertEqual(db.appendText(textRecord(peer: peerB, id: 2, at: 2000)), .ok)
        XCTAssertEqual(db.save(task(peer: peerA, id: 3, at: 3000)), .ok)
        XCTAssertEqual(db.save(task(peer: peerB, id: 4, at: 4000)), .ok)
        XCTAssertEqual(db.addPendingCancel(peer: peerA, transferId: transferId(5)), .ok)
        XCTAssertEqual(db.addPendingCancel(peer: peerB, transferId: transferId(6)), .ok)

        XCTAssertEqual(db.deletePeerRecords(peer: peerA), .ok)

        guard case .success(let records) = db.list(limit: 100) else {
            return XCTFail("list failed")
        }
        XCTAssertEqual(records.count, 2)
        XCTAssertTrue(records.allSatisfy { record in
            switch record {
            case .text(let t): return t.peer == peerB
            case .file(let f): return f.peer == peerB
            }
        })
        XCTAssertNil(db.get(transferId(3)))
        XCTAssertNotNil(db.get(transferId(4)))
        XCTAssertTrue(db.recentForPeer(peer: peerA, limit: 500).isEmpty)
        XCTAssertTrue(db.takePendingCancels(peer: peerA).isEmpty)
        XCTAssertEqual(db.takePendingCancels(peer: peerB), [transferId(6)])
    }

    func testRecentForPeerReturnsNewestTasksInAscendingOrder() throws {
        let (db, dir) = try makeDatabase()
        defer { try? FileManager.default.removeItem(at: dir) }
        let peerA = deviceId(1)
        let peerB = deviceId(2)
        XCTAssertEqual(db.save(task(peer: peerA, id: 1, at: 1000)), .ok)
        XCTAssertEqual(db.save(task(peer: peerA, id: 2, at: 2000, state: .interrupted)), .ok)
        XCTAssertEqual(db.save(task(peer: peerB, id: 3, at: 2500)), .ok)
        XCTAssertEqual(db.save(task(peer: peerA, id: 4, at: 3000)), .ok)
        XCTAssertEqual(db.save(task(peer: peerA, id: 5, at: 4000, state: .cancelled)), .ok)

        let recent = db.recentForPeer(peer: peerA, limit: 3)
        XCTAssertEqual(recent.map(\.transferId), [transferId(2), transferId(4), transferId(5)])
        XCTAssertEqual(recent.first?.files.count, 1)
    }

    func testDeleteFileRecordRemovesTaskWithLastFile() throws {
        let (db, dir) = try makeDatabase()
        defer { try? FileManager.default.removeItem(at: dir) }
        let peer = deviceId(1)
        XCTAssertEqual(db.save(task(peer: peer, id: 1, at: 1000)), .ok)

        XCTAssertEqual(db.deleteFileRecord(transferId: transferId(1), index: 0), .ok)
        XCTAssertNil(db.get(transferId(1)))
        XCTAssertEqual(db.clearAll(), .ok)
        XCTAssertEqual(db.appendText(textRecord(peer: peer, id: 2, at: 2000)), .ok)
    }

    // MARK: - ContainerPaths / OutgoingFileStaging

    func testContainerPathsRoundTripInsideContainer() {
        let url = ContainerPaths.Root.documents.url
            .appendingPathComponent("LanTransfer", isDirectory: true)
            .appendingPathComponent("a b.txt", isDirectory: false)
        let encoded = ContainerPaths.encode(url)
        XCTAssertEqual(encoded, "docs:LanTransfer/a b.txt")
        XCTAssertEqual(ContainerPaths.resolve(encoded).standardizedFileURL.path, url.standardizedFileURL.path)
    }

    func testContainerPathsRelocatesLegacyAbsolutePath() {
        let legacy = "/var/mobile/Containers/Data/Application/00000000-0000-0000-0000-000000000000/Documents/LanTransfer/old.txt"
        XCTAssertEqual(ContainerPaths.resolve(legacy).path, NSHomeDirectory() + "/Documents/LanTransfer/old.txt")
    }

    func testOutgoingStagingKeepsNameAndRemovesEntry() throws {
        let sourceDir = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString, isDirectory: true)
        try FileManager.default.createDirectory(at: sourceDir, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: sourceDir) }
        let source = sourceDir.appendingPathComponent("photo.heic", isDirectory: false)
        try Data([1, 2, 3]).write(to: source)

        let staged = try OutgoingFileStaging.stage(source, move: false)
        XCTAssertEqual(staged.lastPathComponent, "photo.heic")
        XCTAssertTrue(FileManager.default.fileExists(atPath: source.path))
        let ref = SourceRef(ContainerPaths.encode(staged))
        XCTAssertTrue(OutgoingFileStaging.owns(ref))
        XCTAssertFalse(OutgoingFileStaging.owns(SourceRef(source.path)))

        OutgoingFileStaging.remove(ref)
        XCTAssertFalse(FileManager.default.fileExists(atPath: staged.path))
        XCTAssertFalse(FileManager.default.fileExists(atPath: staged.deletingLastPathComponent().path))
    }

    func testShareBatchIdAcceptsOnlyUuid() {
        XCTAssertTrue(AppGroupConfig.isValidBatchId(UUID().uuidString))
        XCTAssertFalse(AppGroupConfig.isValidBatchId("../share-inbox"))
        XCTAssertFalse(AppGroupConfig.isValidBatchId("abc"))
        XCTAssertFalse(AppGroupConfig.isValidBatchId(""))
    }

    // MARK: - Helpers

    private func makeDatabase() throws -> (SqliteDatabase, URL) {
        let dir = FileManager.default.temporaryDirectory
            .appendingPathComponent("lt-app-tests-\(UUID().uuidString)", isDirectory: true)
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        return (SqliteDatabase(url: dir.appendingPathComponent("test.db")), dir)
    }

    private func deviceId(_ seed: UInt8) -> DeviceId {
        DeviceId(bytes: Data(repeating: seed, count: DeviceId.byteCount))!
    }

    private func transferId(_ seed: UInt8) -> TransferId {
        TransferId(bytes: Data(repeating: seed, count: TransferId.byteCount))!
    }

    private func messageId(_ seed: UInt8) -> MessageId {
        MessageId(bytes: Data(repeating: seed, count: MessageId.byteCount))!
    }

    private func textRecord(peer: DeviceId, id: UInt8, at utcMs: Int64) -> TextRecord {
        TextRecord(
            seq: 0,
            peer: peer,
            peerName: "peer",
            messageId: messageId(id),
            direction: .receive,
            textUtf8: Data("text-\(id)".utf8),
            sentAtUtcMs: utcMs,
            recordedAt: RecordTime(utcMs: utcMs, offsetMin: 0),
            status: .received
        )
    }

    private func task(peer: DeviceId, id: UInt8, at utcMs: Int64, state: TaskState = .completed) -> TransferTask {
        let tid = transferId(id)
        let file = TransferFile(
            transferId: tid,
            index: 0,
            seq: 0,
            originalName: "file-\(id).bin",
            size: 10,
            mime: SourceMeta.octetStream,
            state: state == .completed ? .completed : .waiting,
            persisted: state == .completed ? 10 : 0
        )
        return TransferTask(
            transferId: tid,
            peer: peer,
            peerName: "peer",
            direction: .receive,
            state: state,
            recordedAt: RecordTime(utcMs: utcMs, offsetMin: 0),
            updatedAtUtcMs: utcMs,
            files: [file]
        )
    }
}
