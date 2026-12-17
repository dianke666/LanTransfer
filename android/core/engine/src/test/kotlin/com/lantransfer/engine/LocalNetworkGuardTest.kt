package com.lantransfer.engine

import com.lantransfer.domain.Ipv4
import com.lantransfer.domain.LocalInterface
import com.lantransfer.engine.ports.ConnectResult
import com.lantransfer.engine.ports.SocketAddr
import com.lantransfer.engine.ports.TcpConn
import com.lantransfer.engine.ports.TcpListener
import com.lantransfer.engine.ports.Transport
import com.lantransfer.engine.ports.UdpOpenResult
import com.lantransfer.engine.testing.FakeNetworkMonitor
import io.kotest.core.spec.style.FunSpec
import io.kotest.matchers.nulls.shouldBeNull
import io.kotest.matchers.nulls.shouldNotBeNull
import io.kotest.matchers.shouldBe

/** 入站来源检查（需求 2.9，AU-L14）。 */
class LocalNetworkGuardTest : FunSpec({
    class Conn(override val local: SocketAddr, override val remote: SocketAddr) : TcpConn {
        override suspend fun read(buf: ByteArray, off: Int, len: Int): Int = -1
        override suspend fun write(b: ByteArray, off: Int, len: Int): Boolean = false
        override fun close() = Unit
    }

    val unused = object : Transport {
        override suspend fun connect(via: LocalInterface, ip: Ipv4, port: Int, timeoutMs: Long): ConnectResult = error("unused")
        override fun listen(candidatePorts: List<Int>): TcpListener? = null
        override fun openUdp(port: Int): UdpOpenResult = error("unused")
    }

    test("AU-L14：本地地址不属于任何局域网接口（经 VPN 进来）时拒绝，即使来源在局域网子网内") {
        val wlan = iface("wlan0", 192, 168, 1, 3)
        val guard = LocalNetworkGuard(unused, FakeNetworkMonitor(setOf(wlan)))
        val peer = SocketAddr(Ipv4.of(192, 168, 1, 50), 40000)

        // 从局域网接口进来：接受，并记下接口
        guard.acceptInbound(Conn(SocketAddr(wlan.address, 53318), peer)).shouldNotBeNull().via shouldBe wlan
        // 从 VPN 的虚拟接口（10.8.0.2）进来，来源地址恰好与局域网同段：拒绝
        guard.acceptInbound(Conn(SocketAddr(Ipv4.of(10, 8, 0, 2), 53318), peer)).shouldBeNull()
        // 拿不到本地地址时退回按来源判断
        guard.acceptInbound(Conn(SocketAddr(Ipv4(0), 53318), peer)).shouldNotBeNull().via.shouldBeNull()
        guard.acceptInbound(Conn(SocketAddr(Ipv4(0), 53318), SocketAddr(Ipv4.of(192, 168, 2, 50), 40000))).shouldBeNull()
    }
})
