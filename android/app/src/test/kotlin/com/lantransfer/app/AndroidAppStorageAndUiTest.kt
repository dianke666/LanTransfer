package com.lantransfer.app

import android.content.Context
import androidx.test.core.app.ApplicationProvider
import com.lantransfer.app.storage.LanTransferDatabase
import com.lantransfer.app.storage.RoomHistoryStore
import com.lantransfer.app.storage.RoomTaskStore
import com.lantransfer.app.storage.RoomTrustStore
import com.lantransfer.app.ui.text.UiText
import com.lantransfer.app.ui.text.UiTextMapper
import com.lantransfer.domain.DirRef
import com.lantransfer.domain.Direction
import com.lantransfer.domain.FileState
import com.lantransfer.domain.Ipv4
import com.lantransfer.domain.RecordTime
import com.lantransfer.domain.TaskRecord
import com.lantransfer.domain.TaskState
import com.lantransfer.domain.TextRecord
import com.lantransfer.domain.TextStatus
import com.lantransfer.domain.TransferFile
import com.lantransfer.domain.TrustedDevice
import com.lantransfer.engine.ports.Clock
import com.lantransfer.engine.ports.HistoryRecord
import com.lantransfer.engine.ports.ListResult
import com.lantransfer.engine.ports.StoreResult
import com.lantransfer.protocol.Bytes
import com.lantransfer.protocol.Bytes16
import com.lantransfer.protocol.DeviceId
import com.lantransfer.protocol.DeviceType
import com.lantransfer.protocol.MessageId
import com.lantransfer.protocol.TransferId
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Before
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config
import java.time.LocalDateTime

@RunWith(RobolectricTestRunner::class)
@Config(sdk = [34])
class AndroidAppStorageAndUiTest {
    private lateinit var ctx: Context
    private lateinit var db: LanTransferDatabase
    private lateinit var trustStore: RoomTrustStore
    private lateinit var historyStore: RoomHistoryStore
    private lateinit var taskStore: RoomTaskStore

    private val fakeClock = object : Clock {
        override fun monotonicMs(): Long = 1000L
        override fun wallMs(): Long = 1_700_000_000_000L
        override fun localNow(): LocalDateTime = LocalDateTime.of(2026, 1, 1, 12, 0)
    }

    @Before
    fun setUp() {
        ctx = LocaleHelper.wrap(ApplicationProvider.getApplicationContext())
        db = LanTransferDatabase.createInMemory(ctx)
        trustStore = RoomTrustStore(db)
        historyStore = RoomHistoryStore(db)
        taskStore = RoomTaskStore(db, fakeClock)
    }

    @After
    fun tearDown() {
        db.close()
    }

    @Test
    fun roomHistoryStore_textHeadersCarryByteLengths_andLoadTextsReadsBodiesBySeq() {
        // RV-M3：启动恢复先读摘要（不含正文），再按 seq 分批读正文
        val peer = DeviceId(Bytes16.of(ByteArray(16) { 3 }))
        val bodies = listOf("a", "中文", "\uD83D\uDE00x")
        bodies.forEachIndexed { i, body ->
            val send = i % 2 == 1
            val rec = TextRecord(
                seq = 0L,
                peer = peer,
                peerName = "P",
                messageId = MessageId(Bytes16.of(ByteArray(16) { (50 + i).toByte() })),
                direction = if (send) Direction.SEND else Direction.RECEIVE,
                textUtf8 = Bytes.of(body.toByteArray(Charsets.UTF_8)),
                sentAtUtcMs = 1_000L + i,
                recordedAt = RecordTime(1_000L + i, 480),
                status = if (send) TextStatus.FAILED else TextStatus.RECEIVED,
            )
            assertEquals(StoreResult.Ok, historyStore.appendText(rec))
        }
        val all = (historyStore.listTextHeaders(10) as ListResult.Ok).items
        assertEquals(listOf(1L, 6L, 5L), all.map { it.byteLength })
        assertEquals(listOf(Direction.RECEIVE, Direction.SEND, Direction.RECEIVE), all.map { it.direction })
        assertEquals(TextStatus.FAILED, all[1].status)
        assertEquals(peer, all[0].peer)
        // limit 取最新的若干条，仍按时间升序
        assertEquals(all.drop(1).map { it.seq }, (historyStore.listTextHeaders(2) as ListResult.Ok).items.map { it.seq })
        // 超过 500 个 seq 时分批查询；不存在的 seq 跳过
        val seqs = all.map { it.seq } + (1_000_000L until 1_000_600L)
        val loaded = (historyStore.loadTexts(seqs) as ListResult.Ok).items
        assertEquals(bodies.toSet(), loaded.map { it.textUtf8.toByteArray().decodeToString() }.toSet())
    }

    @Test
    fun roomHistoryStore_listWithTextPrefix_returnsOnlyThePrefixAndTheFullLength() {
        // RV-M4：传输记录页只读正文前缀
        val peer = DeviceId(Bytes16.of(ByteArray(16) { 4 }))
        val big = "中".repeat(100_000).toByteArray(Charsets.UTF_8)
        val small = "短".toByteArray(Charsets.UTF_8)
        listOf(big, small).forEachIndexed { i, body ->
            val rec = TextRecord(
                seq = 0L,
                peer = peer,
                peerName = "P",
                messageId = MessageId(Bytes16.of(ByteArray(16) { (60 + i).toByte() })),
                direction = Direction.RECEIVE,
                textUtf8 = Bytes.of(body),
                sentAtUtcMs = 1_000L + i,
                recordedAt = RecordTime(1_000L + i, 480),
                status = TextStatus.RECEIVED,
            )
            assertEquals(StoreResult.Ok, historyStore.appendText(rec))
        }
        val texts = (historyStore.list(10_000, 1024) as ListResult.Ok).items.filterIsInstance<HistoryRecord.Text>()
        assertEquals(1024, texts[0].record.textUtf8.size)
        assertEquals(big.size.toLong(), texts[0].truncatedFrom)
        assertTrue(texts[0].record.textUtf8.toByteArray().contentEquals(big.copyOf(1024)))
        assertNull(texts[1].truncatedFrom)
        assertTrue(texts[1].record.textUtf8.toByteArray().contentEquals(small))
        // 默认仍返回完整正文
        val full = (historyStore.list() as ListResult.Ok).items.filterIsInstance<HistoryRecord.Text>()
        assertEquals(big.size, full[0].record.textUtf8.size)
        assertNull(full[0].truncatedFrom)
    }

    @Test
    fun roomTrustAndHistoryStore_roundTripAndClearAllRules() {
        val peer = DeviceId(Bytes16.of(ByteArray(16) { (it + 1).toByte() }))
        val pub = Bytes.of(ByteArray(32) { (it + 2).toByte() })
        val dev = TrustedDevice(
            deviceId = peer,
            displayName = "iPhone 16 Pro",
            deviceType = DeviceType.IOS,
            publicKey = pub,
            autoAccept = false,
            pairedAtUtcMs = 1_700_000_000_000L,
            lastAddress = Ipv4.of(192, 168, 1, 42),
            lastPort = 42580,
        )
        assertEquals(StoreResult.Ok, trustStore.upsert(dev))
        assertEquals(DeviceType.IOS, trustStore.get(peer)?.deviceType)

        // 文字写入与重复消息拦截
        val mid = MessageId(Bytes16.of(ByteArray(16) { 7 }))
        val rec = TextRecord(
            seq = 0L,
            peer = peer,
            peerName = "iPhone 16 Pro",
            messageId = mid,
            direction = Direction.RECEIVE,
            textUtf8 = Bytes.of("你好 LanTransfer\u0000无损".toByteArray()),
            sentAtUtcMs = 1_700_000_000_100L,
            recordedAt = RecordTime(1_700_000_000_100L, 480),
            status = TextStatus.RECEIVED,
        )
        assertEquals(StoreResult.Ok, historyStore.appendText(rec))
        assertEquals(StoreResult.Duplicate, historyStore.appendText(rec))

        // 任务 + 文件 + pending_cancel 持久化
        val tid = TransferId(Bytes16.of(ByteArray(16) { 9 }))
        val task = TaskRecord(
            transferId = tid,
            peer = peer,
            peerName = "iPhone 16 Pro",
            direction = Direction.RECEIVE,
            state = TaskState.INTERRUPTED,
            interrupt = null,
            receiveDir = DirRef.Default,
            recordedAt = RecordTime(1_700_000_000_200L, 480),
            updatedAtUtcMs = 1_700_000_000_200L,
            files = listOf(
                TransferFile(
                    transferId = tid,
                    index = 0,
                    seq = 0L,
                    originalName = "demo.bin",
                    size = 4096L,
                    mime = "application/octet-stream",
                    mtime = 1_700_000_000L,
                    state = FileState.TRANSFERRING,
                    persisted = 1024L,
                ),
            ),
        )
        assertEquals(StoreResult.Ok, taskStore.save(task))
        assertEquals(StoreResult.Ok, taskStore.addPendingCancel(peer, tid))
        assertEquals(1, taskStore.unfinished().size)

        // 清空历史不动 trusted_device 与 pending_cancel（需求 20.5）
        assertEquals(StoreResult.Ok, historyStore.clearAll())
        val listed = historyStore.list() as ListResult.Ok
        assertTrue(listed.items.isEmpty())
        assertNotNull(trustStore.get(peer))
        assertEquals(listOf(tid), taskStore.takePendingCancels(peer))
        assertNull(taskStore.get(tid))
    }

    @Test
    fun deletePeerRecords_removesOnlyThatPeer_andRecentForPeerKeepsFinishedTasks() {
        val peerA = DeviceId(Bytes16.of(ByteArray(16) { 1 }))
        val peerB = DeviceId(Bytes16.of(ByteArray(16) { 2 }))
        fun text(peer: DeviceId, b: Byte) = TextRecord(
            seq = 0L,
            peer = peer,
            peerName = "p",
            messageId = MessageId(Bytes16.of(ByteArray(16) { b })),
            direction = Direction.SEND,
            textUtf8 = Bytes.of("hi".toByteArray()),
            sentAtUtcMs = 1L,
            recordedAt = RecordTime(1L, 0),
            status = TextStatus.DELIVERED,
        )
        fun task(peer: DeviceId, b: Byte, at: Long, state: TaskState): TaskRecord {
            val tid = TransferId(Bytes16.of(ByteArray(16) { b }))
            return TaskRecord(
                transferId = tid,
                peer = peer,
                peerName = "p",
                direction = Direction.RECEIVE,
                state = state,
                interrupt = null,
                receiveDir = DirRef.Default,
                recordedAt = RecordTime(at, 0),
                updatedAtUtcMs = at,
                files = listOf(TransferFile(tid, 0, 0L, "f$b.bin", 8L, "application/octet-stream", null, FileState.COMPLETED, 8L)),
            )
        }
        assertEquals(StoreResult.Ok, historyStore.appendText(text(peerA, 10)))
        assertEquals(StoreResult.Ok, historyStore.appendText(text(peerB, 11)))
        val a1 = task(peerA, 20, 100L, TaskState.COMPLETED)
        val a2 = task(peerA, 21, 200L, TaskState.COMPLETED)
        val b1 = task(peerB, 22, 150L, TaskState.COMPLETED)
        listOf(a1, a2, b1).forEach { assertEquals(StoreResult.Ok, taskStore.save(it)) }

        // 已结束的任务也能按对端取出，按记录时间升序，limit 取最近的
        assertEquals(listOf(a1.transferId, a2.transferId), taskStore.recentForPeer(peerA, 10).map { it.transferId })
        assertEquals(listOf(a2.transferId), taskStore.recentForPeer(peerA, 1).map { it.transferId })
        assertEquals(1, taskStore.recentForPeer(peerA, 10).first().files.size)

        assertEquals(StoreResult.Ok, historyStore.deletePeerRecords(peerA))
        assertTrue(taskStore.recentForPeer(peerA, 10).isEmpty())
        val left = (historyStore.list() as ListResult.Ok).items
        assertEquals(2, left.size)
        assertTrue(
            left.all {
                when (it) {
                    is HistoryRecord.Text -> it.record.peer == peerB
                    is HistoryRecord.File -> it.record.peer == peerB
                }
            },
        )
        assertNotNull(taskStore.get(b1.transferId))
    }

    @Test
    fun uiTextAndIosLabels_matchRequirements() {
        assertEquals("局域网传输", UiText.appName(ctx))
        assertEquals("目标地址不在本地网络内", UiText.errorNotLocal(ctx))
        assertEquals("对方版本不兼容，请将两端升级到最新版本", UiText.errorVersionIncompatible(ctx))
        assertEquals("暂不支持发送文件夹", UiText.errorFoldersNotSupported(ctx))
        assertEquals("单次最多发送 1000 个文件。", UiText.errorTooManyFiles(ctx))
        assertEquals("iOS", UiTextMapper.deviceTypeLabel(ctx, DeviceType.IOS))
        assertEquals("Windows", UiTextMapper.deviceTypeLabel(ctx, DeviceType.WINDOWS))
        assertEquals("Android", UiTextMapper.deviceTypeLabel(ctx, DeviceType.ANDROID))
    }

    @Test
    fun qrHelper_generatesSharpBitmap() {
        val bmp = QrHelper.generateBitmap("LT1:test-payload", 128)
        assertEquals(128, bmp.width)
        assertEquals(128, bmp.height)
    }
}
