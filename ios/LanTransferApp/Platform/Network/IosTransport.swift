import Darwin
import Foundation
import LanTransferDomain
import LanTransferEngine
import LanTransferProtocol
import Network

/// iOS 零外网原生传输层：TCP 基于 `Network.framework`（显式禁用蜂窝 + 绑定本机私有接口 IP）；UDP 发现基于 POSIX BSD Socket（无组播权限时优雅降级）。
public final class IosTransport: Transport, @unchecked Sendable {
    private let queue = DispatchQueue(label: "com.lantransfer.transport", qos: .userInitiated, attributes: .concurrent)

    public init() {}

    public func connect(via: LocalInterface, ip: Ipv4, port: Int, timeoutSeconds: TimeInterval) async -> ConnectResult {
        guard let nwPort = NWEndpoint.Port(rawValue: UInt16(port)),
              let remoteIp = IPv4Address(ip.description),
              let localIp = IPv4Address(via.address.description) else {
            return .unreachable
        }

        let tcpOptions = NWProtocolTCP.Options()
        tcpOptions.noDelay = true
        tcpOptions.connectionTimeout = max(1, Int(ceil(timeoutSeconds)))

        let params = NWParameters(tls: nil, tcp: tcpOptions)
        params.prohibitedInterfaceTypes = [.cellular]
        params.requiredLocalEndpoint = .hostPort(host: .ipv4(localIp), port: .any)
        params.allowLocalEndpointReuse = true

        let connBox = UncheckedBox(NWConnection(host: .ipv4(remoteIp), port: nwPort, using: params))
        let stateBox = ConnectStateBox()

        return await withCheckedContinuation { continuation in
            self.queue.asyncAfter(deadline: .now() + timeoutSeconds) {
                if stateBox.finish() {
                    connBox.value.cancel()
                    continuation.resume(returning: .timeout)
                }
            }

            connBox.value.stateUpdateHandler = { state in
                switch state {
                case .ready:
                    if stateBox.finish() {
                        let localAddr = Self.extractLocalAddr(connBox.value, fallback: via.address)
                        let remoteAddr = SocketAddr(ip: ip, port: port)
                        continuation.resume(returning: .ok(NwTcpConn(connection: connBox.value, local: localAddr, remote: remoteAddr)))
                    }
                case .failed(let error):
                    if stateBox.finish() {
                        connBox.value.cancel()
                        continuation.resume(returning: Self.mapConnectError(error))
                    }
                case .waiting(let error):
                    if case .posix(let code) = error, code == .ECONNREFUSED {
                        if stateBox.finish() {
                            connBox.value.cancel()
                            continuation.resume(returning: .refused)
                        }
                    }
                case .cancelled:
                    if stateBox.finish() {
                        continuation.resume(returning: .unreachable)
                    }
                default:
                    break
                }
            }
            connBox.value.start(queue: self.queue)
        }
    }

    public func listen(candidatePorts: [Int]) async -> (any TcpListener)? {
        for candidate in candidatePorts {
            let tcpOptions = NWProtocolTCP.Options()
            tcpOptions.noDelay = true
            let params = NWParameters(tls: nil, tcp: tcpOptions)
            params.prohibitedInterfaceTypes = [.cellular]
            params.allowLocalEndpointReuse = true

            do {
                let listener: NWListener
                if candidate == 0 {
                    listener = try NWListener(using: params)
                } else if let nwPort = NWEndpoint.Port(rawValue: UInt16(candidate)) {
                    listener = try NWListener(using: params, on: nwPort)
                } else {
                    continue
                }
                switch await NwTcpListener.start(listenerBox: UncheckedBox(listener), queue: queue) {
                case .ready(let started):
                    return started
                case .timedOut:
                    // 监听器一直停在 waiting：网络尚未就绪，不是端口被占用，换端口也一样；不再尝试后面的候选端口，
                    // 由 EngineHost 按退避重试（IA-R5：否则 12 个候选端口最多要等 60 s）
                    return nil
                case .failed:
                    continue
                }
            } catch {
                continue
            }
        }
        return nil
    }

    public func openUdp(port: Int, multicastGroup: Ipv4, interfaces: [LocalInterface]) async -> UdpOpenResult {
        BsdUdpEndpoint.open(port: port, multicastGroup: multicastGroup, interfaces: interfaces)
    }

    private static func extractLocalAddr(_ conn: NWConnection, fallback: Ipv4) -> SocketAddr {
        if let local = conn.currentPath?.localEndpoint,
           case .hostPort(let host, let port) = local,
           case .ipv4(let v4) = host {
            let bytes = [UInt8](v4.rawValue)
            if bytes.count == 4 {
                return SocketAddr(ip: Ipv4(bytes[0], bytes[1], bytes[2], bytes[3]), port: Int(port.rawValue))
            }
        }
        return SocketAddr(ip: fallback, port: 0)
    }

    private static func mapConnectError(_ error: NWError) -> ConnectResult {
        if case .posix(let code) = error {
            switch code {
            case .ECONNREFUSED: return .refused
            case .EADDRNOTAVAIL, .EPERM, .EACCES: return .bindFailed(vpnSuspected: true)
            case .ETIMEDOUT: return .timeout
            default: return .unreachable
            }
        }
        return .unreachable
    }
}

private struct UncheckedBox<T>: @unchecked Sendable {
    let value: T
    init(_ value: T) { self.value = value }
}

private final class ConnectStateBox: @unchecked Sendable {
    private let lock = NSLock()
    private var done = false
    func finish() -> Bool {
        lock.withLock {
            if done { return false }
            done = true
            return true
        }
    }
}

/// NWConnection 封装为引擎 `TcpConn` 端口。
private final class NwTcpConn: TcpConn, @unchecked Sendable {
    let local: SocketAddr
    let remote: SocketAddr
    private let connection: NWConnection

    init(connection: NWConnection, local: SocketAddr, remote: SocketAddr) {
        self.connection = connection
        self.local = local
        self.remote = remote
    }

    init(inboundConnection: NWConnection, listenPort: Int) {
        self.connection = inboundConnection
        self.local = SocketAddr(ip: Ipv4(0, 0, 0, 0), port: listenPort)
        if case .hostPort(let host, let port) = inboundConnection.endpoint,
           case .ipv4(let v4) = host {
            let bytes = [UInt8](v4.rawValue)
            if bytes.count == 4 {
                self.remote = SocketAddr(ip: Ipv4(bytes[0], bytes[1], bytes[2], bytes[3]), port: Int(port.rawValue))
                return
            }
        }
        self.remote = SocketAddr(ip: Ipv4(0, 0, 0, 0), port: 0)
    }

    func read(maxBytes: Int) async -> Data? {
        await withCheckedContinuation { continuation in
            self.connection.receive(minimumIncompleteLength: 1, maximumLength: maxBytes) { content, _, isComplete, error in
                if let data = content, !data.isEmpty {
                    continuation.resume(returning: data)
                } else if isComplete || error != nil {
                    continuation.resume(returning: nil)
                } else {
                    continuation.resume(returning: nil)
                }
            }
        }
    }

    func write(_ data: Data) async -> Bool {
        if data.isEmpty { return true }
        return await withCheckedContinuation { continuation in
            self.connection.send(content: data, completion: .contentProcessed { error in
                continuation.resume(returning: error == nil)
            })
        }
    }

    func close() async {
        cancelNow()
    }

    /// 同步取消连接（也用于丢弃尚未交给引擎的入站连接）。
    func cancelNow() {
        connection.cancel()
    }
}

/// NWListener 封装为引擎 `TcpListener` 端口（使用 `NSLock` 避免非 `Sendable` `NWListener` 跨越 actor 隔离域）。
/// 监听器就绪后失败或被系统取消（例如应用挂起期间套接字被回收）时视为监听结束：`accept()` 返回 nil，尚未取走的入站连接一并取消。
private final class NwTcpListener: TcpListener, @unchecked Sendable {
    private static let readyTimeoutSeconds: Double = 5

    private let lock = NSLock()
    private let listener: NWListener
    private let queue: DispatchQueue
    private var boundPort: Int = 0
    private var incoming: [NwTcpConn] = []
    private var waiter: CheckedContinuation<(any TcpConn)?, Never>?
    private var closed = false

    var port: Int {
        lock.withLock { boundPort }
    }

    private init(listener: NWListener, queue: DispatchQueue) {
        self.listener = listener
        self.queue = queue
    }

    /// start 的结果：timedOut 表示在 readyTimeoutSeconds 内一直没有进入 ready（通常是网络尚未就绪）。
    enum StartOutcome {
        case ready(NwTcpListener)
        case failed
        case timedOut
    }

    /// 等待监听器就绪的结果（在网络回调队列与等待方之间传递）。
    private enum ReadyState: Sendable {
        case ready(Int?)
        case failed
        case timedOut
    }

    static func start(listenerBox: UncheckedBox<NWListener>, queue: DispatchQueue) async -> StartOutcome {
        let wrapper = NwTcpListener(listener: listenerBox.value, queue: queue)
        // NWListener 要求在 start 之前设置 newConnectionHandler
        wrapper.attachAcceptHandler()
        let stateBox = ConnectStateBox()
        let readyTimeout = Self.readyTimeoutSeconds
        let readyState: ReadyState = await withCheckedContinuation { continuation in
            listenerBox.value.stateUpdateHandler = { [weak wrapper] state in
                switch state {
                case .ready:
                    if stateBox.finish() {
                        let bound = listenerBox.value.port.map { Int($0.rawValue) }
                        wrapper?.setBoundPort(bound ?? 0)
                        continuation.resume(returning: .ready(bound))
                    }
                case .failed, .cancelled:
                    if stateBox.finish() {
                        listenerBox.value.cancel()
                        continuation.resume(returning: .failed)
                    } else {
                        wrapper?.handleListenerEnded()
                    }
                default:
                    break
                }
            }
            // 无可用网络时监听器可能一直停在 waiting，超时按启动失败处理
            queue.asyncAfter(deadline: .now() + readyTimeout) {
                if stateBox.finish() {
                    listenerBox.value.cancel()
                    continuation.resume(returning: .timedOut)
                }
            }
            listenerBox.value.start(queue: queue)
        }
        switch readyState {
        case .ready(let port?) where port > 0:
            return .ready(wrapper)
        case .timedOut:
            wrapper.handleListenerEnded()
            return .timedOut
        default:
            wrapper.handleListenerEnded()
            return .failed
        }
    }

    private func setBoundPort(_ value: Int) {
        lock.withLock { boundPort = value }
    }

    private func attachAcceptHandler() {
        let q = self.queue
        listener.newConnectionHandler = { [weak self] nwConn in
            guard let wrapper = self else {
                nwConn.cancel()
                return
            }
            nwConn.start(queue: q)
            let tcp = NwTcpConn(inboundConnection: nwConn, listenPort: wrapper.port)
            wrapper.enqueue(tcp)
        }
    }

    private func enqueue(_ conn: NwTcpConn) {
        enum Action {
            case resume(CheckedContinuation<(any TcpConn)?, Never>)
            case buffered
            case reject
        }
        let action: Action = lock.withLock {
            guard !closed else { return .reject }
            if let w = waiter {
                waiter = nil
                return .resume(w)
            }
            incoming.append(conn)
            return .buffered
        }
        switch action {
        case .resume(let w):
            w.resume(returning: conn)
        case .buffered:
            break
        case .reject:
            conn.cancelNow()
        }
    }

    func accept() async -> (any TcpConn)? {
        await withCheckedContinuation { cont in
            enum Immediate {
                case conn(NwTcpConn)
                case eof
                case wait
            }
            let result: Immediate = lock.withLock {
                if !incoming.isEmpty {
                    return .conn(incoming.removeFirst())
                }
                if closed {
                    return .eof
                }
                waiter = cont
                return .wait
            }
            switch result {
            case .conn(let c): cont.resume(returning: c)
            case .eof: cont.resume(returning: nil)
            case .wait: break
            }
        }
    }

    func close() async {
        handleListenerEnded()
    }

    /// 监听结束（主动关闭、就绪后失败或被取消、启动失败）：唤醒等待中的 accept 并取消尚未取走的入站连接；可重复调用。
    private func handleListenerEnded() {
        let pending: (waiter: CheckedContinuation<(any TcpConn)?, Never>?, conns: [NwTcpConn]) = lock.withLock {
            closed = true
            let w = waiter
            waiter = nil
            let conns = incoming
            incoming.removeAll()
            return (waiter: w, conns: conns)
        }
        listener.cancel()
        for conn in pending.conns {
            conn.cancelNow()
        }
        pending.waiter?.resume(returning: nil)
    }
}

/// POSIX BSD UDP 组播 + 定向广播端点（无组播权限或本地网络被拒时返回 `.failed` 以触发优雅降级）。
private final class BsdUdpEndpoint: UdpEndpoint, @unchecked Sendable {
    private let lock = NSLock()
    private var fd: Int32
    private var closed = false
    private let recvQueue = DispatchQueue(label: "com.lantransfer.udp.rx", qos: .utility)

    private init(fd: Int32) {
        self.fd = fd
    }

    static func open(port: Int, multicastGroup: Ipv4, interfaces: [LocalInterface]) -> UdpOpenResult {
        let sock = Darwin.socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP)
        guard sock >= 0 else {
            return .failed(reason: "UDP socket failed: errno=\(errno)")
        }

        var yes: Int32 = 1
        _ = setsockopt(sock, SOL_SOCKET, SO_REUSEADDR, &yes, socklen_t(MemoryLayout<Int32>.size))
        _ = setsockopt(sock, SOL_SOCKET, SO_REUSEPORT, &yes, socklen_t(MemoryLayout<Int32>.size))
        _ = setsockopt(sock, SOL_SOCKET, SO_BROADCAST, &yes, socklen_t(MemoryLayout<Int32>.size))

        var addr = sockaddr_in()
        addr.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
        addr.sin_family = sa_family_t(AF_INET)
        addr.sin_port = UInt16(port).bigEndian
        addr.sin_addr = in_addr(s_addr: INADDR_ANY)

        let bindRes = withUnsafePointer(to: &addr) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                Darwin.bind(sock, $0, socklen_t(MemoryLayout<sockaddr_in>.size))
            }
        }
        guard bindRes == 0 else {
            let err = errno
            Darwin.close(sock)
            return .failed(reason: "UDP bind failed: errno=\(err)")
        }

        // 尝试在各私有接口加入 239.255.42.58 组播组
        var joinedAny = false
        for iface in interfaces {
            var mreq = ip_mreq(
                imr_multiaddr: in_addr(s_addr: multicastGroup.rawValue.bigEndian),
                imr_interface: in_addr(s_addr: iface.address.rawValue.bigEndian)
            )
            if setsockopt(sock, IPPROTO_IP, IP_ADD_MEMBERSHIP, &mreq, socklen_t(MemoryLayout<ip_mreq>.size)) == 0 {
                joinedAny = true
            }
        }
        if !joinedAny && !interfaces.isEmpty {
            // 未获批组播权限或本地网络拒绝，安全降级（仍支持扫码与手动连接）
            Darwin.close(sock)
            return .failed(reason: "Multicast membership unavailable")
        }
        // 未获组播权限（默认签名配置）或本地网络被拒时加入组播仍可能成功，但发往组播 / 广播地址的 sendto 全部失败：
        // 先探测一次，全部失败则如实报告发现不可用，而不是显示“运行中”却收发不到任何公告
        if !interfaces.isEmpty && !probeSendable(sock: sock, multicastGroup: multicastGroup, interfaces: interfaces) {
            Darwin.close(sock)
            return .failed(reason: "Multicast and broadcast send unavailable")
        }

        // 设置接收超时 1s 以便 close 时迅速退出
        var tv = timeval(tv_sec: 1, tv_usec: 0)
        _ = setsockopt(sock, SOL_SOCKET, SO_RCVTIMEO, &tv, socklen_t(MemoryLayout<timeval>.size))

        return .ok(BsdUdpEndpoint(fd: sock))
    }

    /// 经各接口向组播组与定向广播地址的 discard 端口（9）各发 1 字节探测包，任一发送成功即视为可用（不会进入其他设备的发现端口）。
    private static func probeSendable(sock: Int32, multicastGroup: Ipv4, interfaces: [LocalInterface]) -> Bool {
        let probe: [UInt8] = [0]
        for iface in interfaces {
            var ifAddr = in_addr(s_addr: iface.address.rawValue.bigEndian)
            _ = setsockopt(sock, IPPROTO_IP, IP_MULTICAST_IF, &ifAddr, socklen_t(MemoryLayout<in_addr>.size))
            for dst in [multicastGroup, iface.broadcast] {
                var dstAddr = sockaddr_in()
                dstAddr.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
                dstAddr.sin_family = sa_family_t(AF_INET)
                dstAddr.sin_port = UInt16(9).bigEndian
                dstAddr.sin_addr = in_addr(s_addr: dst.rawValue.bigEndian)
                let sent = withUnsafePointer(to: &dstAddr) {
                    $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                        Darwin.sendto(sock, probe, probe.count, 0, $0, socklen_t(MemoryLayout<sockaddr_in>.size))
                    }
                }
                if sent == probe.count {
                    return true
                }
            }
        }
        return false
    }

    func receive() async -> Datagram? {
        await withCheckedContinuation { continuation in
            recvQueue.async {
                var buf = [UInt8](repeating: 0, count: 2048)
                while true {
                    let currentFd = self.lock.withLock { self.closed ? Int32(-1) : self.fd }
                    if currentFd < 0 {
                        continuation.resume(returning: nil)
                        return
                    }
                    var srcAddr = sockaddr_in()
                    var srcLen = socklen_t(MemoryLayout<sockaddr_in>.size)
                    let n = withUnsafeMutablePointer(to: &srcAddr) {
                        $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                            Darwin.recvfrom(currentFd, &buf, buf.count, 0, $0, &srcLen)
                        }
                    }
                    if n > 0 {
                        let ip = Ipv4(rawValue: UInt32(bigEndian: srcAddr.sin_addr.s_addr))
                        let port = Int(UInt16(bigEndian: srcAddr.sin_port))
                        continuation.resume(returning: Datagram(data: Data(buf[0..<n]), src: ip, srcPort: port, via: nil))
                        return
                    }
                    let err = errno
                    if err == EAGAIN || err == EWOULDBLOCK || err == EINTR {
                        continue
                    }
                    continuation.resume(returning: nil)
                    return
                }
            }
        }
    }

    func send(via: LocalInterface, dst: Ipv4, port: Int, data: Data) async -> Bool {
        lock.withLock {
            guard !closed, fd >= 0 else { return false }
            var ifAddr = in_addr(s_addr: via.address.rawValue.bigEndian)
            _ = setsockopt(fd, IPPROTO_IP, IP_MULTICAST_IF, &ifAddr, socklen_t(MemoryLayout<in_addr>.size))

            var dstAddr = sockaddr_in()
            dstAddr.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
            dstAddr.sin_family = sa_family_t(AF_INET)
            dstAddr.sin_port = UInt16(port).bigEndian
            dstAddr.sin_addr = in_addr(s_addr: dst.rawValue.bigEndian)

            let sent = data.withUnsafeBytes { rawBuf -> Int in
                guard let base = rawBuf.baseAddress else { return -1 }
                return withUnsafePointer(to: &dstAddr) {
                    $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                        Darwin.sendto(fd, base, data.count, 0, $0, socklen_t(MemoryLayout<sockaddr_in>.size))
                    }
                }
            }
            return sent == data.count
        }
    }

    func close() async {
        lock.withLock {
            if !closed && fd >= 0 {
                closed = true
                Darwin.shutdown(fd, SHUT_RDWR)
                Darwin.close(fd)
                fd = -1
            }
        }
    }
}
