import Foundation
import XCTest
@testable import LanTransferProtocol

/// TLV 解码的存储与列表上限（D2）：字段表与实际字段数成正比，List 元素数超过协议上限时按 MalformedPayload 拒绝。
final class TlvBoundsTests: XCTestCase {
    private func offer(fileCount: Int) -> ProtocolMessage {
        let tid = TransferId(bytes: Data(repeating: 0x5A, count: 16))!
        let files = Array(repeating: FileEntry(name: "f", size: 1, mime: "application/octet-stream"), count: fileCount)
        return .fileOffer(transferId: tid, files: files)
    }

    func testStructLookupSkipsUnknownTagsAndReportsMissing() throws {
        let raw: [UInt8] = [1, 2, 3]
        var w = TlvWriter()
        w.u8(1, 7)
        w.bytes(200, raw)
        w.u64(255, 9)
        let s = try TlvStruct(bytes: w.toBytes())
        XCTAssertTrue(s.has(1))
        XCTAssertFalse(s.has(2))
        XCTAssertTrue(s.has(255))
        XCTAssertEqual(try s.u8(1, "a"), 7)
        XCTAssertEqual(s.length(of: 200), 3)
        XCTAssertEqual(s.length(of: 3), 0)
        XCTAssertEqual(try s.u64(255, "c"), 9)
        XCTAssertThrowsError(try s.u8(2, "missing"))
        XCTAssertThrowsError(try s.u16(1, "wrong size"))
    }

    func testStructRejectsNonIncreasingTagsAndOverrun() {
        // tag 2 之后又出现 tag 1
        let swapped: [UInt8] = [2, 0, 0, 0, 1, 0xAA, 1, 0, 0, 0, 1, 0xBB]
        XCTAssertThrowsError(try TlvStruct(bytes: swapped))
        // 字段长度超出缓冲区
        let overrun: [UInt8] = [1, 0, 0, 0, 5, 0xAA]
        XCTAssertThrowsError(try TlvStruct(bytes: overrun))
        // 字段头被截断
        let truncated: [UInt8] = [1, 0, 0]
        XCTAssertThrowsError(try TlvStruct(bytes: truncated))
    }

    func testFileOfferAtLimitDecodes() {
        let message = offer(fileCount: ProtocolConstants.maxFilesPerOffer)
        let batch = FrameDecoder().feed(FrameEncoder.encodeOrPrecondition(message))
        XCTAssertNil(batch.error)
        XCTAssertEqual(batch.messages, [message])
    }

    func testFileOfferAboveLimitIsMalformed() {
        let frame = FrameEncoder.encodeOrPrecondition(offer(fileCount: ProtocolConstants.maxFilesPerOffer + 1))
        let batch = FrameDecoder().feed(frame)
        XCTAssertTrue(batch.messages.isEmpty)
        guard case .malformedPayload? = batch.error else {
            return XCTFail("expected MALFORMED_PAYLOAD, got \(String(describing: batch.error))")
        }
    }

    func testResumeStateAboveLimitIsMalformed() {
        let tid = TransferId(bytes: Data(repeating: 0x33, count: 16))!
        let states = (0...ProtocolConstants.maxFilesPerOffer).map {
            ResumeFileState(fileIndex: UInt32($0), state: .none, persisted: 0)
        }
        let batch = FrameDecoder().feed(FrameEncoder.encodeOrPrecondition(.resumeState(transferId: tid, files: states)))
        XCTAssertTrue(batch.messages.isEmpty)
        guard case .malformedPayload? = batch.error else {
            return XCTFail("expected MALFORMED_PAYLOAD, got \(String(describing: batch.error))")
        }
    }
}
