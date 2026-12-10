import Foundation
import XCTest
@testable import LanTransferProtocol

/// 帧头检查（R1）：被拒绝的帧不缓存载荷，之前的消息照常交付，之后不再接受输入。
final class FrameGateTests: XCTestCase {
    func testGateRejectsAtHeaderWithoutBufferingPayload() {
        let decoder = FrameDecoder()
        let heartbeat = [UInt8](FrameEncoder.encodeOrPrecondition(.heartbeat))
        let chunkHeader: [UInt8] = [0x4C, 0x54, MessageType.fileChunk.rawValue, 0x00, 0x10, 0x00, 0x00]
        var seenTypes: [MessageType] = []
        var decodedBeforeChunk: [ProtocolMessage] = []
        let batch = decoder.feed(heartbeat + chunkHeader) { header, decoded in
            seenTypes.append(header.type)
            if header.type == .fileChunk {
                decodedBeforeChunk = decoded
                return false
            }
            return true
        }
        XCTAssertEqual(batch.messages, [.heartbeat])
        XCTAssertNil(batch.error)
        XCTAssertEqual(batch.rejected, FrameHeader(type: .fileChunk, length: 0x10_0000))
        XCTAssertEqual(decoder.rejected, FrameHeader(type: .fileChunk, length: 0x10_0000))
        XCTAssertEqual(decoder.bufferedBytes, 0)
        XCTAssertEqual(seenTypes, [.heartbeat, .fileChunk])
        // 本次输入中排在前面、尚未交出的消息
        XCTAssertEqual(decodedBeforeChunk, [.heartbeat])
        let after = decoder.feed(heartbeat)
        XCTAssertTrue(after.messages.isEmpty)
        XCTAssertNil(after.rejected)
    }

    func testAdmittingGateChangesNothingAndHeaderErrorsComeFirst() {
        let first = [UInt8](FrameEncoder.encodeOrPrecondition(.heartbeat))
        let second = [UInt8](FrameEncoder.encodeOrPrecondition(.sessionResult(result: .accepted)))
        let batch = FrameDecoder().feed(first + second) { _, _ in true }
        XCTAssertEqual(batch.messages, [.heartbeat, .sessionResult(result: .accepted)])
        XCTAssertNil(batch.rejected)

        let strict = FrameDecoder()
        let tooLarge: [UInt8] = [0x4C, 0x54, 0x03, 0x00, 0x20, 0x00, 0x01]
        let failed = strict.feed(tooLarge) { _, _ in false }
        XCTAssertEqual(failed.error, .payloadTooLarge(0x20_0001))
        XCTAssertNil(strict.rejected)
    }
}
