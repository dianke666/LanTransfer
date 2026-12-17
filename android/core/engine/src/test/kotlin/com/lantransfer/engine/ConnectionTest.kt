@file:OptIn(ExperimentalCoroutinesApi::class)

package com.lantransfer.engine

import com.lantransfer.engine.ports.TcpConn
import com.lantransfer.engine.testing.FakeClock
import com.lantransfer.protocol.Bytes
import com.lantransfer.protocol.FileEntry
import com.lantransfer.protocol.FileOffer
import com.lantransfer.protocol.Bytes16
import com.lantransfer.protocol.FileChunk
import com.lantransfer.protocol.FrameEncoder
import com.lantransfer.protocol.Heartbeat
import com.lantransfer.protocol.Intent
import com.lantransfer.protocol.MessageId
import com.lantransfer.protocol.MessageType
import com.lantransfer.protocol.PairCancel
import com.lantransfer.protocol.PairCancelReason
import com.lantransfer.protocol.PairComplete
import com.lantransfer.protocol.PairDecision
import com.lantransfer.protocol.PairDecisionCode
import com.lantransfer.protocol.PairRequest
import com.lantransfer.protocol.QrPairResult
import com.lantransfer.protocol.QrPairResultCode
import com.lantransfer.protocol.Role
import com.lantransfer.protocol.SessionClose
import com.lantransfer.protocol.SessionCloseReason
import com.lantransfer.protocol.SessionResult
import com.lantransfer.protocol.SessionResultCode
import com.lantransfer.protocol.Text
import com.lantransfer.protocol.TextAck
import com.lantransfer.protocol.TransferId
import io.kotest.core.spec.style.FunSpec
import io.kotest.matchers.collections.shouldBeEmpty
import io.kotest.matchers.collections.shouldContainExactly
import io.kotest.matchers.nulls.shouldBeNull
import io.kotest.matchers.shouldBe
import io.kotest.matchers.types.shouldBeInstanceOf
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.awaitCancellation
import kotlinx.coroutines.channels.toList
import kotlinx.coroutines.test.TestScope
import kotlinx.coroutines.test.runCurrent
import kotlinx.coroutines.test.runTest

private fun text(n: Int) = Text(MessageId(Bytes16.of(ByteArray(16) { n.toByte() })), 1_700_000_000_000, Bytes.of("t$n".encodeToByteArray()))

private fun TestScope.advance(ms: Long) {
    testScheduler.advanceTimeBy(ms)
    testScheduler.runCurrent()
}

/** 只有帧头、声明载荷长度为 [length] 的明文（载荷不发送）。 */
private fun frameHeader(type: MessageType, length: Long): ByteArray = byteArrayOf(
    0x4C, 0x54, type.code.toByte(),
    (length ushr 24).toByte(), (length ushr 16).toByte(), (length ushr 8).toByte(), length.toByte(),
)

class ConnectionTest : FunSpec({
    context("Pending 阶段（C1.11、10.4）") {
        test("白名单消息照常交付、HEARTBEAT 不交付；第一条白名单以外的消息触发 NOT_TRUSTED 并关闭，之后什么都不交付") {
            runTest {
                val clock = FakeClock(testScheduler)
                val t = connectionUnderTest(backgroundScope, clock)
                val req = PairRequest(Bytes.of(ByteArray(32) { 7 }))
                t.peer.send(req)
                t.peer.send(Heartbeat)
                t.peer.send(text(1))
                t.peer.send(PairCancel(PairCancelReason.USER))
                runCurrent()
                t.peer.receive() shouldBe SessionResult(SessionResultCode.NOT_TRUSTED)
                t.peer.receive().shouldBeNull() // 随后关闭
                t.conn.state.value shouldBe ConnState.Closed(CloseReason.PendingViolation)
                t.conn.incoming.toList() shouldContainExactly listOf(req)
            }
        }

        test("发起方收到 ACCEPTED 时由读循环切换为 Active，紧随其后的应用消息不算违规") {
            runTest {
                val clock = FakeClock(testScheduler)
                val t = connectionUnderTest(backgroundScope, clock, role = Role.INITIATOR)
                t.peer.send(SessionResult(SessionResultCode.ACCEPTED))
                t.peer.send(text(2))
                runCurrent()
                t.conn.state.value shouldBe ConnState.Active
                t.conn.incoming.receive() shouldBe SessionResult(SessionResultCode.ACCEPTED)
                t.conn.incoming.receive() shouldBe text(2)
            }
        }

        test("接收方在等待 PAIR_COMPLETE 时收到它才切换为 Active") {
            runTest {
                val clock = FakeClock(testScheduler)
                val t = connectionUnderTest(backgroundScope, clock)
                t.conn.expectPairComplete()
                t.peer.send(PairComplete)
                t.peer.send(text(3))
                runCurrent()
                t.conn.state.value shouldBe ConnState.Active
                t.conn.incoming.receive() shouldBe PairComplete
                t.conn.incoming.receive() shouldBe text(3)
            }
        }

        test("D3：不在等待 PAIR_COMPLETE 时收到它（接收方仍在等用户确认），以协议错误关闭，不切换为 Active，紧随其后的消息不交付") {
            runTest {
                val clock = FakeClock(testScheduler)
                val t = connectionUnderTest(backgroundScope, clock)
                val req = PairRequest(Bytes.of(ByteArray(32) { 7 }))
                t.peer.send(req)
                t.peer.send(PairComplete)
                t.peer.send(text(4))
                runCurrent()
                t.conn.state.value shouldBe ConnState.Closed(CloseReason.ProtocolError("unexpected PAIR_COMPLETE"))
                t.conn.incoming.toList() shouldContainExactly listOf(req)
                t.peer.receive().shouldBeNull()
            }
        }

        test("D3：接收方发出 PAIR_DECISION(REJECTED) 或 QR_PAIR_RESULT(TOKEN_INVALID) 后收到 PAIR_COMPLETE：协议错误，不切换为 Active") {
            for (notAccepting in listOf(PairDecision(PairDecisionCode.REJECTED), QrPairResult(QrPairResultCode.TOKEN_INVALID))) {
                runTest {
                    val clock = FakeClock(testScheduler)
                    val t = connectionUnderTest(backgroundScope, clock)
                    t.conn.enqueue(notAccepting, Priority.CONTROL) shouldBe true
                    t.peer.receive() shouldBe notAccepting
                    val req = PairRequest(Bytes.of(ByteArray(32) { 7 }))
                    t.peer.send(req)
                    t.peer.send(PairComplete)
                    t.peer.send(text(4))
                    runCurrent()
                    t.conn.state.value shouldBe ConnState.Closed(CloseReason.ProtocolError("unexpected PAIR_COMPLETE"))
                    t.conn.incoming.toList() shouldContainExactly listOf(req)
                    t.peer.receive().shouldBeNull()
                }
            }
        }

        test("D3：发起方收到 PAIR_COMPLETE 同样是协议错误") {
            runTest {
                val clock = FakeClock(testScheduler)
                val t = connectionUnderTest(backgroundScope, clock, role = Role.INITIATOR)
                t.conn.expectPairComplete()
                t.peer.send(PairComplete)
                runCurrent()
                t.conn.state.value.shouldBeInstanceOf<ConnState.Closed>().reason.shouldBeInstanceOf<CloseReason.ProtocolError>()
            }
        }

        test("D3：Pending 阶段至多交付 PENDING_INBOX_LIMIT 条消息，再多一条即以协议错误关闭（HEARTBEAT 不计）") {
            runTest {
                val clock = FakeClock(testScheduler)
                val t = connectionUnderTest(backgroundScope, clock)
                val cancel = PairCancel(PairCancelReason.USER)
                repeat(Connection.PENDING_INBOX_LIMIT) {
                    t.peer.send(cancel)
                    t.peer.send(Heartbeat)
                }
                runCurrent()
                t.conn.state.value shouldBe ConnState.Pending
                t.peer.send(cancel)
                runCurrent()
                t.conn.state.value shouldBe ConnState.Closed(CloseReason.ProtocolError("too many messages while pending"))
                t.conn.incoming.toList().size shouldBe Connection.PENDING_INBOX_LIMIT
            }
        }

        test("D3：转为 Active 之后不再计数") {
            runTest {
                val clock = FakeClock(testScheduler)
                val t = connectionUnderTest(backgroundScope, clock, role = Role.INITIATOR)
                t.peer.send(SessionResult(SessionResultCode.ACCEPTED))
                repeat(Connection.PENDING_INBOX_LIMIT * 2) { t.peer.send(text(it)) }
                runCurrent()
                t.conn.state.value shouldBe ConnState.Active
                repeat(Connection.PENDING_INBOX_LIMIT * 2 + 1) { t.conn.incoming.receive() }
            }
        }

        test("R1：Pending 阶段只收到白名单以外类型的帧头（载荷未到）就回复 NOT_TRUSTED 并关闭") {
            runTest {
                val clock = FakeClock(testScheduler)
                val t = connectionUnderTest(backgroundScope, clock)
                t.peer.sendPlain(frameHeader(MessageType.FILE_CHUNK, 2 * 1024 * 1024))
                runCurrent()
                t.peer.receive() shouldBe SessionResult(SessionResultCode.NOT_TRUSTED)
                t.conn.state.value shouldBe ConnState.Closed(CloseReason.PendingViolation)
                t.conn.incoming.toList().shouldBeEmpty()
            }
        }

        test("R1：Pending 阶段白名单类型的载荷长度超过 PENDING_MAX_PAYLOAD，帧头到齐即以协议错误关闭；恰好等于上限时继续等待载荷") {
            runTest {
                val clock = FakeClock(testScheduler)
                val t = connectionUnderTest(backgroundScope, clock)
                t.peer.sendPlain(frameHeader(MessageType.PAIR_REQUEST, Connection.PENDING_MAX_PAYLOAD + 1L))
                runCurrent()
                t.conn.state.value shouldBe ConnState.Closed(CloseReason.ProtocolError("frame too large while pending"))
                val u = connectionUnderTest(backgroundScope, clock)
                u.peer.sendPlain(frameHeader(MessageType.PAIR_REQUEST, Connection.PENDING_MAX_PAYLOAD.toLong()))
                runCurrent()
                u.conn.state.value shouldBe ConnState.Pending
            }
        }

        test("R1：Active 之后不再限制类型和长度；同一 record 中 ACCEPTED 之后的应用消息照常交付") {
            runTest {
                val clock = FakeClock(testScheduler)
                val t = connectionUnderTest(backgroundScope, clock, role = Role.INITIATOR)
                t.peer.sendPlain(FrameEncoder.encodeOrThrow(SessionResult(SessionResultCode.ACCEPTED)) + FrameEncoder.encodeOrThrow(text(5)))
                runCurrent()
                t.conn.state.value shouldBe ConnState.Active
                t.conn.incoming.receive() shouldBe SessionResult(SessionResultCode.ACCEPTED)
                t.conn.incoming.receive() shouldBe text(5)
                t.peer.sendPlain(frameHeader(MessageType.FILE_CHUNK, Connection.PENDING_MAX_PAYLOAD + 1L))
                runCurrent()
                t.conn.state.value shouldBe ConnState.Active
            }
        }

        test("R4：intent 为 PAIR 的发起方收到 ACCEPTED 不切换为 Active，紧随其后的应用消息按 Pending 违规处理") {
            runTest {
                val clock = FakeClock(testScheduler)
                val t = connectionUnderTest(backgroundScope, clock, role = Role.INITIATOR, intent = Intent.PAIR)
                t.peer.send(SessionResult(SessionResultCode.ACCEPTED))
                runCurrent()
                t.conn.state.value shouldBe ConnState.Pending
                t.peer.send(text(6))
                runCurrent()
                t.peer.receive() shouldBe SessionResult(SessionResultCode.NOT_TRUSTED)
                t.conn.state.value shouldBe ConnState.Closed(CloseReason.PendingViolation)
                t.conn.incoming.toList() shouldContainExactly listOf(SessionResult(SessionResultCode.ACCEPTED))
            }
        }
    }

    context("记录层与解码错误（10.5、22.6）") {
        test("IntegrityError：之前的消息照常交付，之后的字节不再处理，连接以 IntegrityFailed 关闭") {
            runTest {
                val clock = FakeClock(testScheduler)
                val t = connectionUnderTest(backgroundScope, clock)
                t.conn.activate()
                t.peer.send(text(1))
                t.peer.sendRaw(byteArrayOf(0x00, 0x20) + ByteArray(32)) // 长度合法但无法解密的 record
                t.peer.send(text(2))
                runCurrent()
                t.conn.state.value shouldBe ConnState.Closed(CloseReason.IntegrityFailed)
                t.conn.incoming.toList() shouldContainExactly listOf(text(1))
                t.peer.receive().shouldBeNull()
            }
        }

        test("DecodeError：之前的消息照常交付，之后的 record 不再解析，连接以 ProtocolError 关闭") {
            runTest {
                val clock = FakeClock(testScheduler)
                val t = connectionUnderTest(backgroundScope, clock)
                t.conn.activate()
                t.peer.send(text(1))
                t.peer.sendPlain(byteArrayOf(0x12, 0x34, 0x20, 0, 0, 0, 0)) // magic 不符
                t.peer.send(text(2))
                runCurrent()
                t.conn.state.value.shouldBeInstanceOf<ConnState.Closed>().reason.shouldBeInstanceOf<CloseReason.ProtocolError>()
                t.conn.incoming.toList() shouldContainExactly listOf(text(1))
            }
        }
    }

    context("关闭") {
        test("对方 SESSION_CLOSE → PeerClosed(reason)；EOF → PeerClosed(null)") {
            runTest {
                val clock = FakeClock(testScheduler)
                val t = connectionUnderTest(backgroundScope, clock)
                t.peer.send(SessionClose(SessionCloseReason.APP_EXIT))
                runCurrent()
                t.conn.closed.await() shouldBe CloseReason.PeerClosed(SessionCloseReason.APP_EXIT)
                CloseReason.PeerClosed(SessionCloseReason.APP_EXIT).interruptReason shouldBe com.lantransfer.domain.InterruptReason.PEER_CLOSED
                CloseReason.PeerClosed(SessionCloseReason.DUPLICATE).interruptReason.shouldBeNull()

                val t2 = connectionUnderTest(backgroundScope, clock)
                t2.peer.sock.close()
                runCurrent()
                t2.conn.closed.await() shouldBe CloseReason.PeerClosed(null)
            }
        }

        test("主动关闭：先写出已入队的 P0 消息和 SESSION_CLOSE，再关闭 TCP；之后入队失败") {
            runTest {
                val clock = FakeClock(testScheduler)
                val t = connectionUnderTest(backgroundScope, clock)
                t.conn.activate()
                t.conn.enqueue(TextAck(MessageId(Bytes16.of(ByteArray(16)))), Priority.CONTROL)
                t.conn.closeGracefully(SessionCloseReason.NORMAL) shouldBe CloseReason.Local(SessionCloseReason.NORMAL)
                t.conn.enqueue(text(1), Priority.TEXT) shouldBe false
                t.peer.receive() shouldBe TextAck(MessageId(Bytes16.of(ByteArray(16))))
                t.peer.receive() shouldBe SessionClose(SessionCloseReason.NORMAL)
                t.peer.receive().shouldBeNull()
            }
        }
    }

    context("无法编码的消息（AU-L2）") {
        test("写循环遇到无法编码的消息时以协议错误关闭连接，不抛出异常") {
            runTest {
                val clock = FakeClock(testScheduler)
                val t = connectionUnderTest(backgroundScope, clock)
                t.conn.activate()
                val bad = FileOffer(TransferId(Bytes16.of(ByteArray(16))), listOf(FileEntry("a\uD800.txt", 1u, "text/plain")))
                t.conn.enqueue(bad, Priority.CONTROL) shouldBe true
                runCurrent()
                t.conn.state.value.shouldBeInstanceOf<ConnState.Closed>().reason.shouldBeInstanceOf<CloseReason.ProtocolError>()
            }
        }
    }

    context("发送积压上限（AU-M5）") {
        test("对端不读取、写出一直阻塞时，发送队列积压超过上限即以 PeerUnresponsive 关闭，之后入队返回 false") {
            runTest {
                val clock = FakeClock(testScheduler)
                // 对端从不读取：写出永远不返回
                val t = connectionUnderTest(backgroundScope, clock) { c ->
                    object : TcpConn by c {
                        override suspend fun write(b: ByteArray, off: Int, len: Int): Boolean = awaitCancellation()
                    }
                }
                t.conn.activate()
                val body = Bytes.of(ByteArray(1024 * 1024))
                var accepted = 0
                for (i in 0 until 64) {
                    val msg = Text(MessageId(Bytes16.of(ByteArray(16) { i.toByte() })), 0, body)
                    if (!t.conn.enqueue(msg, Priority.TEXT)) break
                    accepted++
                    runCurrent()
                }
                // 32 MiB 上限内最多容纳 31 条 1 MiB 的文字，写循环取走的一条不再计入
                (accepted in 30..32) shouldBe true
                t.conn.state.value shouldBe ConnState.Closed(CloseReason.PeerUnresponsive)
                t.conn.enqueue(text(99), Priority.TEXT) shouldBe false
            }
        }

        test("队列正常清空时，累计发送远超上限也不会关闭") {
            runTest {
                val clock = FakeClock(testScheduler)
                val t = connectionUnderTest(backgroundScope, clock)
                t.conn.activate()
                val body = Bytes.of(ByteArray(1024 * 1024))
                repeat(48) { i ->
                    t.conn.enqueue(Text(MessageId(Bytes16.of(ByteArray(16) { i.toByte() })), 0, body), Priority.TEXT) shouldBe true
                    runCurrent()
                    t.peer.receive().shouldBeInstanceOf<Text>()
                }
                t.conn.state.value shouldBe ConnState.Active
            }
        }
    }

    context("心跳与无响应（18.5、18.6）") {
        test("空闲满 5 s 才发 HEARTBEAT；对方 15 s 无任何帧时恰好在第 15 000 ms 以 PeerUnresponsive 关闭") {
            runTest {
                val clock = FakeClock(testScheduler)
                var rec: RecordingConn? = null
                val t = connectionUnderTest(backgroundScope, clock) { RecordingConn(it, clock).also { r -> rec = r } }
                advance(4_999)
                rec!!.writeTimes shouldBe emptyList()
                advance(1)
                rec!!.writeTimes shouldContainExactly listOf(5_000L)
                t.peer.receive() shouldBe Heartbeat
                advance(9_999)
                t.conn.state.value shouldBe ConnState.Pending
                rec!!.writeTimes shouldContainExactly listOf(5_000L, 10_000L)
                advance(1)
                t.conn.state.value shouldBe ConnState.Closed(CloseReason.PeerUnresponsive)
                clock.monotonicMs() shouldBe 15_000L
            }
        }

        test("持续有数据发出时不发心跳；对方每 10 s 发 1 次心跳时连接保持") {
            runTest {
                val clock = FakeClock(testScheduler)
                var rec: RecordingConn? = null
                val t = connectionUnderTest(backgroundScope, clock) { RecordingConn(it, clock).also { r -> rec = r } }
                t.conn.activate()
                repeat(10) { i ->
                    advance(3_000)
                    t.conn.enqueue(FileChunk(TransferId(Bytes16.of(ByteArray(16))), 0u, i.toULong(), Bytes.of(byteArrayOf(1))), Priority.CONTROL)
                    if (i % 3 == 2) t.peer.send(Heartbeat)
                    runCurrent()
                }
                rec!!.writeTimes shouldContainExactly (1..10).map { it * 3_000L }
                repeat(10) { t.peer.receive().shouldBeInstanceOf<FileChunk>() }
                t.conn.state.value shouldBe ConnState.Active
            }
        }
    }
})
