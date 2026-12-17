@file:OptIn(ExperimentalCoroutinesApi::class)

package com.lantransfer.engine

import com.lantransfer.domain.DeviceIdentity
import com.lantransfer.domain.Ipv4
import com.lantransfer.domain.TrustedDevice
import com.lantransfer.engine.ports.ConnectResult
import com.lantransfer.engine.ports.SocketAddr
import com.lantransfer.engine.ports.TcpConn
import com.lantransfer.engine.ports.TcpListener
import com.lantransfer.engine.ports.Transport
import com.lantransfer.engine.testing.ConnectBehavior
import com.lantransfer.engine.testing.FakeClock
import com.lantransfer.engine.testing.InMemoryNetwork
import com.lantransfer.engine.testing.InMemoryTrustStore
import com.lantransfer.protocol.Bytes
import com.lantransfer.protocol.Bytes16
import com.lantransfer.protocol.DeviceId
import com.lantransfer.protocol.DeviceType
import com.lantransfer.protocol.EphemeralKeySource
import com.lantransfer.protocol.Fingerprint
import com.lantransfer.protocol.HandshakeIdentity
import com.lantransfer.protocol.HandshakeIdentityCodec
import com.lantransfer.protocol.Intent
import com.lantransfer.protocol.MessageId
import com.lantransfer.protocol.NoiseXX
import com.lantransfer.protocol.PairComplete
import com.lantransfer.protocol.PairRequest
import com.lantransfer.protocol.PreambleCodec
import com.lantransfer.protocol.ProtocolVersion
import com.lantransfer.protocol.QrPayload
import com.lantransfer.protocol.Role
import com.lantransfer.protocol.SessionCloseReason
import com.lantransfer.protocol.SessionResult
import com.lantransfer.protocol.SessionResultCode
import com.lantransfer.protocol.TextAck
import io.kotest.core.spec.style.FunSpec
import io.kotest.matchers.collections.shouldBeEmpty
import io.kotest.matchers.nulls.shouldBeNull
import io.kotest.matchers.nulls.shouldNotBeNull
import io.kotest.matchers.shouldBe
import io.kotest.matchers.types.shouldBeInstanceOf
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.async
import kotlinx.coroutines.selects.select
import kotlinx.coroutines.withContext
import kotlinx.coroutines.NonCancellable
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.launch
import kotlinx.coroutines.test.TestScope
import kotlinx.coroutines.test.runCurrent
import kotlinx.coroutines.test.runTest
import kotlin.concurrent.thread

private val ifA = iface("wlan0", 192, 168, 1, 2)
private val ifB = iface("wlan0", 192, 168, 1, 3)

private fun ack(n: Int) = TextAck(MessageId(Bytes16.of(ByteArray(16) { n.toByte() })))

/** 两台设备 A（ID 较小）与 B，B 已在监听。 */
private class Pair2(scope: TestScope, timings: SessionTimings = SessionTimings(), bVersion: ProtocolVersion = ProtocolVersion.CURRENT) {
    val clock = FakeClock(scope.testScheduler)
    val net = InMemoryNetwork()
    val a = TestDevice("A", 1, ifA, net, clock, scope.backgroundScope, timings = timings)
    val b = TestDevice("B", 2, ifB, net, clock, scope.backgroundScope, timings = timings, version = bVersion).also { it.listen() }

    fun mutualTrust() {
        a.trusts(b)
        b.trusts(a)
    }
}

private fun TestScope.advance(ms: Long) {
    testScheduler.advanceTimeBy(ms)
    testScheduler.runCurrent()
}

/**
 * 只完成前导与 msg2 的“接收方”：以 [identity] 出示身份，写出 msg2 后立即关闭连接，使发起方写 msg3 失败（S4）。
 */
private suspend fun respondThenClose(conn: TcpConn, identity: DeviceIdentity) {
    val reader = ConnReader(conn)
    val mine = PreambleCodec.encode(ProtocolVersion.CURRENT)
    conn.write(mine)
    val theirs = reader.readExactly(PreambleCodec.SIZE)!!
    val noise = NoiseXX(Role.RESPONDER, identity.keyPair, NoiseXX.prologue(theirs, mine), EphemeralKeySource.secure())
    val len = reader.readExactly(2)!!
    noise.readMessage(reader.readExactly(((len[0].toInt() and 0xFF) shl 8) or (len[1].toInt() and 0xFF))!!)
    val msg2 = noise.writeMessage(HandshakeIdentityCodec.encode(HandshakeIdentity(identity.deviceId, identity.displayName, DeviceType.ANDROID)))
    conn.write(byteArrayOf((msg2.size ushr 8).toByte(), msg2.size.toByte()) + msg2)
    conn.close()
}

/** 以 [identity] 完成握手的“接收方”：收到 msg3 后等 [delayMs] 再回复 SESSION_RESULT(ACCEPTED)（RV-D7）。返回之后连接保持打开。 */
private suspend fun respondSlowly(conn: TcpConn, identity: DeviceIdentity, delayMs: Long): RawPeer {
    val reader = ConnReader(conn)
    val mine = PreambleCodec.encode(ProtocolVersion.CURRENT)
    conn.write(mine)
    val theirs = reader.readExactly(PreambleCodec.SIZE)!!
    val noise = NoiseXX(Role.RESPONDER, identity.keyPair, NoiseXX.prologue(theirs, mine), EphemeralKeySource.secure())
    suspend fun readMsg(): ByteArray {
        val len = reader.readExactly(2)!!
        return reader.readExactly(((len[0].toInt() and 0xFF) shl 8) or (len[1].toInt() and 0xFF))!!
    }
    noise.readMessage(readMsg())
    val msg2 = noise.writeMessage(HandshakeIdentityCodec.encode(HandshakeIdentity(identity.deviceId, identity.displayName, DeviceType.ANDROID)))
    conn.write(byteArrayOf((msg2.size ushr 8).toByte(), msg2.size.toByte()) + msg2)
    noise.readMessage(readMsg())
    val (send, recv) = noise.split()
    val peer = RawPeer(conn, send, recv)
    kotlinx.coroutines.delay(delayMs)
    peer.send(SessionResult(SessionResultCode.ACCEPTED))
    return peer
}

class SessionManagerTest : FunSpec({
    context("建立 Session") {
        test("双方互信：两端注册同一条连接、互发应用消息；记录最近成功地址；存在 Session 时加快轮询；重复 open 得到同一 Session") {
            runTest {
                val p = Pair2(this)
                p.mutualTrust()
                val s = p.a.manager.open(Target.Device(p.b.id)).shouldBeInstanceOf<OpenResult.Ok>().session
                runCurrent()
                val sb = p.b.manager.session(p.a.id).shouldNotBeNull()
                s.peer shouldBe PeerIdentity(p.b.id, "B", p.b.type, p.b.publicKey)
                sb.peer.deviceId shouldBe p.a.id
                s.connection.local shouldBe sb.connection.remote
                s.initiator shouldBe p.a.id
                sb.initiator shouldBe p.a.id
                s.send(ack(1)) shouldBe true
                sb.incoming.receive() shouldBe ack(1)
                sb.send(ack(2), Priority.TEXT) shouldBe true
                s.incoming.receive() shouldBe ack(2)
                p.a.manager.sessions.value.keys shouldBe setOf(p.b.id)
                p.b.manager.sessions.value.keys shouldBe setOf(p.a.id)
                p.a.trust.get(p.b.id)!!.lastAddress shouldBe ifB.address
                p.a.trust.get(p.b.id)!!.lastPort shouldBe 42580
                p.a.transport.monitor.fastPolling shouldBe true
                p.a.manager.open(Target.Device(p.b.id)) shouldBe OpenResult.Ok(s)
                p.net.connections.size shouldBe 1
            }
        }

        test("连接已关闭、关闭回调尚未注销它时，open 不返回这个已关闭的 Session，而是重新建立连接") {
            runTest {
                val p = Pair2(this)
                p.mutualTrust()
                val s = p.a.manager.open(Target.Device(p.b.id)).shouldBeInstanceOf<OpenResult.Ok>().session
                runCurrent()
                s.connection.close(CloseReason.PeerClosed(null))
                p.a.manager.session(p.b.id) shouldBe s // 注销在关闭回调里进行，尚未运行
                val again = p.a.manager.open(Target.Device(p.b.id)).shouldBeInstanceOf<OpenResult.Ok>().session
                (again === s) shouldBe false
                again.isOpen shouldBe true
                runCurrent()
                p.a.manager.session(p.b.id) shouldBe again
            }
        }

        test("可信设备名称与握手中出示的不同时，认证后更新（9.6）；主动关闭后两端注销并恢复慢速轮询") {
            runTest {
                val p = Pair2(this)
                p.a.trusts(p.b, displayName = "旧名称")
                p.b.trusts(p.a)
                p.a.manager.open(Target.Device(p.b.id)).shouldBeInstanceOf<OpenResult.Ok>()
                runCurrent()
                p.a.trust.get(p.b.id)!!.displayName shouldBe "B"
                val sb = p.b.manager.session(p.a.id)!!
                p.a.manager.close(p.b.id, SessionCloseReason.NORMAL)
                sb.closed.await() shouldBe CloseReason.PeerClosed(SessionCloseReason.NORMAL)
                runCurrent()
                p.a.manager.sessions.value shouldBe emptyMap()
                p.b.manager.sessions.value shouldBe emptyMap()
                p.a.transport.monitor.fastPolling shouldBe false
            }
        }

        test("对方不可信：intent 为 PAIR，两端得到 Pending 连接；配对消息可往来；PAIR_COMPLETE 后两端 promote 为 Session") {
            runTest {
                val p = Pair2(this)
                val inbound = async { p.b.manager.pendingInbound.first() }
                val mine = p.a.manager.open(Target.Address(ifB.address, p.b.port)).shouldBeInstanceOf<OpenResult.Pairing>().connection
                mine.intent shouldBe Intent.PAIR
                mine.role shouldBe Role.INITIATOR
                val theirs = inbound.await()
                theirs.intent shouldBe Intent.PAIR
                theirs.peer.deviceId shouldBe p.a.id
                val req = PairRequest(Bytes.of(ByteArray(32) { 1 }))
                mine.send(req)
                theirs.incoming.receive() shouldBe req
                p.a.manager.sessions.value shouldBe emptyMap()
                theirs.expectComplete()
                mine.send(PairComplete)
                theirs.incoming.receive() shouldBe PairComplete
                val sb = theirs.promote().shouldNotBeNull()
                val sa = mine.promote().shouldNotBeNull()
                sa.initiator shouldBe p.a.id
                sb.initiator shouldBe p.a.id
                sa.send(ack(3))
                sb.incoming.receive() shouldBe ack(3)
                p.a.trust.get(p.b.id).shouldBeNull() // 信任由 PairingService 写入，SessionManager 不写
            }
        }

        test("Pending 阶段收到白名单以外的消息：接收方回复 NOT_TRUSTED 并关闭，配对消费者收不到它（10.4）") {
            runTest {
                val p = Pair2(this)
                val inbound = async { p.b.manager.pendingInbound.first() }
                val mine = p.a.manager.open(Target.Address(ifB.address, p.b.port)).shouldBeInstanceOf<OpenResult.Pairing>().connection
                val theirs = inbound.await()
                mine.send(ack(9))
                mine.incoming.receive() shouldBe SessionResult(SessionResultCode.NOT_TRUSTED)
                theirs.closed.await() shouldBe CloseReason.PendingViolation
                theirs.incoming.receiveCatching().getOrNull().shouldBeNull()
                mine.closed.await() shouldBe CloseReason.PeerClosed(null)
            }
        }
    }

    context("E1：每一种 OpenFailure") {
        test("NotLocal：公网地址与不在本机子网内的私有地址，立即失败且不发起任何连接（2.5）") {
            runTest {
                val p = Pair2(this)
                p.a.manager.open(Target.Address(Ipv4.of(8, 8, 8, 8), 42580)) shouldBe OpenResult.Failed(OpenFailure.NotLocal)
                p.a.manager.open(Target.Address(Ipv4.of(10, 0, 0, 9), 42580)) shouldBe OpenResult.Failed(OpenFailure.NotLocal)
                p.a.transport.connectAttempts.shouldBeEmpty()
                testScheduler.currentTime shouldBe 0L
            }
        }

        test("SelfConnection：目标是本机地址（不发包）；msg2 中的设备 ID 等于本机（6.9）") {
            runTest {
                val p = Pair2(this)
                p.a.manager.open(Target.Address(ifA.address, 42580)) shouldBe OpenResult.Failed(OpenFailure.SelfConnection)
                p.a.transport.connectAttempts.shouldBeEmpty()
                val twin = TestDevice("A2", 1, iface("wlan0", 192, 168, 1, 4), p.net, p.clock, backgroundScope, identityOverride = p.a.identity)
                twin.listen()
                p.a.manager.open(Target.Address(twin.iface.address, twin.port)) shouldBe OpenResult.Failed(OpenFailure.SelfConnection)
                runCurrent()
                twin.manager.sessions.value shouldBe emptyMap()
            }
        }

        test("BindFailed / Refused / Unreachable") {
            runTest {
                val p = Pair2(this)
                p.a.transport.connectBehavior = { if (it.port == 1) ConnectBehavior.BindFail(vpnSuspected = true) else null }
                p.a.manager.open(Target.Address(ifB.address, 1)) shouldBe OpenResult.Failed(OpenFailure.BindFailed(vpnSuspected = true))
                p.a.manager.open(Target.Address(ifB.address, 9)) shouldBe OpenResult.Failed(OpenFailure.Refused)
                p.a.manager.open(Target.Address(Ipv4.of(192, 168, 1, 77), 42580)) shouldBe OpenResult.Failed(OpenFailure.Unreachable)
                p.a.manager.open(Target.Device(deviceIdOf(55))) shouldBe OpenResult.Failed(OpenFailure.Unreachable) // 没有已知地址
            }
        }

        test("Timeout：TCP 无应答时 10 s 预算在第 9 999 ms 仍在等待，恰好第 10 000 ms 失败") {
            runTest {
                val p = Pair2(this)
                p.a.trusts(p.b)
                p.a.transport.connectBehavior = { ConnectBehavior.Hang }
                val r = async { p.a.manager.open(Target.Device(p.b.id)) }
                advance(9_999)
                r.isActive shouldBe true
                advance(1)
                r.await() shouldBe OpenResult.Failed(OpenFailure.Timeout)
                testScheduler.currentTime shouldBe 10_000L
            }
        }

        test("NoVersionResponse：TCP 已建立但对方不发前导，第 10 000 ms 失败；发了前导但不继续握手报 Timeout") {
            runTest {
                val clock = FakeClock(testScheduler)
                val net = InMemoryNetwork()
                val a = TestDevice("A", 1, ifA, net, clock, backgroundScope)
                val raw = net.host("raw", setOf(ifB))
                val l = raw.listen(listOf(42580))!!
                backgroundScope.launch { l.accept() } // 接受后什么也不发
                val r = async { a.manager.open(Target.Address(ifB.address, 42580)) }
                advance(9_999)
                r.isActive shouldBe true
                advance(1)
                r.await() shouldBe OpenResult.Failed(OpenFailure.NoVersionResponse)

                backgroundScope.launch { l.accept()!!.write(PreambleCodec.encode(ProtocolVersion.CURRENT)) }
                val r2 = async { a.manager.open(Target.Address(ifB.address, 42580)) }
                advance(10_000)
                r2.await() shouldBe OpenResult.Failed(OpenFailure.Timeout)
            }
        }

        test("VersionIncompatible：主版本不同，发起方失败，接收方发出提示事件（24.5）") {
            runTest {
                val p = Pair2(this, bVersion = ProtocolVersion(2, 0))
                val shown = async { p.b.manager.inboundFailures.first() }
                runCurrent()
                p.a.manager.open(Target.Address(ifB.address, p.b.port)) shouldBe
                    OpenResult.Failed(OpenFailure.VersionIncompatible(ProtocolVersion.V1_0, ProtocolVersion(2, 0)))
                shown.await().failure shouldBe OpenFailure.VersionIncompatible(ProtocolVersion(2, 0), ProtocolVersion.V1_0)
            }
        }

        test("ProtocolError：前导 magic 不符；握手消息长度为 0") {
            runTest {
                val clock = FakeClock(testScheduler)
                val net = InMemoryNetwork()
                val a = TestDevice("A", 1, ifA, net, clock, backgroundScope)
                val raw = net.host("raw", setOf(ifB))
                val l = raw.listen(listOf(42580))!!
                backgroundScope.launch { l.accept()!!.write("XXXX".encodeToByteArray() + byteArrayOf(1, 0)) }
                a.manager.open(Target.Address(ifB.address, 42580)) shouldBe OpenResult.Failed(OpenFailure.ProtocolError)
                backgroundScope.launch { l.accept()!!.write(PreambleCodec.encode(ProtocolVersion.CURRENT) + byteArrayOf(0, 0)) }
                a.manager.open(Target.Address(ifB.address, 42580)) shouldBe OpenResult.Failed(OpenFailure.ProtocolError)
            }
        }

        test("HandshakeAuthFailed：msg2 无法解密（10.6）") {
            runTest {
                val clock = FakeClock(testScheduler)
                val net = InMemoryNetwork()
                val a = TestDevice("A", 1, ifA, net, clock, backgroundScope)
                val raw = net.host("raw", setOf(ifB))
                val l = raw.listen(listOf(42580))!!
                backgroundScope.launch {
                    val c = l.accept()!!
                    c.write(PreambleCodec.encode(ProtocolVersion.CURRENT) + byteArrayOf(0, 100) + ByteArray(100) { 3 })
                }
                a.manager.open(Target.Address(ifB.address, 42580)) shouldBe OpenResult.Failed(OpenFailure.HandshakeAuthFailed)
            }
        }

        test("KeyMismatch：保存的公钥与出示的不一致，不发送 msg3，保存的公钥不变（9.4）") {
            runTest {
                val p = Pair2(this)
                val wrong = keyPairOf(99).publicKey
                p.a.trusts(p.b, key = wrong)
                p.b.trusts(p.a)
                p.a.manager.open(Target.Device(p.b.id)) shouldBe OpenResult.Failed(OpenFailure.KeyMismatch("B"))
                runCurrent()
                p.a.trust.get(p.b.id)!!.publicKey shouldBe wrong
                p.b.manager.sessions.value shouldBe emptyMap()
                p.a.manager.sessions.value shouldBe emptyMap()
            }
        }

        test("FingerprintMismatch：扫码时公钥指纹与二维码不符，不发送令牌（8.10、10.7）") {
            runTest {
                val p = Pair2(this)
                val qr = QrPayload(p.b.id, "B", listOf(ifB.address.bits), p.b.port, Bytes.of(ByteArray(32)), Bytes16.of(ByteArray(16) { 5 }))
                p.a.manager.open(Target.Qr(qr)) shouldBe OpenResult.Failed(OpenFailure.FingerprintMismatch)
            }
        }

        test("NotTrusted：对方不信任本机，本机信任保持不变（9.5）") {
            runTest {
                val p = Pair2(this)
                p.a.trusts(p.b)
                p.a.manager.open(Target.Device(p.b.id)) shouldBe OpenResult.Failed(OpenFailure.NotTrusted)
                p.a.trust.get(p.b.id).shouldNotBeNull()
                runCurrent()
                p.b.manager.sessions.value shouldBe emptyMap()
            }
        }

        test("PeerKeyMismatch：对方保存的本机公钥不一致；对方发出 KeyMismatch 提示") {
            runTest {
                val p = Pair2(this)
                p.a.trusts(p.b)
                p.b.trusts(p.a, key = keyPairOf(98).publicKey)
                val shown = async { p.b.manager.inboundFailures.first() }
                runCurrent()
                p.a.manager.open(Target.Device(p.b.id)) shouldBe OpenResult.Failed(OpenFailure.PeerKeyMismatch("B"))
                shown.await().failure shouldBe OpenFailure.KeyMismatch("A")
            }
        }

        test("AU-L16：入站配对的设备 ID 已被信任但公钥不同：不交给配对服务，关闭连接、提示公钥不一致，保存的公钥不变") {
            runTest {
                val p = Pair2(this)
                val oldKey = keyPairOf(98).publicKey
                p.b.trusts(p.a, key = oldKey)
                val shown = async { p.b.manager.inboundFailures.first() }
                val inbound = async { p.b.manager.pendingInbound.first() }
                runCurrent()
                val mine = p.a.manager.open(Target.Address(ifB.address, p.b.port), Intent.PAIR).shouldBeInstanceOf<OpenResult.Pairing>().connection
                shown.await().failure shouldBe OpenFailure.KeyMismatch("A")
                mine.closed.await()
                runCurrent()
                inbound.isCompleted shouldBe false
                inbound.cancel()
                p.b.trust.get(p.a.id)?.publicKey shouldBe oldKey
            }
        }
    }

    context("出站尝试的登记与注销（S4）") {
        test("手动地址连接在 msg2 之后失败（写 msg3 失败）：尝试被注销，之后按设备 ID 打开不会无限等待") {
            runTest {
                val clock = FakeClock(testScheduler)
                val net = InMemoryNetwork()
                val a = TestDevice("A", 1, ifA, net, clock, backgroundScope)
                val bIdentity = DeviceIdentity(deviceIdOf(2), keyPairOf(2), "B")
                a.trust.upsert(TrustedDevice(bIdentity.deviceId, "B", DeviceType.ANDROID, bIdentity.keyPair.publicKey, pairedAtUtcMs = 1))
                a.addressBook[bIdentity.deviceId] = SocketAddr(ifB.address, 42580)
                val raw = net.host("raw", setOf(ifB))
                val l = raw.listen(listOf(42580))!!
                backgroundScope.launch { respondThenClose(l.accept()!!, bIdentity) }
                a.manager.open(Target.Address(ifB.address, 42580)) shouldBe OpenResult.Failed(OpenFailure.ProtocolError)
                // 第二次按设备 ID 打开：新的尝试（对方不再应答前导），在 10 s 预算内失败，而不是等待已失败的旧尝试
                val t0 = testScheduler.currentTime
                val r = async { a.manager.open(Target.Device(bIdentity.deviceId)) }
                advance(10_000)
                r.isCompleted shouldBe true
                r.await() shouldBe OpenResult.Failed(OpenFailure.NoVersionResponse)
                (testScheduler.currentTime - t0) shouldBe 10_000L
            }
        }

        test("按设备 ID 打开时加入进行中的手动地址连接：得到它的结果") {
            runTest {
                val p = Pair2(this)
                p.mutualTrust()
                val viaAddress = async { p.a.manager.open(Target.Address(ifB.address, p.b.port)) }
                // 等到手动地址连接读完 msg2、以 SESSION 登记为出站尝试，再按设备 ID 打开
                p.b.manager.sessions.first { p.a.id in it }
                val viaDevice = async { p.a.manager.open(Target.Device(p.b.id)) }
                val s = viaAddress.await().shouldBeInstanceOf<OpenResult.Ok>().session
                viaDevice.await() shouldBe OpenResult.Ok(s)
                p.net.connections.size shouldBe 1
            }
        }
    }

    context("扫码目标（8.5）") {
        test("跳过不在本机子网内的候选地址；每个候选 5 s，两个都无应答时第 10 000 ms 失败") {
            runTest {
                val p = Pair2(this)
                val fp = Bytes.of(Fingerprint.of(p.b.publicKey.toByteArray()))
                val ips = listOf(Ipv4.of(8, 8, 8, 8), ifB.address, Ipv4.of(192, 168, 1, 9)).map { it.bits }
                p.a.transport.connectBehavior = { ConnectBehavior.Hang }
                val r = async { p.a.manager.open(Target.Qr(QrPayload(p.b.id, "B", ips, p.b.port, fp, Bytes16.of(ByteArray(16))))) }
                advance(4_999)
                p.a.transport.connectAttempts.size shouldBe 1
                advance(1)
                p.a.transport.connectAttempts.size shouldBe 2
                advance(5_000)
                r.await() shouldBe OpenResult.Failed(OpenFailure.Timeout)
                p.a.transport.connectAttempts.map { it.target.ip } shouldBe listOf(ifB.address, Ipv4.of(192, 168, 1, 9))

                p.a.transport.connectBehavior = { null }
                val inbound = async { p.b.manager.pendingInbound.first() }
                val ok = p.a.manager.open(Target.Qr(QrPayload(p.b.id, "B", ips, p.b.port, fp, Bytes16.of(ByteArray(16)))))
                ok.shouldBeInstanceOf<OpenResult.Pairing>().connection.intent shouldBe Intent.QR_PAIR
                inbound.await().intent shouldBe Intent.QR_PAIR
            }
        }

        test("全部候选都不在本机子网内：NotLocal，不发起连接") {
            runTest {
                val p = Pair2(this)
                val qr = QrPayload(p.b.id, "B", listOf(Ipv4.of(8, 8, 8, 8).bits), p.b.port, Bytes.of(ByteArray(32)), Bytes16.of(ByteArray(16)))
                p.a.manager.open(Target.Qr(qr)) shouldBe OpenResult.Failed(OpenFailure.NotLocal)
                p.a.transport.connectAttempts.shouldBeEmpty()
            }
        }
    }

    context("监听端口（5.7、5.9）") {
        test("42580 → 42590–42599 → 系统分配；全部失败时报 Failed") {
            runTest {
                val clock = FakeClock(testScheduler)
                val net = InMemoryNetwork()
                val d1 = TestDevice("D1", 1, ifA, net, clock, backgroundScope)
                d1.transport.blockedTcpPorts += 42580
                d1.manager.startListening() shouldBe ListenResult.Ok(42590)
                val d2 = TestDevice("D2", 2, ifB, net, clock, backgroundScope)
                d2.transport.blockedTcpPorts += listOf(42580) + (42590..42599)
                val sys = d2.manager.startListening().shouldBeInstanceOf<ListenResult.Ok>().port
                (sys >= 50_000) shouldBe true
                val d3 = TestDevice("D3", 3, iface("wlan0", 192, 168, 1, 4), net, clock, backgroundScope)
                d3.transport.blockedTcpPorts += listOf(42580) + (42590..42599) + (50_000..50_010)
                d3.manager.startListening() shouldBe ListenResult.Failed
            }
        }
    }

    context("断开检测（18.8）") {
        test("RST：两端都立即判定为“连接被对方关闭”并注销") {
            runTest {
                val p = Pair2(this)
                p.mutualTrust()
                val s = p.a.manager.open(Target.Device(p.b.id)).shouldBeInstanceOf<OpenResult.Ok>().session
                runCurrent()
                val sb = p.b.manager.session(p.a.id)!!
                p.net.connections.single().reset()
                runCurrent()
                s.closed.await() shouldBe CloseReason.PeerClosed(null)
                sb.closed.await() shouldBe CloseReason.PeerClosed(null)
                testScheduler.currentTime shouldBe 0L
                p.a.manager.sessions.value shouldBe emptyMap()
            }
        }

        test("本地接口消失：本机以 LocalNetworkLost 关闭，对方读到 EOF") {
            runTest {
                val p = Pair2(this)
                p.mutualTrust()
                val s = p.a.manager.open(Target.Device(p.b.id)).shouldBeInstanceOf<OpenResult.Ok>().session
                runCurrent()
                val sb = p.b.manager.session(p.a.id)!!
                p.a.transport.monitor.set(emptySet())
                runCurrent()
                s.closed.await() shouldBe CloseReason.LocalNetworkLost
                sb.closed.await() shouldBe CloseReason.PeerClosed(null)
                testScheduler.currentTime shouldBe 0L
            }
        }
    }

    context("R1：未建立信任的入站连接名额") {
        test("每个来源 IP 至多 4 条、总数至多 16 条握手中的入站连接；超出的立即关闭；连接结束后归还名额") {
            runTest {
                val p = Pair2(this)
                val ifs = (11..15).map { iface("e$it", 192, 168, 1, it) }
                val c = p.net.host("C", ifs.toSet())
                suspend fun raw(via: Int): TcpConn = (c.connect(ifs[via], ifB.address, p.b.port, 1_000) as ConnectResult.Ok).conn
                val first = List(5) { raw(0) }
                runCurrent()
                p.b.manager.preTrustCount shouldBe 4
                first.map { closedByPeer(it) } shouldBe listOf(false, false, false, false, true)
                first[0].close()
                runCurrent()
                p.b.manager.preTrustCount shouldBe 3
                val again = raw(0)
                runCurrent()
                closedByPeer(again) shouldBe false
                p.b.manager.preTrustCount shouldBe 4
                val others = (1..4).flatMap { v -> List(4) { raw(v) } }
                runCurrent()
                p.b.manager.preTrustCount shouldBe SessionManager.MAX_PRETRUST_INBOUND
                others.count { closedByPeer(it) } shouldBe 4
                // 握手 10 s 到期：全部失败，名额全部归还
                advance(SessionTimings().inboundHandshakeMs)
                p.b.manager.preTrustCount shouldBe 0
            }
        }

        test("AU-L17：可信设备先用最近成功的地址，公告地址错误或最近地址失效时回退到另一个") {
            runTest {
                val p = Pair2(this)
                p.mutualTrust()
                val nobody = SocketAddr(Ipv4.of(192, 168, 1, 77), p.b.port)
                // 公告地址错误（无人应答），最近成功地址正确：连接成功
                p.a.addressBook[p.b.id] = nobody
                p.a.trust.recordAddress(p.b.id, p.b.address.ip, p.b.address.port)
                p.a.manager.open(Target.Device(p.b.id)).shouldBeInstanceOf<OpenResult.Ok>()
                p.a.manager.close(p.b.id, SessionCloseReason.NORMAL)
                runCurrent()
                // 最近成功地址失效，公告地址正确：回退到公告地址，连接成功
                p.a.addressBook[p.b.id] = p.b.address
                p.a.trust.recordAddress(p.b.id, nobody.ip, nobody.port)
                p.a.manager.open(Target.Device(p.b.id)).shouldBeInstanceOf<OpenResult.Ok>()
            }
        }

        test("RV-D7：第一个地址已认证对方后，等 SESSION_RESULT 用总预算，不只有一半") {
            runTest {
                val p = Pair2(this)
                p.mutualTrust()
                // 最近地址上是 B（另一块网卡），回复 SESSION_RESULT 用了 6 s；公告地址无人应答
                val nic2 = p.net.host("B-nic2", setOf(iface("e12", 192, 168, 1, 12)))
                val l = nic2.listen(listOf(p.b.port))!!
                backgroundScope.launch { respondSlowly(l.accept()!!, p.b.identity, 6_000) }
                p.a.addressBook[p.b.id] = SocketAddr(Ipv4.of(192, 168, 1, 77), p.b.port)
                p.a.trust.recordAddress(p.b.id, Ipv4.of(192, 168, 1, 12), p.b.port)
                p.a.manager.open(Target.Device(p.b.id)).shouldBeInstanceOf<OpenResult.Ok>()
            }
        }

        test("RV-D6：最近地址已是本机地址或另一个服务时，回退到公告地址") {
            runTest {
                val p = Pair2(this)
                p.mutualTrust()
                // DHCP 重新分配后，本机拿到了对方原来的地址
                p.a.addressBook[p.b.id] = p.b.address
                p.a.trust.recordAddress(p.b.id, ifA.address, p.b.port)
                p.a.manager.open(Target.Device(p.b.id)).shouldBeInstanceOf<OpenResult.Ok>()
                p.a.manager.close(p.b.id, SessionCloseReason.NORMAL)
                runCurrent()
                // 最近地址上现在是另一个服务（不是本协议）
                val other = p.net.host("other", setOf(iface("e11", 192, 168, 1, 11)))
                val l = other.listen(listOf(p.b.port))!!
                backgroundScope.launch { l.accept()!!.write("XXXX".encodeToByteArray() + byteArrayOf(1, 0)) }
                p.a.trust.recordAddress(p.b.id, Ipv4.of(192, 168, 1, 11), p.b.port)
                p.a.manager.open(Target.Device(p.b.id)).shouldBeInstanceOf<OpenResult.Ok>()
            }
        }

        test("AU-D16：停止网络时关闭正在握手的连接，名额归还；停止之后不再建立 Session") {
            runTest {
                val p = Pair2(this)
                p.mutualTrust()
                val c = p.net.host("C", setOf(iface("e11", 192, 168, 1, 11)))
                val silent = List(3) { (c.connect(iface("e11", 192, 168, 1, 11), ifB.address, p.b.port, 1_000) as ConnectResult.Ok).conn }
                runCurrent()
                p.b.manager.preTrustCount shouldBe 3
                p.b.manager.shutdown(SessionCloseReason.BACKGROUND)
                runCurrent()
                // 不等 10 s 握手到期：停止时立即关闭
                silent.map { closedByPeer(it) } shouldBe listOf(true, true, true)
                p.b.manager.preTrustCount shouldBe 0
                p.a.manager.open(Target.Device(p.b.id)).shouldBeInstanceOf<OpenResult.Failed>()
                runCurrent()
                p.b.manager.sessions.value shouldBe emptyMap()
                // 重新开始监听后照常建立
                p.b.listen()
                p.a.knows(p.b)
                runCurrent()
                p.a.manager.open(Target.Device(p.b.id)).shouldBeInstanceOf<OpenResult.Ok>()
            }
        }

        test("名额在注册为 Session（接受 SESSION、配对 promote）或 Pending 连接关闭时归还") {
            runTest {
                val p = Pair2(this)
                p.mutualTrust()
                p.a.manager.open(Target.Device(p.b.id)).shouldBeInstanceOf<OpenResult.Ok>()
                runCurrent()
                p.b.manager.preTrustCount shouldBe 0
                p.a.manager.close(p.b.id, SessionCloseReason.NORMAL)
                runCurrent()
                p.b.trust.delete(p.a.id)
                p.a.trust.delete(p.b.id)
                val inbound = async { p.b.manager.pendingInbound.first() }
                val mine = p.a.manager.open(Target.Address(ifB.address, p.b.port)).shouldBeInstanceOf<OpenResult.Pairing>().connection
                val theirs = inbound.await()
                p.b.manager.preTrustCount shouldBe 1
                theirs.expectComplete()
                mine.send(PairComplete)
                theirs.incoming.receive() shouldBe PairComplete
                theirs.promote().shouldNotBeNull()
                p.b.manager.preTrustCount shouldBe 0
                val inbound2 = async { p.b.manager.pendingInbound.first() }
                val mine2 = p.a.manager.open(Target.Address(ifB.address, p.b.port), Intent.PAIR).shouldBeInstanceOf<OpenResult.Pairing>().connection
                runCurrent()
                p.b.manager.preTrustCount shouldBe 1
                inbound2.await().intent shouldBe Intent.PAIR
                mine2.close()
                runCurrent()
                p.b.manager.preTrustCount shouldBe 0
            }
        }
    }

    context("R2：注册时重新检查信任") {
        test("发起方在 msg2 之后、收到 ACCEPTED 之前删除了信任：不注册 Session，以 SESSION_CLOSE(UNPAIRED) 关闭") {
            runTest {
                val p = Pair2(this)
                p.mutualTrust()
                var armed = true
                var reads = 0
                // decide() 读取信任之后立即删除，模拟并发的解除配对。第 1 次读取是 openDevice 取最近成功地址（AU-L17），第 2 次在 decide() 中
                p.a.trust.afterGet = { id ->
                    if (armed && id == p.b.id && ++reads == 2) {
                        armed = false
                        p.a.trust.delete(id)
                    }
                }
                val closedOnB = async { p.b.manager.events.first { it is SessionEvent.Closed } as SessionEvent.Closed }
                p.a.manager.open(Target.Device(p.b.id)) shouldBe OpenResult.Failed(OpenFailure.Unreachable)
                runCurrent()
                armed shouldBe false
                p.a.manager.session(p.b.id).shouldBeNull()
                p.a.manager.sessions.value shouldBe emptyMap()
                closedOnB.await().reason shouldBe CloseReason.PeerClosed(SessionCloseReason.UNPAIRED)
                p.b.manager.sessions.value shouldBe emptyMap()
            }
        }

        test("接收方读取信任期间发生解除配对（删除信任后按对端关闭）：读到的旧记录不被采用，拒绝 Session") {
            runTest {
                val p = Pair2(this)
                p.mutualTrust()
                var armed = true
                // acceptSession 在锁外读到信任之后、进入注册临界区之前，解除配对完成：先删信任，再按对端关闭（此时还没有 Session）
                p.b.trust.afterGet = { id ->
                    if (armed && id == p.a.id) {
                        armed = false
                        p.b.trust.delete(id)
                        launch(start = CoroutineStart.UNDISPATCHED) { p.b.manager.close(id, SessionCloseReason.UNPAIRED) }
                    }
                }
                p.a.manager.open(Target.Device(p.b.id)) shouldBe OpenResult.Failed(OpenFailure.NotTrusted)
                runCurrent()
                armed shouldBe false
                p.b.manager.session(p.a.id).shouldBeNull()
                p.b.manager.sessions.value shouldBe emptyMap()
                p.a.manager.sessions.value shouldBe emptyMap()
            }
        }

        test("建立 Session 时读取信任库不持有 SessionManager 的锁（双方都检查）") {
            runTest {
                val p = Pair2(this)
                p.mutualTrust()
                var readsA = 0
                var readsB = 0
                var heldDuringRead = false
                // 另起线程查询 Session：读信任时若持有锁，该线程会阻塞到超时
                fun lockHeld(m: SessionManager, id: DeviceId): Boolean {
                    val t = thread { m.session(id) }
                    t.join(2_000)
                    return t.isAlive
                }
                p.a.trust.afterGet = { id ->
                    readsA++
                    if (lockHeld(p.a.manager, id)) heldDuringRead = true
                }
                p.b.trust.afterGet = { id ->
                    readsB++
                    if (lockHeld(p.b.manager, id)) heldDuringRead = true
                }
                p.a.manager.open(Target.Device(p.b.id)).shouldBeInstanceOf<OpenResult.Ok>()
                runCurrent()
                heldDuringRead shouldBe false
                (readsA >= 2) shouldBe true // decide 与注册前各一次
                (readsB >= 1) shouldBe true // acceptSession
                p.b.manager.session(p.a.id).shouldNotBeNull()
            }
        }
    }

    context("入站处理中的异常") {
        test("msg1 的临时公钥是低阶点（全零）：接收方按握手认证失败关闭连接并发出提示，异常不逃逸，之后照常接受连接") {
            runTest {
                val p = Pair2(this)
                val shown = async { p.b.manager.inboundFailures.first() }
                runCurrent()
                val rawIf = iface("wlan0", 192, 168, 1, 9)
                val raw = p.net.host("raw", setOf(rawIf))
                val c = (raw.connect(rawIf, ifB.address, p.b.port, 1_000) as ConnectResult.Ok).conn
                c.write(PreambleCodec.encode(ProtocolVersion.CURRENT) + byteArrayOf(0, 32) + ByteArray(32))
                runCurrent()
                c.readFully(PreambleCodec.SIZE).shouldNotBeNull()
                c.readFully(1).shouldBeNull() // 不发 msg2，直接关闭
                shown.await().failure shouldBe OpenFailure.HandshakeAuthFailed
                p.b.manager.preTrustCount shouldBe 0
                p.mutualTrust()
                p.a.manager.open(Target.Device(p.b.id)).shouldBeInstanceOf<OpenResult.Ok>()
            }
        }

        test("处理入站连接时抛出异常：只关闭这条连接，名额归还一次，异常不逃逸，之后照常接受连接") {
            runTest {
                val clock = FakeClock(testScheduler)
                val net = InMemoryNetwork()
                val host = net.host("B", setOf(ifB))
                var failures = 1
                // 第一条入站连接写出前导时抛出异常
                val transport = object : Transport by host {
                    override fun listen(candidatePorts: List<Int>): TcpListener? {
                        val l = host.listen(candidatePorts) ?: return null
                        return object : TcpListener by l {
                            override suspend fun accept(): TcpConn? {
                                val c = l.accept() ?: return null
                                if (failures == 0) return c
                                failures--
                                return object : TcpConn by c {
                                    override suspend fun write(b: ByteArray, off: Int, len: Int): Boolean = throw IllegalStateException("write failed")
                                }
                            }
                        }
                    }
                }
                val manager = SessionManager(
                    transport, host.monitor, DeviceIdentity(deviceIdOf(2), keyPairOf(2), "B"), DeviceType.ANDROID,
                    InMemoryTrustStore(), clock, backgroundScope,
                )
                val port = manager.startListening().shouldBeInstanceOf<ListenResult.Ok>().port
                val rawIf = iface("wlan0", 192, 168, 1, 9)
                val raw = net.host("raw", setOf(rawIf))
                val broken = (raw.connect(rawIf, ifB.address, port, 1_000) as ConnectResult.Ok).conn
                runCurrent()
                closedByPeer(broken) shouldBe true
                manager.preTrustCount shouldBe 0
                val next = List(SessionManager.MAX_PRETRUST_INBOUND_PER_IP) { (raw.connect(rawIf, ifB.address, port, 1_000) as ConnectResult.Ok).conn }
                runCurrent()
                next.forEach { it.readFully(PreambleCodec.SIZE).shouldNotBeNull() }
                manager.preTrustCount shouldBe SessionManager.MAX_PRETRUST_INBOUND_PER_IP
                next.forEach { it.close() }
                runCurrent()
                manager.preTrustCount shouldBe 0
            }
        }

        test("AU-M2：读取不响应取消（Android 阻塞套接字）时，握手到期后关闭连接并归还名额，可信设备随后照常连入") {
            runTest {
                val clock = FakeClock(testScheduler)
                val net = InMemoryNetwork()
                val host = net.host("B", setOf(ifB))
                // 入站连接的读取像 Android 阻塞套接字一样不响应协程取消，只有关闭连接才返回
                val transport = object : Transport by host {
                    override fun listen(candidatePorts: List<Int>): TcpListener? {
                        val l = host.listen(candidatePorts) ?: return null
                        return object : TcpListener by l {
                            override suspend fun accept(): TcpConn? {
                                val c = l.accept() ?: return null
                                val closed = CompletableDeferred<Unit>()
                                return object : TcpConn by c {
                                    override suspend fun read(buf: ByteArray, off: Int, len: Int): Int = withContext(NonCancellable) {
                                        val r = async { c.read(buf, off, len) }
                                        select {
                                            r.onAwait { it }
                                            closed.onAwait { r.cancel(); -1 }
                                        }
                                    }

                                    override fun close() {
                                        closed.complete(Unit)
                                        c.close()
                                    }
                                }
                            }
                        }
                    }
                }
                val trust = InMemoryTrustStore()
                val manager = SessionManager(
                    transport, host.monitor, DeviceIdentity(deviceIdOf(2), keyPairOf(2), "B"), DeviceType.ANDROID,
                    trust, clock, backgroundScope,
                )
                val port = manager.startListening().shouldBeInstanceOf<ListenResult.Ok>().port
                val rawIf = iface("wlan0", 192, 168, 1, 9)
                val raw = net.host("raw", setOf(rawIf))
                // 4 条连上后什么都不发的连接占满该 IP 的名额
                val silent = List(SessionManager.MAX_PRETRUST_INBOUND_PER_IP) { (raw.connect(rawIf, ifB.address, port, 1_000) as ConnectResult.Ok).conn }
                runCurrent()
                manager.preTrustCount shouldBe SessionManager.MAX_PRETRUST_INBOUND_PER_IP
                advance(SessionTimings().inboundHandshakeMs + HANDSHAKE_WATCHDOG_GRACE_MS + 1)
                manager.preTrustCount shouldBe 0
                silent.forEach { closedByPeer(it) shouldBe true }

                // 名额归还后可信设备照常建立 Session
                val a = TestDevice("A", 1, ifA, net, clock, backgroundScope)
                a.trust.upsert(TrustedDevice(deviceIdOf(2), "B", DeviceType.ANDROID, keyPairOf(2).publicKey, pairedAtUtcMs = 0))
                trust.upsert(TrustedDevice(a.id, "A", DeviceType.ANDROID, a.publicKey, pairedAtUtcMs = 0))
                a.manager.open(Target.Address(ifB.address, port)).shouldBeInstanceOf<OpenResult.Ok>()
            }
        }
    }
})

/** 读满 [n] 字节；对方关闭时返回 null。 */
private suspend fun TcpConn.readFully(n: Int): ByteArray? {
    val out = ByteArray(n)
    var got = 0
    while (got < n) {
        val k = read(out, got, n - got)
        if (k < 0) return null
        got += k
    }
    return out
}

/** 对方是否已关闭 [c]（读到 EOF）；读到的数据丢弃。仍在等待数据时返回 false。 */
private fun TestScope.closedByPeer(c: TcpConn): Boolean {
    val eof = backgroundScope.async {
        val buf = ByteArray(256)
        while (c.read(buf) >= 0) Unit
        true
    }
    testScheduler.runCurrent()
    return eof.isCompleted.also { if (!it) eof.cancel() }
}
