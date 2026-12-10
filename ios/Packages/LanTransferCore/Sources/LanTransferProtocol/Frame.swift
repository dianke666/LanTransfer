import Foundation

/// FrameEncoder.encode 的结果。
public enum EncodeResult: Hashable, Sendable {
    case ok(Data)
    case payloadTooLarge(Int)
}

/// Frame 编码器（规范第 8 节）。
public enum FrameEncoder: Sendable {
    public static func encode(
        _ message: ProtocolMessage,
        version: ProtocolVersion = .current,
        maxPayload: Int = ProtocolConstants.maxPayload
    ) -> EncodeResult {
        precondition(message.type.introducedIn.definedIn(version), "\(message.type) is not defined in \(version)")
        let payload = MessageCodec.encodePayload(message)
        if payload.count > maxPayload {
            return .payloadTooLarge(payload.count)
        }
        var out: [UInt8] = []
        out.reserveCapacity(ProtocolConstants.frameHeaderSize + payload.count)
        out.append(UInt8((ProtocolConstants.frameMagic >> 8) & 0xFF))
        out.append(UInt8(ProtocolConstants.frameMagic & 0xFF))
        out.append(message.type.rawValue)
        let len = UInt32(payload.count)
        out.append(UInt8((len >> 24) & 0xFF))
        out.append(UInt8((len >> 16) & 0xFF))
        out.append(UInt8((len >> 8) & 0xFF))
        out.append(UInt8(len & 0xFF))
        out.append(contentsOf: payload)
        return .ok(Data(out))
    }

    public static func encodeOrPrecondition(_ message: ProtocolMessage, version: ProtocolVersion = .current) -> Data {
        switch encode(message, version: version) {
        case .ok(let data):
            return data
        case .payloadTooLarge(let count):
            preconditionFailure("payload too large: \(count)")
        }
    }
}

/// Frame 解码错误（规范第 8 节）。
public enum DecodeError: Error, Hashable, Sendable {
    case badMagic
    case unknownType(Int)
    case payloadTooLarge(UInt32)
    case malformedPayload(type: Int, detail: String)
}

/// 一帧的帧头：消息类型与载荷长度。
public struct FrameHeader: Hashable, Sendable {
    public let type: MessageType
    public let length: UInt32

    public init(type: MessageType, length: UInt32) {
        self.type = type
        self.length = length
    }
}

/// 一次流式输入解码得到的完整消息批次及可选错误。
/// rejected 是被帧头检查拒绝的那一帧的帧头（其载荷没有缓存）；拒绝之前的消息照常给出。
public struct DecodeBatch: Hashable, Sendable {
    public let messages: [ProtocolMessage]
    public let error: DecodeError?
    public let rejected: FrameHeader?

    public init(messages: [ProtocolMessage], error: DecodeError?, rejected: FrameHeader? = nil) {
        self.messages = messages
        self.error = error
        self.rejected = rejected
    }
}

/// 流式 Frame 解码器（帧头到齐即检查；出错或关闭后不再接受输入；内存有界）。
/// 带 gate 的 feed 在每一帧缓存载荷之前先经 gate 检查；被拒绝后与出错一样不再接受输入。
public final class FrameDecoder: @unchecked Sendable {
    private let lock = NSLock()
    private let version: ProtocolVersion
    private let maxPayload: Int
    private var header = [UInt8](repeating: 0, count: ProtocolConstants.frameHeaderSize)
    private var headerFill: Int = 0
    private var currentType: MessageType = .heartbeat
    private var currentLength: UInt32 = 0
    private var payload: [UInt8]?
    private var payloadFill: Int = 0
    private var failedError: DecodeError?
    private var rejectedHeader: FrameHeader?
    private var closed: Bool = false

    public init(version: ProtocolVersion = .current, maxPayload: Int = ProtocolConstants.maxPayload) {
        self.version = version
        self.maxPayload = maxPayload
    }

    public var error: DecodeError? {
        lock.withLock { failedError }
    }

    public var isClosed: Bool {
        lock.withLock { closed }
    }

    /// 被 gate 拒绝的帧头；未拒绝时为 nil。
    public var rejected: FrameHeader? {
        lock.withLock { rejectedHeader }
    }

    public var bufferedBytes: Int {
        lock.withLock { headerFill + payloadFill }
    }

    public func feed(_ data: Data) -> DecodeBatch {
        feed([UInt8](data))
    }

    public func feed(_ bytes: [UInt8]) -> DecodeBatch {
        feed(bytes) { _, _ in true }
    }

    /// 带帧头检查的输入：gate 在收齐帧头、magic / type / length 检查通过之后，分配载荷缓冲之前调用，
    /// 第二个参数是本次输入中排在这一帧之前、尚未交给调用方的消息。gate 返回 false 时拒绝这一帧，解码器随即停止。
    /// gate 在本方法返回之前同步调用，不会被保存。
    public func feed(_ bytes: [UInt8], gate: (FrameHeader, [ProtocolMessage]) -> Bool) -> DecodeBatch {
        lock.withLock {
            if failedError != nil || rejectedHeader != nil || closed {
                return DecodeBatch(messages: [], error: nil)
            }

            var output: [ProtocolMessage] = []
            var i = 0
            let total = bytes.count

            while true {
                if payload == nil {
                    if i == total { break }
                    let take = min(ProtocolConstants.frameHeaderSize - headerFill, total - i)
                    for k in 0..<take {
                        header[headerFill + k] = bytes[i + k]
                    }
                    headerFill += take
                    i += take
                    if headerFill < ProtocolConstants.frameHeaderSize { break }

                    if let failure = startFrame() {
                        return fail(&output, failure)
                    }
                    let frameHeader = FrameHeader(type: currentType, length: currentLength)
                    if !gate(frameHeader, output) {
                        rejectedHeader = frameHeader
                        reset()
                        return DecodeBatch(messages: output, error: nil, rejected: frameHeader)
                    }
                    payload = [UInt8](repeating: 0, count: Int(currentLength))
                    payloadFill = 0
                }

                if payload != nil {
                    let needed = payload!.count - payloadFill
                    if needed > 0 {
                        if i == total { break }
                        let take = min(needed, total - i)
                        for k in 0..<take {
                            payload![payloadFill + k] = bytes[i + k]
                        }
                        payloadFill += take
                        i += take
                        if payloadFill < payload!.count { break }
                    }
                } else {
                    break
                }

                do {
                    let msg = try MessageCodec.decodePayload(type: currentType, bytes: payload!, version: version)
                    output.append(msg)
                    reset()
                } catch let e as MalformedError {
                    return fail(&output, .malformedPayload(type: Int(currentType.rawValue), detail: e.detail))
                } catch {
                    return fail(&output, .malformedPayload(type: Int(currentType.rawValue), detail: "\(error)"))
                }
            }

            return DecodeBatch(messages: output, error: nil)
        }
    }

    public func close() {
        lock.withLock {
            reset()
            closed = true
        }
    }

    private func startFrame() -> DecodeError? {
        let magic = (UInt16(header[0]) << 8) | UInt16(header[1])
        if magic != ProtocolConstants.frameMagic {
            return .badMagic
        }
        let code = header[2]
        guard let msgType = MessageType.decode(code: code, in: version) else {
            return .unknownType(Int(code))
        }
        let len = (UInt32(header[3]) << 24)
            | (UInt32(header[4]) << 16)
            | (UInt32(header[5]) << 8)
            | UInt32(header[6])
        if UInt64(len) > UInt64(maxPayload) {
            return .payloadTooLarge(len)
        }
        currentType = msgType
        currentLength = len
        return nil
    }

    private func fail(_ output: inout [ProtocolMessage], _ err: DecodeError) -> DecodeBatch {
        failedError = err
        reset()
        return DecodeBatch(messages: output, error: err)
    }

    private func reset() {
        headerFill = 0
        currentLength = 0
        payload = nil
        payloadFill = 0
    }
}
