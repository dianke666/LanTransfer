@file:OptIn(ExperimentalCoroutinesApi::class)

package com.lantransfer.engine

import com.lantransfer.domain.DirRef
import com.lantransfer.domain.FileState
import com.lantransfer.domain.InterruptReason
import com.lantransfer.domain.SourceRef
import com.lantransfer.domain.TaskState
import com.lantransfer.engine.ports.CommitResult
import com.lantransfer.protocol.Bytes
import com.lantransfer.protocol.Bytes16
import com.lantransfer.protocol.FileChunk
import com.lantransfer.protocol.FileEntry
import com.lantransfer.protocol.FileOffer
import com.lantransfer.protocol.FileOfferReply
import com.lantransfer.protocol.FileResult
import com.lantransfer.protocol.FileResultStatus
import com.lantransfer.protocol.OfferDecision
import com.lantransfer.protocol.ProtocolConstants
import com.lantransfer.protocol.ProtocolMessage
import com.lantransfer.protocol.ResumeAction
import com.lantransfer.protocol.ResumeFilePlan
import com.lantransfer.protocol.ResumePlan
import com.lantransfer.protocol.ResumeRequest
import com.lantransfer.protocol.ResumeState
import com.lantransfer.protocol.TransferCancel
import com.lantransfer.protocol.TransferCancelReason
import com.lantransfer.protocol.TransferId
import io.kotest.core.spec.style.FunSpec
import io.kotest.matchers.collections.shouldBeEmpty
import io.kotest.matchers.maps.shouldBeEmpty
import io.kotest.matchers.nulls.shouldBeNull
import io.kotest.matchers.nulls.shouldNotBeNull
import io.kotest.matchers.shouldBe
import io.kotest.matchers.shouldNotBe
import io.kotest.matchers.types.shouldBeInstanceOf
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.test.runCurrent
import kotlinx.coroutines.test.runTest

private fun sentId(r: SendOfferResult): TransferId = r.shouldBeInstanceOf<SendOfferResult.Sent>().id

/** 足够大，使测试协程在传输进行中就能观察到第一个数据块（内存网络没有延迟）。 */
private const val BIG = 8_000_000

class FileTransferEngineTest : FunSpec({
    context("收发主流程（14、15、16）") {
        test("接收方确认后逐个文件传输（含 0 字节与跨多块的文件），两端完成且内容逐字节一致") {
            runTest {
                val w = XferWorld(this)
                runCurrent()
                val refs = listOf(w.a.file("empty.bin", 0), w.a.file("small.txt", 1000), w.a.file("big.dat", 700_000))
                val id = sentId(w.a.engine.send(w.b.d.id, refs))
                w.a.state(id) shouldBe TaskState.OFFERING
                w.b.awaitState(id, TaskState.AWAITING_USER)
                w.b.received().shouldBeEmpty()
                w.b.engine.accept(id)
                w.a.awaitState(id, TaskState.COMPLETED)
                w.b.awaitState(id, TaskState.COMPLETED)
                val got = w.b.received()
                got.keys shouldBe setOf("empty.bin", "small.txt", "big.dat")
                for (r in refs) got[w.a.content(r).let { w.a.sources.entry(r)!!.name }] shouldBe w.a.content(r)
                w.a.task(id).files.map { it.state } shouldBe List(3) { FileState.COMPLETED }
                w.b.task(id).files.map { it.state } shouldBe List(3) { FileState.COMPLETED }
                w.a.task(id).files.map { it.persisted } shouldBe listOf(0L, 1000L, 700_000L)
                w.b.storage.tempRefs.shouldBeEmpty()
                w.a.view(id)!!.progress.percent shouldBe 100
                w.b.store.get(id).shouldNotBeNull().state shouldBe TaskState.COMPLETED
                w.a.engine.unfinishedCount().value shouldBe 0
            }
        }

        test("自动接收（15.2）：不出现确认，直接接收") {
            runTest {
                val w = XferWorld(this)
                w.autoAccept()
                runCurrent()
                val id = sentId(w.a.engine.send(w.b.d.id, listOf(w.a.file("x", 5000))))
                w.b.awaitState(id, TaskState.COMPLETED)
                w.b.received()["x"] shouldBe w.a.content(w.a.task(id).files[0].sourceRef!!)
            }
        }

        test("拒绝（15.3）：双方 REJECTED，不创建任何文件") {
            runTest {
                val w = XferWorld(this)
                runCurrent()
                val id = sentId(w.a.engine.send(w.b.d.id, listOf(w.a.file("x", 10))))
                w.b.awaitState(id, TaskState.AWAITING_USER)
                w.b.engine.reject(id)
                w.a.awaitState(id, TaskState.REJECTED)
                w.b.state(id) shouldBe TaskState.REJECTED
                w.b.received().shouldBeEmpty()
                w.b.storage.tempRefs.shouldBeEmpty()
            }
        }

        test("接收方 60 s 未响应：59 999 ms 仍在等待，60 000 ms 双方 NO_RESPONSE（15.4）") {
            runTest {
                val w = XferWorld(this)
                runCurrent()
                val id = sentId(w.a.engine.send(w.b.d.id, listOf(w.a.file("x", 10))))
                w.b.awaitState(id, TaskState.AWAITING_USER)
                val t0 = testScheduler.currentTime
                moveTimeTo(t0 + 59_999)
                w.b.state(id) shouldBe TaskState.AWAITING_USER
                moveTimeTo(t0 + 60_000)
                w.b.state(id) shouldBe TaskState.NO_RESPONSE
                w.a.awaitState(id, TaskState.NO_RESPONSE)
            }
        }

        test("发送方保底 65 s：对方始终不回复时 65 000 ms 结束为 NO_RESPONSE") {
            runTest {
                val w = XferWorld(this, bDispatch = false)
                runCurrent()
                val id = sentId(w.a.engine.send(w.b.d.id, listOf(w.a.file("x", 10))))
                val t1 = testScheduler.currentTime
                moveTimeTo(t1 + 64_999)
                w.a.state(id) shouldBe TaskState.OFFERING
                moveTimeTo(t1 + 65_000)
                w.a.state(id) shouldBe TaskState.NO_RESPONSE
            }
        }

        test("预检：空间不足 → NO_SPACE，目录不可用 → CANNOT_SAVE（15.5、15.7）") {
            runTest {
                val w = XferWorld(this)
                runCurrent()
                w.b.storage.dir(DirRef.Default).freeSpace = 99
                val id1 = sentId(w.a.engine.send(w.b.d.id, listOf(w.a.file("x", 100))))
                w.a.awaitState(id1, TaskState.NO_SPACE)
                w.b.state(id1) shouldBe TaskState.NO_SPACE
                w.b.storage.dir(DirRef.Default).freeSpace = null
                w.b.storage.dir(DirRef.Default).creatable = false
                val id2 = sentId(w.a.engine.send(w.b.d.id, listOf(w.a.file("y", 100))))
                w.a.awaitState(id2, TaskState.CANNOT_SAVE)
                w.b.state(id2) shouldBe TaskState.CANNOT_SAVE
            }
        }

        test("AU-L2：发送方文件名中的孤立代理项替换为 U+FFFD，Offer 照常发出") {
            runTest {
                val w = XferWorld(this)
                runCurrent()
                val ref = SourceRef("src:A/bad")
                w.a.sources.put(ref, "a\uD800b.txt", Bytes.of(ByteArray(5) { 1 }))
                val id = sentId(w.a.engine.send(w.b.d.id, listOf(ref)))
                w.b.awaitState(id, TaskState.AWAITING_USER)
                w.b.task(id).files.single().originalName shouldBe "a\uFFFDb.txt"
                w.a.task(id).files.single().originalName shouldBe "a\uFFFDb.txt"
            }
        }

        test("AU-M4：同一对端等待确认的任务达到上限后，新的 Offer 直接被拒绝，接收方不建任务") {
            runTest {
                val w = XferWorld(this)
                runCurrent()
                val limit = FileTransferEngine.MAX_UNFINISHED_RECEIVES_PER_PEER
                val ids = (0 until limit).map { i -> sentId(w.a.engine.send(w.b.d.id, listOf(w.a.file("f$i", 10)))) }
                for (id in ids) w.b.awaitState(id, TaskState.AWAITING_USER)
                val extra = sentId(w.a.engine.send(w.b.d.id, listOf(w.a.file("extra", 10))))
                w.a.awaitState(extra, TaskState.REJECTED)
                w.b.state(extra) shouldBe null
                w.b.store.get(extra) shouldBe null
                // 处理掉一个之后又可以接收新的 Offer
                w.b.engine.reject(ids[0])
                runCurrent()
                val next = sentId(w.a.engine.send(w.b.d.id, listOf(w.a.file("next", 10))))
                w.b.awaitState(next, TaskState.AWAITING_USER)
            }
        }

        test("RV-M2：已中断的接收任务计入每个对端的上限") {
            runTest {
                val w = XferWorld(this)
                w.autoAccept()
                runCurrent()
                val big = sentId(w.a.engine.send(w.b.d.id, listOf(w.a.file("big", 8_000_000))))
                w.b.engine.tasks.first { l -> l.any { it.id == big && it.task.files[0].persisted > 0 } }
                w.cut()
                w.b.awaitState(big, TaskState.INTERRUPTED)
                w.b.d.trust.setAutoAccept(w.a.d.id, false)
                val ids = (1 until FileTransferEngine.MAX_UNFINISHED_RECEIVES_PER_PEER).map { i -> sentId(w.a.engine.send(w.b.d.id, listOf(w.a.file("f$i", 10)))) }
                for (id in ids) w.b.awaitState(id, TaskState.AWAITING_USER)
                val extra = sentId(w.a.engine.send(w.b.d.id, listOf(w.a.file("extra", 10))))
                w.a.awaitState(extra, TaskState.REJECTED)
                w.b.state(extra) shouldBe null
                w.b.store.get(extra) shouldBe null
            }
        }

        test("RV-M2：每个对端每分钟最多新建 30 个接收任务，发完立即取消也计数") {
            runTest {
                val w = XferWorld(this)
                runCurrent()
                repeat(FileTransferEngine.MAX_NEW_RECEIVES_PER_WINDOW) { i ->
                    val id = sentId(w.a.engine.send(w.b.d.id, listOf(w.a.file("f$i", 10))))
                    w.b.awaitState(id, TaskState.AWAITING_USER)
                    w.a.engine.cancel(id)
                    w.b.awaitState(id, TaskState.PEER_CANCELLED)
                }
                val extra = sentId(w.a.engine.send(w.b.d.id, listOf(w.a.file("extra", 10))))
                w.a.awaitState(extra, TaskState.REJECTED)
                w.b.state(extra) shouldBe null
                w.b.store.get(extra) shouldBe null
                // 一分钟之后又可以接收
                testScheduler.advanceTimeBy(FileTransferEngine.NEW_RECEIVE_WINDOW_MS)
                runCurrent()
                val next = sentId(w.a.engine.send(w.b.d.id, listOf(w.a.file("next", 10))))
                w.b.awaitState(next, TaskState.AWAITING_USER)
            }
        }

        test("AU-M4：同一原因的预检拒绝每个对端每 60 s 只记录 1 个，其余只回复") {
            runTest {
                val w = XferWorld(this)
                runCurrent()
                w.b.storage.dir(DirRef.Default).freeSpace = 1
                val first = sentId(w.a.engine.send(w.b.d.id, listOf(w.a.file("a", 100))))
                w.a.awaitState(first, TaskState.NO_SPACE)
                val second = sentId(w.a.engine.send(w.b.d.id, listOf(w.a.file("b", 100))))
                w.a.awaitState(second, TaskState.NO_SPACE)
                w.b.state(first) shouldBe TaskState.NO_SPACE
                w.b.state(second) shouldBe null
                w.b.store.get(second) shouldBe null
                testScheduler.advanceTimeBy(FileTransferEngine.PRECHECK_RECORD_INTERVAL_MS)
                runCurrent()
                val third = sentId(w.a.engine.send(w.b.d.id, listOf(w.a.file("c", 100))))
                w.a.awaitState(third, TaskState.NO_SPACE)
                w.b.state(third) shouldBe TaskState.NO_SPACE
            }
        }

        test("超过 1000 个文件整批拒绝；1000 个可以（14.8）") {
            runTest {
                val w = XferWorld(this)
                w.autoAccept()
                runCurrent()
                val many = (0 until 1001).map { w.a.file("f$it", 0) }
                w.a.engine.send(w.b.d.id, many) shouldBe SendOfferResult.TooMany
                val id = sentId(w.a.engine.send(w.b.d.id, many.take(1000)))
                w.b.awaitState(id, TaskState.COMPLETED)
                w.b.received().size shouldBe 1000
            }
        }

        test("文件夹与无法读取的源文件不发送 Offer（14.9）；无法建立 Session 时保留列表（14.10）") {
            runTest {
                val w = XferWorld(this)
                runCurrent()
                val dir = com.lantransfer.domain.SourceRef("src:dir")
                w.a.sources.putDirectory(dir, "folder")
                w.a.engine.send(w.b.d.id, listOf(dir)) shouldBe SendOfferResult.Unreadable(listOf(dir))
                w.a.engine.send(deviceIdOf(9), listOf(w.a.file("x", 1))) shouldBe SendOfferResult.ConnectFailed(OpenFailure.Unreachable)
                w.a.engine.tasks.value.shouldBeEmpty()
            }
        }
    }

    context("取消、失败与中断（14.7、17.2、17.3、17.6、18.2、18.3、18.7）") {
        test("RV-D4：选定名称之后该名称被占用，改用最小的序号；名称查询与改名结果不一致时不空转") {
            runTest {
                val w = XferWorld(this)
                w.autoAccept()
                runCurrent()
                // 1) 选定 a.txt 之后、改名之前，另一个来源占用了 a.txt：改用 a (1).txt，不跳到 a (2).txt
                var armed = true
                w.b.hooks.beforeCommit = { if (armed) { armed = false; w.b.storage.putFile(DirRef.Default, "a.txt", Bytes.of(byteArrayOf(1))) } }
                val first = sentId(w.a.engine.send(w.b.d.id, listOf(w.a.file("a.txt", 100))))
                w.b.awaitState(first, TaskState.COMPLETED)
                w.b.task(first).files.single().finalName shouldBe "a (1).txt"
                // 2) exists 总说名称可用、改名却总说被占用：逐个换序号，不在同一个名称上重试 256 次
                w.b.hooks.beforeCommit = null
                val tried = mutableListOf<String>()
                w.b.hooks.existsOverride = { false }
                w.b.hooks.commitAsOverride = { name -> tried += name; if (name == "b (3).txt") null else CommitResult.NameTaken }
                val second = sentId(w.a.engine.send(w.b.d.id, listOf(w.a.file("b.txt", 100))))
                w.b.awaitState(second, TaskState.COMPLETED)
                tried shouldBe listOf("b.txt", "b (1).txt", "b (2).txt", "b (3).txt")
                w.b.task(second).files.single().finalName shouldBe "b (3).txt"
            }
        }

        test("RV-D3：校验期间本机取消，文件不再提交，接收目录中没有这个文件") {
            runTest {
                val w = XferWorld(this)
                w.autoAccept()
                runCurrent()
                var armed = true
                // 写盘协程已校验通过、正在选定最终名称时，用户取消。任务 ID 从 B 自己的任务列表取，
                // 不依赖 A 端 send 返回的 ID（Windows 侧 B 可能先走到这里）
                w.b.hooks.beforeExists = { if (armed) { armed = false; w.b.engine.cancel(w.b.engine.tasks.value.single().task.transferId) } }
                val id = sentId(w.a.engine.send(w.b.d.id, listOf(w.a.file("a.txt", 1_000))))
                w.b.awaitState(id, TaskState.CANCELLED)
                w.a.awaitState(id, TaskState.PEER_CANCELLED)
                runCurrent()
                w.b.storage.filesIn(DirRef.Default).keys shouldBe emptySet()
                w.b.storage.tempRefs shouldBe emptyList()
                w.b.task(id).files.single().state shouldNotBe FileState.COMPLETED
            }
        }

        test("发送方在传输中取消：本机 CANCELLED，对方 PEER_CANCELLED 并删除未完成文件的临时文件") {
            runTest {
                val w = XferWorld(this)
                w.autoAccept()
                runCurrent()
                val id = sentId(w.a.engine.send(w.b.d.id, listOf(w.a.file("big", BIG))))
                w.b.engine.tasks.first { l -> l.any { it.id == id && it.task.files[0].persisted > 0 } }
                w.a.engine.cancel(id)
                w.a.awaitState(id, TaskState.CANCELLED)
                w.b.awaitState(id, TaskState.PEER_CANCELLED)
                moveTimeBy(100)
                w.b.storage.tempRefs.shouldBeEmpty()
                w.b.received().shouldBeEmpty()
            }
        }

        test("接收方取消：对方 PEER_CANCELLED，本机 5 s 内删除临时文件、保留已完成的文件") {
            runTest {
                val w = XferWorld(this)
                w.autoAccept()
                runCurrent()
                val id = sentId(w.a.engine.send(w.b.d.id, listOf(w.a.file("done", 10), w.a.file("big", BIG))))
                w.b.engine.tasks.first { l -> l.any { it.id == id && it.task.files[1].persisted > 0 } }
                w.b.engine.cancel(id)
                w.b.awaitState(id, TaskState.CANCELLED)
                w.a.awaitState(id, TaskState.PEER_CANCELLED)
                moveTimeBy(5_000)
                w.b.storage.tempRefs.shouldBeEmpty()
                w.b.received().keys shouldBe setOf("done")
            }
        }

        test("源文件读取失败：该文件 READ_FAILED，继续下一个文件，任务完成（14.7）") {
            runTest {
                val w = XferWorld(this)
                w.autoAccept()
                runCurrent()
                val bad = w.a.file("bad", 500_000)
                w.a.sources.entry(bad)!!.failAt = 200_000
                val good = w.a.file("good", 1000)
                val id = sentId(w.a.engine.send(w.b.d.id, listOf(bad, good)))
                w.a.awaitState(id, TaskState.COMPLETED)
                w.b.awaitState(id, TaskState.COMPLETED)
                w.a.task(id).files.map { it.state } shouldBe listOf(FileState.READ_FAILED, FileState.COMPLETED)
                w.b.task(id).files.map { it.state } shouldBe listOf(FileState.READ_FAILED, FileState.COMPLETED)
                w.b.received().keys shouldBe setOf("good")
                w.b.storage.tempRefs.shouldBeEmpty()
            }
        }

        test("内容与 Offer 不符（源文件在发出 Offer 后变化）：CHECKSUM_FAILED，删除临时文件，继续下一个文件（17.2）") {
            runTest {
                val w = XferWorld(this)
                runCurrent()
                val longer = w.a.file("longer", 1000)
                val shorter = w.a.file("shorter", 1000)
                val ok = w.a.file("ok", 10)
                val id = sentId(w.a.engine.send(w.b.d.id, listOf(longer, shorter, ok)))
                w.a.sources.modify(longer, Bytes.of(ByteArray(1500) { 1 }), 1)
                w.a.sources.modify(shorter, Bytes.of(ByteArray(10) { 2 }), 1)
                w.b.awaitState(id, TaskState.AWAITING_USER)
                w.b.engine.accept(id)
                w.a.awaitState(id, TaskState.COMPLETED)
                w.b.awaitState(id, TaskState.COMPLETED)
                w.a.task(id).files.map { it.state } shouldBe listOf(FileState.CHECKSUM_FAILED, FileState.CHECKSUM_FAILED, FileState.COMPLETED)
                w.b.task(id).files.map { it.state } shouldBe listOf(FileState.CHECKSUM_FAILED, FileState.CHECKSUM_FAILED, FileState.COMPLETED)
                w.b.received().keys shouldBe setOf("ok")
                moveTimeBy(100)
                w.b.storage.tempRefs.shouldBeEmpty()
            }
        }

        test("已接收字节数超过声明的 size：CHECKSUM_FAILED，超出的数据不写盘，继续下一个文件（17.2）") {
            runTest {
                val w = XferWorld(this)
                runCurrent()
                val writes = java.util.concurrent.ConcurrentLinkedQueue<Pair<String, Long>>()
                w.b.storage.writeFailure = { ref, lengthBefore ->
                    writes += ref.value to lengthBefore
                    null
                }
                val longer = w.a.file("longer", 100_000)
                val ok = w.a.file("ok", 10)
                val id = sentId(w.a.engine.send(w.b.d.id, listOf(longer, ok)))
                w.a.sources.modify(longer, Bytes.of(ByteArray(200_000)), 1)
                w.b.awaitState(id, TaskState.AWAITING_USER)
                w.b.engine.accept(id)
                w.a.awaitState(id, TaskState.COMPLETED)
                w.b.awaitState(id, TaskState.COMPLETED)
                w.a.task(id).files.map { it.state } shouldBe listOf(FileState.CHECKSUM_FAILED, FileState.COMPLETED)
                w.b.task(id).files.map { it.state } shouldBe listOf(FileState.CHECKSUM_FAILED, FileState.COMPLETED)
                // 第 2 个 64 KiB 块会使已接收字节数超过 100 000：在写盘之前判定，第 1 个文件的临时文件至多写过第 1 块
                // （第 1 块可能在写盘前就随删除被丢弃）
                writes.none { it.first.endsWith("-0.part") && it.second > 0 } shouldBe true
                writes.any { it.first.endsWith("-1.part") } shouldBe true
                moveTimeBy(100)
                w.b.storage.tempRefs.shouldBeEmpty()
            }
        }

        test("连接断开：双方 INTERRUPTED 并保留临时文件；发送方点击继续后从接收方已写入处续传并完成（17.3、17.4）") {
            runTest {
                val w = XferWorld(this)
                w.autoAccept()
                runCurrent()
                val ref = w.a.file("big", BIG)
                val id = sentId(w.a.engine.send(w.b.d.id, listOf(ref)))
                w.b.engine.tasks.first { l -> l.any { it.id == id && it.task.files[0].persisted > 0 } }
                w.cut()
                w.a.awaitState(id, TaskState.INTERRUPTED)
                w.b.awaitState(id, TaskState.INTERRUPTED)
                w.a.task(id).interrupt!!.reason shouldBe InterruptReason.PEER_CLOSED
                val temp = w.b.storage.tempRefs.single()
                val partial = w.b.storage.length(temp)!!
                (partial > 0) shouldBe true
                w.a.engine.resume(id) shouldBe ResumeResult.Started
                w.a.awaitState(id, TaskState.COMPLETED)
                w.b.awaitState(id, TaskState.COMPLETED)
                w.b.received()["big"] shouldBe w.a.content(ref)
            }
        }

        test("接收方点击继续同样可以续传；10 s 内无法建立 Session 时保持已中断（17.10）") {
            runTest {
                val w = XferWorld(this)
                w.autoAccept()
                runCurrent()
                val ref = w.a.file("big", BIG)
                val id = sentId(w.a.engine.send(w.b.d.id, listOf(ref)))
                w.b.engine.tasks.first { l -> l.any { it.id == id && it.task.files[0].persisted > 0 } }
                w.cut()
                w.b.awaitState(id, TaskState.INTERRUPTED)
                w.a.awaitState(id, TaskState.INTERRUPTED)
                // B 不知道 A 的地址：无法连接
                w.b.engine.resume(id).shouldBeInstanceOf<ResumeResult.ConnectFailed>()
                w.b.state(id) shouldBe TaskState.INTERRUPTED
                w.b.storage.tempRefs.size shouldBe 1
                w.b.d.knows(w.a.d.also { it.listen() })
                w.b.engine.resume(id) shouldBe ResumeResult.Started
                w.a.awaitState(id, TaskState.COMPLETED)
                w.b.awaitState(id, TaskState.COMPLETED)
                w.b.received()["big"] shouldBe w.a.content(ref)
            }
        }

        test("接收方写入失败：双方 INTERRUPTED(WRITE_FAILED)、保留临时文件；恢复后继续完成（17.6）") {
            runTest {
                val w = XferWorld(this)
                w.autoAccept()
                runCurrent()
                var fail = true
                w.b.storage.writeFailure = { _, len -> if (fail && len >= 300_000) "磁盘已满" else null }
                val ref = w.a.file("big", 1_000_000)
                val id = sentId(w.a.engine.send(w.b.d.id, listOf(ref)))
                w.b.awaitState(id, TaskState.INTERRUPTED)
                w.a.awaitState(id, TaskState.INTERRUPTED)
                w.a.task(id).interrupt shouldBe com.lantransfer.domain.InterruptInfo(InterruptReason.WRITE_FAILED, "磁盘已满")
                w.b.task(id).files[0].state shouldBe FileState.WRITE_FAILED
                w.b.storage.tempRefs.size shouldBe 1
                fail = false
                w.a.engine.resume(id) shouldBe ResumeResult.Started
                w.a.awaitState(id, TaskState.COMPLETED)
                w.b.awaitState(id, TaskState.COMPLETED)
                w.b.received()["big"] shouldBe w.a.content(ref)
            }
        }

        test("创建临时文件时端口抛出异常：按写入失败处理，双方 INTERRUPTED(WRITE_FAILED)，异常不逃逸") {
            runTest {
                val w = XferWorld(this)
                w.autoAccept()
                runCurrent()
                w.b.storage.createTempFailure = { _, _, _ -> java.io.IOException("无法在所选目录创建临时文件") }
                val id = sentId(w.a.engine.send(w.b.d.id, listOf(w.a.file("x", 5000))))
                w.b.awaitState(id, TaskState.INTERRUPTED)
                w.a.awaitState(id, TaskState.INTERRUPTED)
                w.b.task(id).files[0].state shouldBe FileState.WRITE_FAILED
                w.a.task(id).interrupt shouldBe com.lantransfer.domain.InterruptInfo(InterruptReason.WRITE_FAILED, "无法在所选目录创建临时文件")
            }
        }

        test("打开源文件时端口抛出异常：该文件按读取失败处理，继续下一个文件，异常不逃逸") {
            runTest {
                val w = XferWorld(this)
                w.autoAccept()
                runCurrent()
                val bad = w.a.file("bad", 1000)
                w.a.sources.entry(bad)!!.openThrows = SecurityException("授权已收回")
                val good = w.a.file("good", 1000)
                val id = sentId(w.a.engine.send(w.b.d.id, listOf(bad, good)))
                w.a.awaitState(id, TaskState.COMPLETED)
                w.b.awaitState(id, TaskState.COMPLETED)
                w.a.task(id).files.map { it.state } shouldBe listOf(FileState.READ_FAILED, FileState.COMPLETED)
                w.b.received().keys shouldBe setOf("good")
            }
        }
    }

    context("E3：未知任务与非法 Offer") {
        test("未知任务的 FILE_CHUNK 回复 TRANSFER_CANCEL(UNKNOWN_TRANSFER)；未知的 TRANSFER_CANCEL 不回复") {
            runTest {
                val w = XferWorld(this)
                runCurrent()
                val raw = TestDevice("R", 5, iface("wlan0", 192, 168, 1, 9), w.net, w.clock, backgroundScope)
                raw.trusts(w.b.d)
                w.b.d.trusts(raw)
                val s = (raw.manager.open(Target.Device(w.b.d.id)) as OpenResult.Ok).session
                val tid = TransferId(Bytes16.of(ByteArray(16) { 7 }))
                s.send(TransferCancel(tid, TransferCancelReason.USER))
                s.send(FileChunk(tid, 0u, 0u, Bytes.of(byteArrayOf(1))))
                s.incoming.receive() shouldBe TransferCancel(tid, TransferCancelReason.UNKNOWN_TRANSFER)
                s.incoming.tryReceive().isFailure shouldBe true
            }
        }

        test("单个文件超过 1 TiB 的 Offer 回复 INVALID_OFFER，不创建任务；恰好 1 TiB 可以") {
            runTest {
                val w = XferWorld(this)
                runCurrent()
                val raw = TestDevice("R", 5, iface("wlan0", 192, 168, 1, 9), w.net, w.clock, backgroundScope)
                raw.trusts(w.b.d)
                w.b.d.trusts(raw)
                val s = (raw.manager.open(Target.Device(w.b.d.id)) as OpenResult.Ok).session
                val big = TransferId(Bytes16.of(ByteArray(16) { 1 }))
                s.send(FileOffer(big, listOf(FileEntry("x", ProtocolConstants.MAX_FILE_SIZE.toULong() + 1u, "a/b"))))
                s.incoming.receive() shouldBe FileOfferReply(big, OfferDecision.INVALID_OFFER)
                w.b.view(big).shouldBeNull()
                w.b.store.get(big).shouldBeNull()
                val max = TransferId(Bytes16.of(ByteArray(16) { 2 }))
                s.send(FileOffer(max, listOf(FileEntry("x", ProtocolConstants.MAX_FILE_SIZE.toULong(), "a/b"))))
                runCurrent()
                w.b.state(max) shouldBe TaskState.AWAITING_USER
            }
        }

        test("RC-18：FILE_CHUNK 先判断协议错误，再判断超过 size（与 Windows 相同）") {
            val window = 4L * 1024 * 1024
            checkChunk(0, 0, window, 65_536, window, 100) shouldBe ChunkVerdict.WINDOW_EXCEEDED
            checkChunk(5, 0, window, 65_536, window, 100) shouldBe ChunkVerdict.OFFSET_MISMATCH
            checkChunk(0, 0, 0, 65_536, window, 100) shouldBe ChunkVerdict.BEYOND_SIZE
            checkChunk(0, 0, window - 65_536, 65_536, window, 65_536) shouldBe ChunkVerdict.ACCEPT
        }

        test("RESUME_PLAN 中 start 超过 size 或 size 超过 1 TiB：按协议错误关闭连接，任务仍为已中断；范围内的计划照常续传") {
            runTest {
                val w = XferWorld(this)
                runCurrent()
                val raw = TestDevice("R", 5, iface("wlan0", 192, 168, 1, 9), w.net, w.clock, backgroundScope)
                raw.trusts(w.b.d)
                w.b.d.trusts(raw)
                w.b.d.trust.setAutoAccept(raw.id, true)
                val tid = TransferId(Bytes16.of(ByteArray(16) { 3 }))
                val s = (raw.manager.open(Target.Device(w.b.d.id)) as OpenResult.Ok).session
                s.send(FileOffer(tid, listOf(FileEntry("x", 1000u, "a/b"))))
                s.incoming.receive() shouldBe FileOfferReply(tid, OfferDecision.ACCEPT)
                s.send(FileChunk(tid, 0u, 0u, Bytes.of(ByteArray(10) { 1 })))
                runCurrent()
                w.cut()
                runCurrent()
                w.b.state(tid) shouldBe TaskState.INTERRUPTED

                suspend fun resumeWith(plan: ResumeFilePlan): Session {
                    val r = (raw.manager.open(Target.Device(w.b.d.id)) as OpenResult.Ok).session
                    r.send(ResumeRequest(tid))
                    while (r.incoming.receive() !is ResumeState) Unit
                    r.send(ResumePlan(tid, listOf(plan)))
                    runCurrent()
                    return r
                }
                val outOfRange = listOf(
                    ResumeFilePlan(0u, ResumeAction.CONTINUE, 1001u),
                    ResumeFilePlan(0u, ResumeAction.CONTINUE, ULong.MAX_VALUE),
                    ResumeFilePlan(0u, ResumeAction.RESTART, 0u, ProtocolConstants.MAX_FILE_SIZE.toULong() + 1u),
                )
                for (bad in outOfRange) {
                    val r = resumeWith(bad)
                    r.closed.await().shouldBeInstanceOf<CloseReason.PeerClosed>()
                    runCurrent()
                    w.b.state(tid) shouldBe TaskState.INTERRUPTED
                }
                resumeWith(ResumeFilePlan(0u, ResumeAction.CONTINUE, 10u))
                w.b.state(tid) shouldBe TaskState.RUNNING
            }
        }

        test("AU-L20、AU-L21：续传计划要写入的字节超过可用空间时按写入失败中断；没有续传请求的计划被忽略") {
            runTest {
                val w = XferWorld(this)
                runCurrent()
                val raw = TestDevice("R", 5, iface("wlan0", 192, 168, 1, 9), w.net, w.clock, backgroundScope)
                raw.trusts(w.b.d)
                w.b.d.trusts(raw)
                w.b.d.trust.setAutoAccept(raw.id, true)
                val tid = TransferId(Bytes16.of(ByteArray(16) { 4 }))
                val s = (raw.manager.open(Target.Device(w.b.d.id)) as OpenResult.Ok).session
                s.send(FileOffer(tid, listOf(FileEntry("x", 1000u, "a/b"))))
                s.incoming.receive() shouldBe FileOfferReply(tid, OfferDecision.ACCEPT)
                s.send(FileChunk(tid, 0u, 0u, Bytes.of(ByteArray(10) { 1 })))
                runCurrent()
                w.cut()
                runCurrent()
                w.b.state(tid) shouldBe TaskState.INTERRUPTED

                val r = (raw.manager.open(Target.Device(w.b.d.id)) as OpenResult.Ok).session

                // AU-L20：RESTART 把大小改为 1 TiB，可用空间只有 1 MiB：按写入失败中断，并告诉对方
                w.b.storage.dir(DirRef.Default).freeSpace = 1L shl 20
                r.send(ResumeRequest(tid))
                while (r.incoming.receive() !is ResumeState) Unit
                r.send(ResumePlan(tid, listOf(ResumeFilePlan(0u, ResumeAction.RESTART, 0u, ProtocolConstants.MAX_FILE_SIZE.toULong(), 1L))))
                runCurrent()
                w.b.state(tid) shouldBe TaskState.INTERRUPTED
                w.b.view(tid).shouldNotBeNull().task.interrupt?.reason shouldBe InterruptReason.WRITE_FAILED
                var result: ProtocolMessage
                do { result = r.incoming.receive() } while (result !is FileResult)
                (result as FileResult).status shouldBe FileResultStatus.WRITE_FAILED

                // AU-L21：写入失败后 Session 仍在，对方不经 RESUME_REQUEST / RESUME_STATE 直接发来的计划不被接受
                r.send(ResumePlan(tid, listOf(ResumeFilePlan(0u, ResumeAction.RESTART, 0u, 2000u, 1L))))
                runCurrent()
                w.b.state(tid) shouldBe TaskState.INTERRUPTED

                // 空间足够时照常续传（RESTART 改为 2000 字节）
                w.b.storage.dir(DirRef.Default).freeSpace = 1L shl 20
                r.send(ResumeRequest(tid))
                while (r.incoming.receive() !is ResumeState) Unit
                r.send(ResumePlan(tid, listOf(ResumeFilePlan(0u, ResumeAction.RESTART, 0u, 2000u, 1L))))
                runCurrent()
                w.b.state(tid) shouldBe TaskState.RUNNING
            }
        }
    }
})
