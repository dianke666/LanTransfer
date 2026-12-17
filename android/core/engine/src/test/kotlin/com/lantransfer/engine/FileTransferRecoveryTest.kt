@file:OptIn(ExperimentalCoroutinesApi::class)

package com.lantransfer.engine

import com.lantransfer.domain.DirRef
import com.lantransfer.domain.Direction
import com.lantransfer.domain.FileState
import com.lantransfer.domain.InterruptInfo
import com.lantransfer.domain.InterruptReason
import com.lantransfer.domain.RecordTime
import com.lantransfer.domain.Settings
import com.lantransfer.domain.SourceRef
import com.lantransfer.domain.TaskState
import com.lantransfer.domain.TempFileSelector
import com.lantransfer.domain.TransferFile
import com.lantransfer.domain.TransferTask
import com.lantransfer.engine.ports.NotifyKey
import com.lantransfer.engine.testing.ConnectBehavior
import com.lantransfer.protocol.Bytes
import com.lantransfer.protocol.Bytes16
import com.lantransfer.protocol.FileAck
import com.lantransfer.protocol.FileChunk
import com.lantransfer.protocol.FileEnd
import com.lantransfer.protocol.FileEntry
import com.lantransfer.protocol.FileOffer
import com.lantransfer.protocol.FileOfferReply
import com.lantransfer.protocol.FileResult
import com.lantransfer.protocol.FileResultStatus
import com.lantransfer.protocol.OfferDecision
import com.lantransfer.protocol.ProtocolMessage
import com.lantransfer.protocol.ResumeFileState
import com.lantransfer.protocol.ResumeFileStatus
import com.lantransfer.protocol.ResumeRequest
import com.lantransfer.protocol.ResumeState
import com.lantransfer.protocol.TransferCancel
import com.lantransfer.protocol.TransferCancelReason
import com.lantransfer.protocol.TransferId
import io.kotest.core.spec.style.FunSpec
import io.kotest.matchers.collections.shouldBeEmpty
import io.kotest.matchers.collections.shouldContain
import io.kotest.matchers.collections.shouldContainExactly
import io.kotest.matchers.nulls.shouldBeNull
import io.kotest.matchers.nulls.shouldNotBeNull
import io.kotest.matchers.shouldBe
import io.kotest.matchers.shouldNotBe
import io.kotest.matchers.types.shouldBeInstanceOf
import io.kotest.matchers.types.shouldBeSameInstanceAs
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.async
import kotlinx.coroutines.awaitCancellation
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.test.StandardTestDispatcher
import kotlinx.coroutines.test.runCurrent
import kotlinx.coroutines.test.runTest
import kotlinx.coroutines.withTimeout

private const val BIG = 8_000_000

private fun sent(r: SendOfferResult): TransferId = r.shouldBeInstanceOf<SendOfferResult.Sent>().id

private fun tid(b: Int) = TransferId(Bytes16.of(ByteArray(16) { b.toByte() }))

/** 让传输进行到接收方写入第一个数据块后断开，双方进入“已中断”。 */
private suspend fun XferWorld.interruptedTransfer(size: Int = BIG): TransferId {
    val id = sent(a.engine.send(b.d.id, listOf(a.file("big", size))))
    b.engine.tasks.first { l -> l.any { it.id == id && it.task.files[0].persisted > 0 } }
    cut()
    a.awaitState(id, TaskState.INTERRUPTED)
    b.awaitState(id, TaskState.INTERRUPTED)
    return id
}

class FileTransferRecoveryTest : FunSpec({
    context("pending_cancel（18.9）") {
        test("取消已中断的任务：本机立即 CANCELLED 并写入 pending_cancel；下次建立 Session 后 2 s 内对方收到取消") {
            runTest {
                val w = XferWorld(this)
                w.autoAccept()
                runCurrent()
                val id = w.interruptedTransfer()
                w.a.engine.cancel(id)
                runCurrent()
                w.a.state(id) shouldBe TaskState.CANCELLED
                w.a.db.pendingCancels().map { it.transferId } shouldContainExactly listOf(id)
                w.b.state(id) shouldBe TaskState.INTERRUPTED
                val t0 = testScheduler.currentTime
                w.a.d.manager.open(Target.Device(w.b.d.id)).shouldBeInstanceOf<OpenResult.Ok>()
                w.b.awaitState(id, TaskState.PEER_CANCELLED)
                (testScheduler.currentTime - t0 <= 2_000) shouldBe true
                w.a.db.pendingCancels().shouldBeEmpty()
                moveTimeBy(5_000)
                w.b.storage.tempRefs.shouldBeEmpty()
            }
        }

        test("已有 Session 时取消已中断的任务：立即送达") {
            runTest {
                val w = XferWorld(this)
                w.autoAccept()
                runCurrent()
                val id = w.interruptedTransfer()
                w.a.d.manager.open(Target.Device(w.b.d.id)).shouldBeInstanceOf<OpenResult.Ok>()
                runCurrent()
                w.a.engine.cancel(id)
                w.b.awaitState(id, TaskState.PEER_CANCELLED)
                w.a.db.pendingCancels().shouldBeEmpty()
            }
        }
    }

    context("E4：提交失败与接收目录") {
        test("提交失败：文件 WRITE_FAILED、任务 INTERRUPTED，临时文件保留；继续时 start = size，重新校验后提交") {
            runTest {
                val w = XferWorld(this)
                w.autoAccept()
                runCurrent()
                w.b.storage.commitFailure = { "被占用" }
                val ref = w.a.file("doc.pdf", 300_000)
                val id = sent(w.a.engine.send(w.b.d.id, listOf(ref)))
                w.b.awaitState(id, TaskState.INTERRUPTED)
                w.a.awaitState(id, TaskState.INTERRUPTED)
                w.b.task(id).interrupt shouldBe InterruptInfo(InterruptReason.WRITE_FAILED, "被占用")
                w.b.task(id).files[0].state shouldBe FileState.WRITE_FAILED
                w.b.storage.length(w.b.storage.tempRefs.single()) shouldBe 300_000L
                w.b.storage.commitFailure = { null }
                w.b.engine.resume(id) shouldBe ResumeResult.Started
                w.b.awaitState(id, TaskState.COMPLETED)
                w.a.awaitState(id, TaskState.COMPLETED)
                w.b.received()["doc.pdf"] shouldBe w.a.content(ref)
            }
        }

        test("接收目录在接受时固定（16.3）：之后修改设置不影响该任务，续传后仍写入原目录") {
            runTest {
                val w = XferWorld(this)
                w.autoAccept()
                runCurrent()
                val id = w.interruptedTransfer()
                val other = DirRef.Path("/other")
                w.b.settings.update { Settings(receiveDirectory = other) }
                w.a.engine.resume(id) shouldBe ResumeResult.Started
                w.b.awaitState(id, TaskState.COMPLETED)
                w.b.received().keys shouldBe setOf("big")
                w.b.storage.filesIn(other).isEmpty() shouldBe true
                w.b.task(id).receiveDir shouldBe DirRef.Default
            }
        }
    }

    context("启动恢复与临时文件清理（17.7、17.9、M3.2）") {
        test("RUNNING / RESUMING → INTERRUPTED(APP_KILLED)，OFFERING / AWAITING_USER → CONNECTION_LOST，已中断的保留原因，终态不变") {
            runTest {
                val w = XferWorld(this)
                runCurrent()
                fun task(id: TransferId, state: TaskState, dir: Direction = Direction.SEND, interrupt: InterruptInfo? = null) = TransferTask(
                    id, w.b.d.id, "B", dir, state, interrupt, if (dir == Direction.RECEIVE) DirRef.Default else null, RecordTime(1, 480), 1,
                    listOf(TransferFile(id, 0, 0, "f", 10, "a/b", null, FileState.WAITING)),
                )
                val ids = (1..6).map { tid(it) }
                w.a.store.save(task(ids[0], TaskState.RUNNING))
                w.a.store.save(task(ids[1], TaskState.RESUMING, Direction.RECEIVE))
                w.a.store.save(task(ids[2], TaskState.OFFERING))
                w.a.store.save(task(ids[3], TaskState.AWAITING_USER, Direction.RECEIVE))
                w.a.store.save(task(ids[4], TaskState.INTERRUPTED, interrupt = InterruptInfo(InterruptReason.PEER_UNRESPONSIVE)))
                w.a.store.save(task(ids[5], TaskState.CANCELLED))
                w.a.engine.restoreOnStartup()
                w.a.store.get(ids[0])!!.interrupt shouldBe InterruptInfo(InterruptReason.APP_KILLED)
                w.a.store.get(ids[1])!!.state shouldBe TaskState.INTERRUPTED
                w.a.store.get(ids[2])!!.state shouldBe TaskState.CONNECTION_LOST
                w.a.store.get(ids[3])!!.state shouldBe TaskState.CONNECTION_LOST
                w.a.store.get(ids[4])!!.interrupt shouldBe InterruptInfo(InterruptReason.PEER_UNRESPONSIVE)
                w.a.store.get(ids[5])!!.state shouldBe TaskState.CANCELLED
                w.a.engine.unfinishedCount().value shouldBe 3
                w.a.state(ids[5]) shouldBe null // 已结束的任务不载入
            }
        }

        test("TempFileJanitor：不属于进行中任务且超过 24 h 未写入的临时文件被删除；恰好 24 h 保留；启动后每 1 h 运行一次") {
            runTest {
                val w = XferWorld(this)
                runCurrent()
                val s = w.a.storage
                val now = w.clock.wallMs()
                val old = s.createTemp(DirRef.Default, tid(1), 0)
                val edge = s.createTemp(DirRef.Default, tid(2), 0)
                val fresh = s.createTemp(DirRef.Default, tid(3), 0)
                s.temp(old)!!.lastWriteUtcMs = now - TempFileSelector.MAX_AGE_MS - 1
                s.temp(edge)!!.lastWriteUtcMs = now - TempFileSelector.MAX_AGE_MS
                s.temp(fresh)!!.lastWriteUtcMs = now - 23 * 3_600_000L
                w.a.engine.restoreOnStartup()
                s.tempRefs shouldContainExactly listOf(edge, fresh)
                moveTimeBy(3_600_000L - 1)
                s.tempRefs shouldContainExactly listOf(edge, fresh)
                moveTimeBy(1)
                s.tempRefs shouldContainExactly listOf(fresh)
                moveTimeBy(3_600_000L)
                s.tempRefs.shouldBeEmpty()
            }
        }

        test("进行中任务的临时文件不被清理") {
            runTest {
                val w = XferWorld(this)
                w.autoAccept()
                runCurrent()
                val id = sent(w.a.engine.send(w.b.d.id, listOf(w.a.file("big", BIG))))
                w.b.engine.tasks.first { l -> l.any { it.id == id && it.task.files[0].persisted > 0 } }
                val temp = w.b.storage.tempRefs.single()
                w.b.storage.temp(temp)!!.lastWriteUtcMs = 0
                w.b.engine.runJanitor()
                w.b.storage.tempRefs shouldContainExactly listOf(temp)
            }
        }

        test("“以 .txt 文件发送”的缓存：发送任务结束后删除；启动时删除不被未结束任务引用的缓存") {
            runTest {
                val w = XferWorld(this)
                w.autoAccept()
                runCurrent()
                val ref = (w.a.cache.write("aa", "文字_1.txt", byteArrayOf(1, 2, 3)) as com.lantransfer.engine.ports.WriteResult.Ok).value
                val stale = (w.a.cache.write("bb", "文字_2.txt", byteArrayOf(4)) as com.lantransfer.engine.ports.WriteResult.Ok).value
                val id = sent(w.a.engine.send(w.b.d.id, listOf(ref)))
                w.a.awaitState(id, TaskState.COMPLETED)
                w.a.cache.owns(ref) shouldBe false
                w.a.cache.owns(stale) shouldBe true
                w.a.engine.restoreOnStartup()
                w.a.cache.list().shouldBeEmpty()
            }
        }
    }

    context("放弃与解除配对（20.5、20.10、Q7）") {
        test("abandonAll：等待确认的接收任务回复 REJECT，传输中的任务发送取消；之后 tasks 为空、未完成数为 0") {
            runTest {
                val w = XferWorld(this)
                runCurrent()
                val waiting = sent(w.a.engine.send(w.b.d.id, listOf(w.a.file("x", 10))))
                w.b.awaitState(waiting, TaskState.AWAITING_USER)
                w.b.d.trust.setAutoAccept(w.a.d.id, true)
                val running = sent(w.a.engine.send(w.b.d.id, listOf(w.a.file("big", BIG))))
                w.b.engine.tasks.first { l -> l.any { it.id == running && it.task.files[0].persisted > 0 } }
                w.b.engine.unfinishedCount().value shouldBe 2
                w.b.engine.abandonAll()
                w.b.engine.tasks.value.shouldBeEmpty()
                w.b.engine.unfinishedCount().value shouldBe 0
                w.b.store.get(waiting)!!.state shouldBe TaskState.REJECTED
                w.b.store.get(running)!!.state shouldBe TaskState.CANCELLED
                w.a.awaitState(waiting, TaskState.REJECTED)
                w.a.awaitState(running, TaskState.PEER_CANCELLED)
                moveTimeBy(5_000)
                w.b.storage.tempRefs.shouldBeEmpty()
            }
        }

        test("abandon 已中断的任务：CANCELLED 并写入 pending_cancel") {
            runTest {
                val w = XferWorld(this)
                w.autoAccept()
                runCurrent()
                val id = w.interruptedTransfer()
                w.b.engine.abandon(id)
                w.b.state(id) shouldBe TaskState.CANCELLED
                w.b.db.pendingCancels().map { it.transferId } shouldContainExactly listOf(id)
            }
        }

        test("cancelPeer：对该对端的全部未结束任务按本机取消处理，对方收到 TRANSFER_CANCEL(UNPAIRED)") {
            runTest {
                val w = XferWorld(this)
                w.autoAccept()
                runCurrent()
                val id = sent(w.a.engine.send(w.b.d.id, listOf(w.a.file("big", BIG))))
                w.b.engine.tasks.first { l -> l.any { it.id == id && it.task.files[0].persisted > 0 } }
                w.a.engine.cancelPeer(w.b.d.id)
                w.a.state(id) shouldBe TaskState.CANCELLED
                w.b.awaitState(id, TaskState.PEER_CANCELLED)
                w.a.store.get(id).shouldNotBeNull().state shouldBe TaskState.CANCELLED
            }
        }

        test("forgetPeer：取消该对端未结束的任务，并把该对端的全部任务（含已结束的）移出 tasks") {
            runTest {
                val w = XferWorld(this)
                w.autoAccept()
                runCurrent()
                val done = sent(w.a.engine.send(w.b.d.id, listOf(w.a.file("small", 10))))
                w.a.awaitState(done, TaskState.COMPLETED)
                val running = sent(w.a.engine.send(w.b.d.id, listOf(w.a.file("big", BIG))))
                w.b.engine.tasks.first { l -> l.any { it.id == running && it.task.files[0].persisted > 0 } }
                w.a.engine.forgetPeer(w.b.d.id)
                w.a.engine.tasks.value.shouldBeEmpty()
                w.a.engine.unfinishedCount().value shouldBe 0
                w.a.store.get(running).shouldNotBeNull().state shouldBe TaskState.CANCELLED
                w.b.awaitState(running, TaskState.PEER_CANCELLED)
            }
        }

        test("TransferTaskView.settled 与引擎对已结束任务的快照一致") {
            runTest {
                val w = XferWorld(this)
                w.autoAccept()
                runCurrent()
                val id = sent(w.a.engine.send(w.b.d.id, listOf(w.a.file("small", 10), w.a.file("empty", 0))))
                w.a.awaitState(id, TaskState.COMPLETED)
                val live = w.a.engine.tasks.value.first { it.id == id }
                TransferTaskView.settled(live.task) shouldBe live
            }
        }
    }

    context("续传计时与前缀哈希（T1、17.10）") {
        test("接收方重算临时文件哈希超过 10 s：10 s 只限制重新建立 Session，续传照常完成") {
            runTest {
                val lag = LaggingDispatcher(StandardTestDispatcher(testScheduler))
                val w = XferWorld(this, bIo = lag)
                w.autoAccept()
                runCurrent()
                val id = w.interruptedTransfer()
                runCurrent()
                // B 下一次读写盘调度（续传时重算临时文件哈希）推迟 15 s
                lag.lagNext(15_000)
                val t0 = testScheduler.currentTime
                w.a.engine.resume(id) shouldBe ResumeResult.Started
                moveTimeTo(t0 + 12_000)
                w.b.state(id) shouldBe TaskState.RESUMING
                w.b.view(id)!!.checkingPrefix shouldBe true
                w.a.state(id) shouldBe TaskState.RESUMING
                w.a.awaitState(id, TaskState.COMPLETED)
                w.b.awaitState(id, TaskState.COMPLETED)
                w.b.received()["big"] shouldBe w.a.content(SourceRef("src:A/big"))
            }
        }

        test("临时文件长度未变时复用写盘协程留下的哈希状态，续传不再从头读临时文件") {
            runTest {
                val w = XferWorld(this)
                w.autoAccept()
                runCurrent()
                val id = w.interruptedTransfer()
                runCurrent()
                val reads = w.b.hooks.openReads
                w.a.engine.resume(id) shouldBe ResumeResult.Started
                w.a.awaitState(id, TaskState.COMPLETED)
                w.b.awaitState(id, TaskState.COMPLETED)
                w.b.hooks.openReads shouldBe reads
                w.b.received()["big"] shouldBe w.a.content(SourceRef("src:A/big"))
            }
        }

        test("Session 建立后对方一直不回 RESUME_STATE：按等待时限回到已中断，保留临时文件") {
            runTest {
                val w = XferWorld(this, timings = TransferTimings(resumeStepMs = 5_000, prefixHashBytesPerSec = Long.MAX_VALUE))
                w.autoAccept()
                runCurrent()
                val id = w.interruptedTransfer()
                runCurrent()
                // B 收到 RESUME_REQUEST 后不处理
                w.b.beforeDispatch = { m -> if (m is ResumeRequest) awaitCancellation() }
                val t0 = testScheduler.currentTime
                w.a.engine.resume(id) shouldBe ResumeResult.Started
                moveTimeTo(t0 + 4_999)
                w.a.state(id) shouldBe TaskState.RESUMING
                moveTimeTo(t0 + 5_000)
                w.a.state(id) shouldBe TaskState.INTERRUPTED
                w.b.storage.tempRefs.size shouldBe 1
            }
        }
    }

    context("写盘协程异常与 ACK 计时（T2、T3）") {
        test("存储端口抛出异常：该文件写入失败、双方已中断，不让进程崩溃；恢复后继续完成") {
            runTest {
                val w = XferWorld(this)
                w.autoAccept()
                runCurrent()
                w.b.hooks.createTempError = { java.io.IOException("磁盘不可用") }
                val ref = w.a.file("doc", 300_000)
                val id = sent(w.a.engine.send(w.b.d.id, listOf(ref)))
                w.b.awaitState(id, TaskState.INTERRUPTED)
                w.a.awaitState(id, TaskState.INTERRUPTED)
                w.b.task(id).files[0].state shouldBe FileState.WRITE_FAILED
                w.b.task(id).interrupt shouldBe InterruptInfo(InterruptReason.WRITE_FAILED, "磁盘不可用")
                w.b.hooks.createTempError = null
                w.a.engine.resume(id) shouldBe ResumeResult.Started
                w.a.awaitState(id, TaskState.COMPLETED)
                w.b.awaitState(id, TaskState.COMPLETED)
                w.b.received()["doc"] shouldBe w.a.content(ref)
            }
        }

        test("数据块的到达间隔落在 FILE_ACK 定时前后：不丢数据块，内容一致，最后确认整个文件") {
            runTest {
                val w = XferWorld(this)
                runCurrent()
                val raw = TestDevice("R", 5, iface("wlan0", 192, 168, 1, 9), w.net, w.clock, backgroundScope)
                raw.trusts(w.b.d)
                w.b.d.trusts(raw)
                w.b.d.trust.setAutoAccept(raw.id, true)
                val s = (raw.manager.open(Target.Device(w.b.d.id)) as OpenResult.Ok).session
                val chunk = 1_000
                val n = 150
                val data = kotlin.random.Random(9).nextBytes(chunk * n)
                val tid = tid(9)
                s.send(FileOffer(tid, listOf(FileEntry("trickle.bin", data.size.toULong(), "a/b"))))
                s.incoming.receive() shouldBe FileOfferReply(tid, OfferDecision.ACCEPT)
                val gaps = longArrayOf(0, 1, 199, 200, 201, 150, 250, 0, 200)
                for (i in 0 until n) {
                    s.send(FileChunk(tid, 0u, (i * chunk).toULong(), Bytes.of(data, i * chunk, chunk)))
                    moveTimeBy(gaps[i % gaps.size])
                }
                val sha = Bytes.of(java.security.MessageDigest.getInstance("SHA-256").digest(data))
                s.send(FileEnd(tid, 0u, sha))
                var last: FileAck? = null
                while (true) {
                    when (val m = s.incoming.receive()) {
                        is FileAck -> last = m
                        is FileResult -> {
                            m.status shouldBe FileResultStatus.COMPLETED
                            break
                        }
                        else -> Unit
                    }
                }
                last.shouldNotBeNull().persisted shouldBe data.size.toULong()
                w.b.received()["trickle.bin"] shouldBe Bytes.of(data)
            }
        }
    }

    context("迟到的提交结果（T5）") {
        test("提交进行中用户取消：任务 CANCELLED，已保存的文件按已完成记录，不被删除") {
            runTest {
                val w = XferWorld(this)
                w.autoAccept()
                runCurrent()
                w.b.hooks.beforeCommit = { temp -> w.b.engine.cancel(w.b.storage.temp(temp)!!.transferId) }
                val ref = w.a.file("doc", 300_000)
                val id = sent(w.a.engine.send(w.b.d.id, listOf(ref)))
                w.b.awaitState(id, TaskState.CANCELLED)
                moveTimeBy(5_000)
                val f = w.b.task(id).files[0]
                f.state shouldBe FileState.COMPLETED
                f.finalName shouldBe "doc"
                w.b.store.get(id).shouldNotBeNull().files[0].state shouldBe FileState.COMPLETED
                w.b.received()["doc"] shouldBe w.a.content(ref)
                w.a.awaitState(id, TaskState.PEER_CANCELLED)
            }
        }

        test("断开时写盘协程还没提交、对方随即续传：续传等旧的写盘协程结束，已提交的文件不再重收") {
            runTest {
                val lag = LaggingDispatcher(StandardTestDispatcher(testScheduler))
                val w = XferWorld(this, bIo = lag)
                w.autoAccept()
                runCurrent()
                // B 的写盘协程每次被唤醒都推迟 5 s：FILE_END 之后的校验与提交在断开、续传开始之后才执行
                lag.lagMs = 5_000
                val ref = w.a.file("doc", 100_000)
                val id = sent(w.a.engine.send(w.b.d.id, listOf(ref)))
                w.b.engine.tasks.first { l -> l.any { it.id == id && it.task.files[0].state == FileState.VERIFYING } }
                w.cut()
                runCurrent()
                lag.lagMs = 0
                w.b.state(id) shouldBe TaskState.INTERRUPTED
                w.a.state(id) shouldBe TaskState.INTERRUPTED
                w.a.engine.resume(id) shouldBe ResumeResult.Started
                runCurrent()
                w.b.state(id) shouldBe TaskState.RESUMING
                w.a.awaitState(id, TaskState.COMPLETED)
                w.b.awaitState(id, TaskState.COMPLETED)
                w.b.received().keys shouldBe setOf("doc")
                w.b.received()["doc"] shouldBe w.a.content(ref)
            }
        }
    }

    context("内存中的已结束任务（T6）") {
        test("只保留最近结束的 settledKept 个任务，未结束的任务全部保留；已结束任务的快照在发布之间复用") {
            runTest {
                val w = XferWorld(this, timings = TransferTimings(settledKept = 3))
                runCurrent()
                val waiting = sent(w.a.engine.send(w.b.d.id, listOf(w.a.file("w", 10))))
                w.b.awaitState(waiting, TaskState.AWAITING_USER)
                w.autoAccept()
                val done = (1..5).map { i ->
                    sent(w.a.engine.send(w.b.d.id, listOf(w.a.file("f$i", 10)))).also {
                        w.a.awaitState(it, TaskState.COMPLETED)
                        w.b.awaitState(it, TaskState.COMPLETED)
                    }
                }
                runCurrent()
                w.a.engine.tasks.value.map { it.id } shouldBe listOf(waiting) + done.takeLast(3)
                w.b.engine.tasks.value.map { it.id } shouldBe listOf(waiting) + done.takeLast(3)
                for (id in done) w.b.store.get(id).shouldNotBeNull().state shouldBe TaskState.COMPLETED
                val kept = w.a.engine.tasks.value.first { it.id == done.last() }
                w.b.engine.reject(waiting)
                w.a.awaitState(waiting, TaskState.REJECTED)
                w.a.engine.tasks.value.map { it.id } shouldBe listOf(waiting) + done.takeLast(2)
                w.a.engine.tasks.value.first { it.id == done.last() } shouldBeSameInstanceAs kept
            }
        }
    }

    context("续传与命令的等待方总会得到结果（T7、T8）") {
        test("连接阶段取消任务：resume 立即返回 NotResumable，不会一直等待") {
            runTest {
                val w = XferWorld(this)
                w.autoAccept()
                runCurrent()
                val id = w.interruptedTransfer()
                runCurrent()
                w.a.d.transport.connectBehavior = { ConnectBehavior.Hang }
                val r = backgroundScope.async { w.a.engine.resume(id) }
                runCurrent()
                w.a.state(id) shouldBe TaskState.RESUMING
                w.a.engine.cancel(id)
                runCurrent()
                r.isCompleted shouldBe true
                r.await() shouldBe ResumeResult.NotResumable
                w.a.state(id) shouldBe TaskState.CANCELLED
            }
        }

        test("连接阶段 10 s 到期：resume 返回 ConnectFailed，任务保持已中断（17.10）") {
            runTest {
                val w = XferWorld(this)
                w.autoAccept()
                runCurrent()
                val id = w.interruptedTransfer()
                runCurrent()
                w.a.d.transport.connectBehavior = { ConnectBehavior.Hang }
                val t0 = testScheduler.currentTime
                w.a.engine.resume(id).shouldBeInstanceOf<ResumeResult.ConnectFailed>()
                (testScheduler.currentTime - t0 <= 10_000) shouldBe true
                w.a.state(id) shouldBe TaskState.INTERRUPTED
            }
        }

        test("处理命令时端口抛出异常（含非 RuntimeException）：restoreOnStartup、abandon、cancelPeer、forgetPeer 照常返回，引擎继续工作") {
            runTest {
                val w = XferWorld(this)
                w.autoAccept()
                runCurrent()
                w.a.faults.unfinishedError = java.io.IOException("数据库不可读")
                withTimeout(5_000) { w.a.engine.restoreOnStartup() }
                w.a.faults.unfinishedError = null
                val ids = (1..3).map { w.interruptedTransfer().also { runCurrent() } }
                w.a.faults.pendingCancelError = IllegalStateException("pending_cancel 写入异常")
                withTimeout(5_000) { w.a.engine.abandon(ids[0]) }
                withTimeout(5_000) { w.a.engine.cancelPeer(w.b.d.id) }
                withTimeout(5_000) { w.a.engine.forgetPeer(w.b.d.id) }
                w.a.faults.pendingCancelError = null
                withTimeout(5_000) { w.a.engine.abandonAll() }
                w.a.engine.tasks.value.shouldBeEmpty()
                val ref = w.a.file("after", 1_000)
                val id = sent(w.a.engine.send(w.b.d.id, listOf(ref)))
                w.a.awaitState(id, TaskState.COMPLETED)
            }
        }
    }

    context("Session 关闭与它之前收到的消息（S3）") {
        test("分发器还没处理完最后的 FILE_RESULT 时连接已关闭：关闭在消息之后生效，任务完成而不是已中断") {
            runTest {
                val w = XferWorld(this)
                w.autoAccept()
                runCurrent()
                val release = CompletableDeferred<Unit>()
                val held = CompletableDeferred<Unit>()
                w.a.beforeDispatch = { m ->
                    if (m is FileResult) {
                        held.complete(Unit)
                        release.await()
                    }
                }
                val ref = w.a.file("doc", 100_000)
                val id = sent(w.a.engine.send(w.b.d.id, listOf(ref)))
                held.await()
                w.cut()
                moveTimeBy(1_000)
                w.a.d.manager.session(w.b.d.id).shouldBeNull()
                w.a.state(id) shouldBe TaskState.RUNNING
                release.complete(Unit)
                w.a.awaitState(id, TaskState.COMPLETED)
                runCurrent()
                w.a.state(id) shouldBe TaskState.COMPLETED
            }
        }

        test("Session 关闭之后才分发到的 FILE_OFFER 不创建任务") {
            runTest {
                val w = XferWorld(this)
                runCurrent()
                val raw = TestDevice("R", 5, iface("wlan0", 192, 168, 1, 9), w.net, w.clock, backgroundScope)
                raw.trusts(w.b.d)
                w.b.d.trusts(raw)
                val release = CompletableDeferred<Unit>()
                w.b.beforeDispatch = { m -> if (m is FileOffer) release.await() }
                val s = (raw.manager.open(Target.Device(w.b.d.id)) as OpenResult.Ok).session
                val tid = tid(8)
                s.send(FileOffer(tid, listOf(FileEntry("x", 10u, "a/b"))))
                runCurrent()
                w.cut()
                moveTimeBy(1_000)
                w.b.d.manager.session(raw.id).shouldBeNull()
                release.complete(Unit)
                runCurrent()
                w.b.view(tid).shouldBeNull()
                w.b.store.get(tid).shouldBeNull()
            }
        }
    }

    context("删除会话的引擎部分（D8）") {
        test("forgetPeer 删除该对端任务的临时文件、撤销它们的系统通知；已收到的文件保留") {
            runTest {
                val w = XferWorld(this)
                w.autoAccept()
                w.b.lifecycle.setBackground(true)
                runCurrent()
                val done = sent(w.a.engine.send(w.b.d.id, listOf(w.a.file("small", 10))))
                w.b.awaitState(done, TaskState.COMPLETED)
                val id = w.interruptedTransfer()
                runCurrent()
                w.b.notifier.active.keys shouldContain NotifyKey.File(done, 0)
                w.b.notifier.active.keys shouldContain NotifyKey.Transfer(id)
                w.b.storage.tempRefs.size shouldBe 1
                w.b.engine.forgetPeer(w.a.d.id)
                moveTimeBy(5_000)
                w.b.engine.tasks.value.shouldBeEmpty()
                w.b.storage.tempRefs.shouldBeEmpty()
                w.b.notifier.active.keys.filter { k -> k == NotifyKey.Transfer(id) || k == NotifyKey.File(done, 0) || k == NotifyKey.Transfer(done) }.shouldBeEmpty()
                w.b.received().keys shouldContain "small"
            }
        }

        test("R7：已移出内存（T6）的任务的通知同样在 forgetPeer 时撤销") {
            runTest {
                val w = XferWorld(this, timings = TransferTimings(settledKept = 1))
                w.autoAccept()
                w.b.lifecycle.setBackground(true)
                runCurrent()
                val done = (1..3).map { i ->
                    sent(w.a.engine.send(w.b.d.id, listOf(w.a.file("f$i", 10)))).also { w.b.awaitState(it, TaskState.COMPLETED) }
                }
                runCurrent()
                w.b.view(done[0]).shouldBeNull() // 已移出内存
                w.b.notifier.active.keys shouldContain NotifyKey.File(done[0], 0)
                w.b.engine.forgetPeer(w.a.d.id)
                runCurrent()
                done.forEach { w.b.notifier.active.keys.contains(NotifyKey.File(it, 0)) shouldBe false }
            }
        }
    }

    context("AU-D17：改名之后、记为完成之前进程被结束") {
        test("改名前已把最终名称写进任务记录；续传时找回已改名的文件，不再重收，也不另存为 name (1)") {
            runTest {
                val w = XferWorld(this)
                w.autoAccept()
                runCurrent()
                var plannedInStore: String? = null
                var armed = true
                w.b.storage.afterCommit = { _, _ ->
                    if (armed) {
                        armed = false
                        plannedInStore = w.b.store.unfinished().single().files.single().finalName
                        throw java.io.IOException("进程被结束")
                    }
                }
                val id = sent(w.a.engine.send(w.b.d.id, listOf(w.a.file("report.pdf", 5_000))))
                w.b.awaitState(id, TaskState.INTERRUPTED)
                // 改名已完成、任务没有记为完成：与改名之后进程被结束时数据库中的状态相同
                plannedInStore shouldBe "report.pdf"
                w.b.storage.filesIn(DirRef.Default).keys shouldBe setOf("report.pdf")
                w.b.view(id).shouldNotBeNull().task.files.single().state shouldNotBe FileState.COMPLETED

                w.b.engine.resume(id) shouldBe ResumeResult.Started
                w.b.awaitState(id, TaskState.COMPLETED)
                w.a.awaitState(id, TaskState.COMPLETED)
                w.b.storage.filesIn(DirRef.Default).keys shouldBe setOf("report.pdf")
                val f = w.b.view(id).shouldNotBeNull().task.files.single()
                f.finalName shouldBe "report.pdf"
                f.storedRef.shouldNotBeNull()
            }
        }
    }

    context("RV-D1：临时文件就是最终文件（MediaStore）") {
        for (providerRenames in listOf(false, true)) {
            test("续传按临时引用找回已提交的文件（MediaProvider 自行改名：$providerRenames）") {
                runTest {
                    val w = XferWorld(this)
                    w.autoAccept()
                    runCurrent()
                    w.b.storage.tempIsFinal = true
                    // 应用看不到其他来源的同名文件，MediaProvider 自行改名
                    if (providerRenames) w.b.storage.rename = { it.replace(".pdf", " (1).pdf") }
                    var armed = true
                    w.b.storage.afterCommit = { _, _ ->
                        if (armed) {
                            armed = false
                            throw java.io.IOException("进程被结束")
                        }
                    }
                    val id = sent(w.a.engine.send(w.b.d.id, listOf(w.a.file("report.pdf", 5_000))))
                    w.b.awaitState(id, TaskState.INTERRUPTED)
                    val temp = w.b.view(id).shouldNotBeNull().task.files.single().tempRef.shouldNotBeNull()
                    val expected = if (providerRenames) "report (1).pdf" else "report.pdf"
                    w.b.storage.filesIn(DirRef.Default).keys shouldBe setOf(expected)

                    w.b.engine.resume(id) shouldBe ResumeResult.Started
                    w.b.awaitState(id, TaskState.COMPLETED)
                    w.a.awaitState(id, TaskState.COMPLETED)
                    // 只有一个文件，记录的是实际名称，引用就是临时引用（没有再提交一次）
                    w.b.storage.filesIn(DirRef.Default).keys shouldBe setOf(expected)
                    val f = w.b.view(id).shouldNotBeNull().task.files.single()
                    f.finalName shouldBe expected
                    f.storedRef?.value shouldBe temp.value
                }
            }
        }
    }

    context("RV-D2：提交失败后，续传不认领无关的同名文件") {
        test("提交失败、临时文件被清理后，另一个同名同大小的文件不会被当作已接收") {
            runTest {
                val w = XferWorld(this)
                w.autoAccept()
                runCurrent()
                var fail = true
                w.b.storage.commitFailure = { if (fail) "文件被占用".also { fail = false } else null }
                val src = w.a.file("report.pdf", 5_000)
                val id = sent(w.a.engine.send(w.b.d.id, listOf(src)))
                w.b.awaitState(id, TaskState.INTERRUPTED)
                val temp = w.b.view(id).shouldNotBeNull().task.files.single().tempRef.shouldNotBeNull()
                // 之后另一个任务以同名、同大小保存了别的内容；旧的临时文件被 24 h 清理删除
                val other = Bytes.of(ByteArray(5_000) { 0x55 })
                w.b.storage.putFile(DirRef.Default, "report.pdf", other)
                w.b.storage.removeTemp(temp)

                w.b.engine.resume(id) shouldBe ResumeResult.Started
                w.b.awaitState(id, TaskState.COMPLETED)
                val files = w.b.storage.filesIn(DirRef.Default)
                files["report.pdf"] shouldBe other
                files["report (1).pdf"] shouldBe w.a.content(src)
                w.b.view(id).shouldNotBeNull().task.files.single().finalName shouldBe "report (1).pdf"
            }
        }
    }

    context("AU-L19：重用已移出内存的任务的 transfer_id") {
        test("对方用已结束任务的 transfer_id 发来新的 Offer：忽略，数据库中的旧记录不变") {
            runTest {
                val w = XferWorld(this, timings = TransferTimings(settledKept = 1))
                w.autoAccept()
                runCurrent()
                val done = (1..3).map { i ->
                    sent(w.a.engine.send(w.b.d.id, listOf(w.a.file("f$i", 10)))).also { w.b.awaitState(it, TaskState.COMPLETED) }
                }
                runCurrent()
                w.b.view(done[0]).shouldBeNull() // 已移出内存
                val before = w.b.store.get(done[0]).shouldNotBeNull()
                val s = w.a.d.manager.session(w.b.d.id).shouldNotBeNull()
                s.send(FileOffer(done[0], listOf(FileEntry("evil.bin", 5u, "a/b"))))
                runCurrent()
                w.b.view(done[0]).shouldBeNull()
                w.b.store.get(done[0]) shouldBe before
            }
        }
    }

    context("R6：已移出内存的任务收到续传请求") {
        test("本机作为接收方已完成的任务：按 TaskStore 的记录回复全部已结束的 RESUME_STATE；不是该任务的对端时回复 UNKNOWN_TRANSFER") {
            runTest {
                val w = XferWorld(this, timings = TransferTimings(settledKept = 1))
                w.autoAccept()
                runCurrent()
                val done = (1..3).map { i ->
                    sent(w.a.engine.send(w.b.d.id, listOf(w.a.file("f$i", 10)))).also {
                        w.a.awaitState(it, TaskState.COMPLETED)
                        w.b.awaitState(it, TaskState.COMPLETED)
                    }
                }
                runCurrent()
                w.b.view(done[0]).shouldBeNull()
                val got = CompletableDeferred<ProtocolMessage>()
                w.a.beforeDispatch = { m -> if (m is ResumeState || m is TransferCancel) got.complete(m) }
                w.a.d.manager.session(w.b.d.id).shouldNotBeNull().send(ResumeRequest(done[0]))
                got.await() shouldBe ResumeState(done[0], listOf(ResumeFileState(0u, ResumeFileStatus.COMPLETED, 0u)))
                // 其他设备不能借用这条记录
                val raw = TestDevice("R", 5, iface("wlan0", 192, 168, 1, 9), w.net, w.clock, backgroundScope)
                raw.trusts(w.b.d)
                w.b.d.trusts(raw)
                val s = (raw.manager.open(Target.Device(w.b.d.id)) as OpenResult.Ok).session
                s.send(ResumeRequest(done[0]))
                s.incoming.receive() shouldBe TransferCancel(done[0], TransferCancelReason.UNKNOWN_TRANSFER)
            }
        }
    }

    context("R8：端口抛出 CancellationException") {
        test("scope 仍在运行时按这一条命令失败处理：abandon 照常返回，引擎继续工作") {
            runTest {
                val w = XferWorld(this)
                w.autoAccept()
                runCurrent()
                val id = w.interruptedTransfer()
                runCurrent()
                w.a.faults.pendingCancelError = CancellationException("port")
                withTimeout(5_000) { w.a.engine.abandon(id) }
                w.a.faults.pendingCancelError = null
                val next = sent(withTimeout(5_000) { w.a.engine.send(w.b.d.id, listOf(w.a.file("after", 1_000))) })
                w.a.awaitState(next, TaskState.COMPLETED)
            }
        }
    }
})
