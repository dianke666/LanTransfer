package com.lantransfer.peercli

import com.lantransfer.domain.AddressRules
import com.lantransfer.domain.IfaceKind
import com.lantransfer.domain.Ipv4
import com.lantransfer.domain.LocalInterface
import com.lantransfer.engine.ports.ConnectResult
import com.lantransfer.engine.ports.Datagram
import com.lantransfer.engine.ports.NetworkMonitor
import com.lantransfer.engine.ports.SocketAddr
import com.lantransfer.engine.ports.TcpConn
import com.lantransfer.engine.ports.TcpListener
import com.lantransfer.engine.ports.Transport
import com.lantransfer.engine.ports.UdpEndpoint
import com.lantransfer.engine.ports.UdpOpenResult
import com.lantransfer.protocol.Bytes
import com.lantransfer.protocol.ProtocolConstants
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.withContext
import java.io.IOException
import java.net.ConnectException
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.Inet4Address
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.ServerSocket
import java.net.Socket
import java.net.SocketTimeoutException
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicLong

// 地址映射传输（interop-tests/README.md）：同一台电脑上的两个对端各自报告一个虚拟局域网接口 192.168.77.N/24，
// 实际套接字使用回环地址 127.0.77.N。出站连接绑定本机的回环地址后连接对方的回环地址，入站连接的本地 / 来源地址
// 映射回虚拟地址，因此引擎的 AddressRules 与 LocalNetworkGuard 按生产规则检查（私有地址、同一子网、非本机）。
// 发现（UDP）同样映射：广播 / 组播改为发给其他各端的单播（见 MappedUdpEndpoint）。

/** 虚拟地址 192.168.77.N 与回环地址 127.0.77.N 的一一映射。 */
internal object AddressMap {
    private const val VIRTUAL_NET = (192 shl 24) or (168 shl 16) or (77 shl 8)
    private const val LOOPBACK_NET = (127 shl 24) or (77 shl 8)
    const val PREFIX_LENGTH = 24

    /** 广播 / 组播映射为单播时的对端范围：127.0.77.1–MAX_PEERS。 */
    const val MAX_PEERS = 8

    /**
     * UDP 端口的映射：协议端口 + 1000（发现端口 42581 → 43581）。本机运行着正式客户端时，它独占 0.0.0.0:42581，
     * 测试对端无法绑定同一端口，也不应与它互相收发公告。
     */
    fun udpPort(port: Int): Int = port + 1000

    fun isVirtual(ip: Ipv4): Boolean = (ip.bits and -0x100) == VIRTUAL_NET && (ip.bits and 0xFF) in 1..254

    /** 除 [self] 以外各端的回环地址。 */
    fun others(self: Ipv4): List<InetAddress> =
        (1..MAX_PEERS).filter { it != (self.bits and 0xFF) }.map { InetAddress.getByAddress(byteArrayOf(127, 0, 77, it.toByte())) }

    fun toLoopback(ip: Ipv4): InetAddress? =
        if (isVirtual(ip)) InetAddress.getByAddress(byteArrayOf(127, 0, 77, (ip.bits and 0xFF).toByte())) else null

    /** 127.0.77.N 映射回 192.168.77.N；其他地址原样返回（不属于虚拟子网，会被引擎拒绝）。 */
    fun toVirtual(a: InetAddress?): Ipv4 {
        val b = (a as? Inet4Address)?.address ?: return Ipv4(0)
        val bits = ((b[0].toInt() and 0xFF) shl 24) or ((b[1].toInt() and 0xFF) shl 16) or ((b[2].toInt() and 0xFF) shl 8) or (b[3].toInt() and 0xFF)
        return if ((bits and -0x100) == LOOPBACK_NET) Ipv4(VIRTUAL_NET or (bits and 0xFF)) else Ipv4(bits)
    }
}

/** 只报告一个虚拟以太网接口；接口集合固定不变。 */
internal class VirtualNetworkMonitor(address: Ipv4) : NetworkMonitor {
    val iface = LocalInterface("interop0", IfaceKind.ETHERNET, address, AddressMap.PREFIX_LENGTH)
    private val flow = MutableStateFlow(setOf(iface))

    override val interfaces: StateFlow<Set<LocalInterface>> get() = flow

    override fun setFastPolling(enabled: Boolean) = Unit
}

/** 场景脚本对传输层的控制：限速（模拟慢速网络，便于在传输中途取消或断开）、断开全部连接、字节计数。 */
internal class NetControl {
    /** 每个连接写出的限速（字节/秒），0 表示不限速。 */
    @Volatile
    var bytesPerSec: Long = 0

    val bytesRead = AtomicLong()
    val bytesWritten = AtomicLong()
    private val live = ConcurrentHashMap.newKeySet<MappedTcpConn>()

    fun register(c: MappedTcpConn) {
        live += c
    }

    fun unregister(c: MappedTcpConn) {
        live -= c
    }

    /** 立即关闭全部 TCP 连接（模拟网络中断）；返回关闭的数量。 */
    fun dropAll(): Int {
        val all = live.toList()
        all.forEach { it.close() }
        return all.size
    }
}

internal class MappedTransport(private val self: Ipv4, private val control: NetControl) : Transport {
    override suspend fun connect(via: LocalInterface, ip: Ipv4, port: Int, timeoutMs: Long): ConnectResult = withContext(Dispatchers.IO) {
        val localAddr = AddressMap.toLoopback(via.address) ?: return@withContext ConnectResult.BindFailed(vpnSuspected = false)
        val remoteAddr = AddressMap.toLoopback(ip) ?: return@withContext ConnectResult.Unreachable
        val socket = Socket()
        try {
            socket.tcpNoDelay = true
            try {
                socket.bind(InetSocketAddress(localAddr, 0))
            } catch (_: IOException) {
                runCatching { socket.close() }
                return@withContext ConnectResult.BindFailed(vpnSuspected = false)
            }
            socket.connect(InetSocketAddress(remoteAddr, port), timeoutMs.coerceIn(1, Int.MAX_VALUE.toLong()).toInt())
            ConnectResult.Ok(MappedTcpConn(socket, control))
        } catch (_: SocketTimeoutException) {
            runCatching { socket.close() }
            ConnectResult.Timeout
        } catch (_: ConnectException) {
            runCatching { socket.close() }
            ConnectResult.Refused
        } catch (_: IOException) {
            runCatching { socket.close() }
            ConnectResult.Unreachable
        }
    }

    override fun listen(candidatePorts: List<Int>): TcpListener? {
        val addr = AddressMap.toLoopback(self) ?: return null
        for (p in candidatePorts) {
            val ss = ServerSocket()
            try {
                ss.reuseAddress = false
                ss.bind(InetSocketAddress(addr, p), 64)
                return MappedTcpListener(ss, control)
            } catch (_: IOException) {
                runCatching { ss.close() }
            }
        }
        return null
    }

    override fun openUdp(port: Int): UdpOpenResult {
        val addr = AddressMap.toLoopback(self) ?: return UdpOpenResult.Failed("no loopback address for $self")
        var recv: DatagramSocket? = null
        return try {
            val r = DatagramSocket(null).also { recv = it }
            r.bind(InetSocketAddress(addr, AddressMap.udpPort(port)))
            // 发送用单独的套接字：发往没有对端监听的回环地址时，ICMP 端口不可达不影响接收套接字
            val s = DatagramSocket(InetSocketAddress(addr, 0))
            UdpOpenResult.Ok(MappedUdpEndpoint(r, s))
        } catch (e: IOException) {
            runCatching { recv?.close() }
            UdpOpenResult.Failed(e.message ?: e.javaClass.simpleName)
        }
    }
}

/**
 * UDP 发现的映射：定向广播（192.168.77.255）与组播组映射为发给 127.0.77.1–[AddressMap.MAX_PEERS] 中其他各端的单播，
 * 虚拟单播地址映射为对应的回环地址。来源地址映射回虚拟地址；接收接口与 Android 一致报告为 null。
 */
internal class MappedUdpEndpoint(private val recv: DatagramSocket, private val send: DatagramSocket) : UdpEndpoint {
    override suspend fun receive(): Datagram? = withContext(Dispatchers.IO) {
        val buf = ByteArray(65_535)
        var d: Datagram? = null
        while (d == null) {
            val p = DatagramPacket(buf, buf.size)
            try {
                recv.receive(p)
            } catch (_: IOException) {
                if (recv.isClosed) return@withContext null
                continue
            }
            d = Datagram(Bytes.of(buf, 0, p.length), AddressMap.toVirtual(p.address), p.port, null)
        }
        d
    }

    override suspend fun send(via: LocalInterface, dst: Ipv4, port: Int, bytes: ByteArray): Boolean = withContext(Dispatchers.IO) {
        val targets = when {
            dst == via.broadcast || dst == MULTICAST -> AddressMap.others(via.address)
            AddressMap.isVirtual(dst) -> listOfNotNull(AddressMap.toLoopback(dst))
            else -> emptyList()
        }
        var ok = false
        for (t in targets) {
            try {
                send.send(DatagramPacket(bytes, bytes.size, t, AddressMap.udpPort(port)))
                ok = true
            } catch (_: IOException) {
                // 对方未监听等：与真实网络一样只是丢包
            }
        }
        ok
    }

    override fun close() {
        runCatching { recv.close() }
        runCatching { send.close() }
    }

    private companion object {
        val MULTICAST: Ipv4 = requireNotNull(AddressRules.parseIpv4(ProtocolConstants.MULTICAST_GROUP))
    }
}

internal class MappedTcpConn(private val socket: Socket, private val control: NetControl) : TcpConn {
    private val input = socket.getInputStream()
    private val output = socket.getOutputStream()
    private val closed = AtomicBoolean(false)

    override val local: SocketAddr = SocketAddr(AddressMap.toVirtual(socket.localAddress), socket.localPort)
    override val remote: SocketAddr = SocketAddr(AddressMap.toVirtual(socket.inetAddress), socket.port)

    init {
        control.register(this)
    }

    override suspend fun read(buf: ByteArray, off: Int, len: Int): Int = withContext(Dispatchers.IO) {
        if (closed.get()) return@withContext -1
        val n = try {
            input.read(buf, off, len)
        } catch (_: IOException) {
            -1
        }
        if (n > 0) control.bytesRead.addAndGet(n.toLong())
        if (n == 0) -1 else n
    }

    /** 限速时下一次可以写出的时刻（System.nanoTime）；按累计的“欠账”睡眠，计时器精度低时平均速率仍然准确。 */
    private var nextFreeNs = 0L

    override suspend fun write(b: ByteArray, off: Int, len: Int): Boolean = withContext(Dispatchers.IO) {
        if (closed.get()) return@withContext false
        try {
            var p = off
            val end = off + len
            while (p < end) {
                val rate = control.bytesPerSec
                val n = if (rate > 0) minOf(THROTTLE_SLICE, end - p) else end - p
                output.write(b, p, n)
                output.flush()
                control.bytesWritten.addAndGet(n.toLong())
                p += n
                if (rate > 0) {
                    val now = System.nanoTime()
                    nextFreeNs = maxOf(nextFreeNs, now) + n * 1_000_000_000L / rate
                    val debtMs = (nextFreeNs - now) / 1_000_000
                    if (debtMs >= THROTTLE_MIN_SLEEP_MS) delay(debtMs)
                }
            }
            true
        } catch (_: IOException) {
            false
        }
    }

    override fun close() {
        if (closed.compareAndSet(false, true)) {
            control.unregister(this)
            runCatching { socket.close() }
        }
    }

    private companion object {
        const val THROTTLE_SLICE = 16 * 1024
        const val THROTTLE_MIN_SLEEP_MS = 20L
    }
}

internal class MappedTcpListener(private val server: ServerSocket, private val control: NetControl) : TcpListener {
    override val port: Int get() = server.localPort

    override suspend fun accept(): TcpConn? = withContext(Dispatchers.IO) {
        var conn: TcpConn? = null
        while (conn == null) {
            val s = try {
                server.accept()
            } catch (_: IOException) {
                if (server.isClosed) return@withContext null
                delay(100)
                continue
            }
            conn = try {
                s.tcpNoDelay = true
                MappedTcpConn(s, control)
            } catch (_: IOException) {
                runCatching { s.close() }
                null
            }
        }
        conn
    }

    override fun close() {
        runCatching { server.close() }
    }
}
