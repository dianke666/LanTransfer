package com.lantransfer.app

import android.content.ContentProvider
import android.content.ContentValues
import android.content.Context
import android.content.ContextWrapper
import android.database.Cursor
import android.database.MatrixCursor
import android.net.Uri
import android.os.Bundle
import android.os.CancellationSignal
import android.os.ParcelFileDescriptor
import android.provider.OpenableColumns
import android.provider.MediaStore
import androidx.test.core.app.ApplicationProvider
import com.lantransfer.app.platform.AndroidOutgoingTextCache
import com.lantransfer.app.platform.AndroidReceiveStorage
import com.lantransfer.app.platform.AndroidSharedFileCopies
import com.lantransfer.app.platform.ContentResolverSourceFiles
import com.lantransfer.app.platform.KeystoreIdentityStore
import com.lantransfer.app.platform.SecureRandomRng
import com.lantransfer.app.storage.LanTransferDatabase
import com.lantransfer.app.storage.RoomHistoryStore
import com.lantransfer.app.storage.RoomTaskStore
import com.lantransfer.domain.DirRef
import com.lantransfer.domain.Direction
import com.lantransfer.domain.FileState
import com.lantransfer.domain.RecordTime
import com.lantransfer.domain.SourceRef
import com.lantransfer.domain.TaskRecord
import com.lantransfer.domain.TaskState
import com.lantransfer.domain.TempRef
import com.lantransfer.domain.TextRecord
import com.lantransfer.domain.TextStatus
import com.lantransfer.domain.TransferFile
import com.lantransfer.engine.ports.Clock
import com.lantransfer.engine.ports.HistoryRecord
import com.lantransfer.engine.ports.IdentityLoad
import com.lantransfer.engine.ports.ListResult
import com.lantransfer.engine.ports.ReadResult
import com.lantransfer.engine.ports.StoreResult
import com.lantransfer.engine.ports.WriteResult
import com.lantransfer.protocol.Bytes
import com.lantransfer.protocol.Bytes16
import com.lantransfer.protocol.DeviceId
import com.lantransfer.protocol.MessageId
import com.lantransfer.protocol.TransferId
import org.junit.After
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Assume.assumeTrue
import org.junit.Before
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.Robolectric
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config
import org.robolectric.shadows.ShadowStatFs
import java.io.File
import java.security.KeyStore
import java.time.LocalDateTime

@RunWith(RobolectricTestRunner::class)
@Config(sdk = [34])
class AndroidAppFixesTest {
    private lateinit var ctx: Context
    private lateinit var db: LanTransferDatabase
    private lateinit var historyStore: RoomHistoryStore
    private lateinit var taskStore: RoomTaskStore

    private val fakeClock = object : Clock {
        override fun monotonicMs(): Long = 1000L
        override fun wallMs(): Long = 1_700_000_000_000L
        override fun localNow(): LocalDateTime = LocalDateTime.of(2026, 1, 1, 12, 0)
    }

    @Before
    fun setUp() {
        ctx = ApplicationProvider.getApplicationContext()
        db = LanTransferDatabase.createInMemory(ctx)
        historyStore = RoomHistoryStore(db)
        taskStore = RoomTaskStore(db, fakeClock)
    }

    @After
    fun tearDown() {
        db.close()
    }

    private fun id16(b: Int) = Bytes16.of(ByteArray(16) { b.toByte() })

    private fun text(peer: DeviceId, b: Int, at: Long) = TextRecord(
        seq = 0L,
        peer = peer,
        peerName = "p",
        messageId = MessageId(id16(b)),
        direction = Direction.SEND,
        textUtf8 = Bytes.of("t$b".toByteArray()),
        sentAtUtcMs = at,
        recordedAt = RecordTime(at, 0),
        status = TextStatus.DELIVERED,
    )

    private fun task(peer: DeviceId, b: Int, at: Long, files: Int = 1): TaskRecord {
        val tid = TransferId(id16(b))
        return TaskRecord(
            transferId = tid,
            peer = peer,
            peerName = "p",
            direction = Direction.RECEIVE,
            state = TaskState.COMPLETED,
            interrupt = null,
            receiveDir = DirRef.Default,
            recordedAt = RecordTime(at, 0),
            updatedAtUtcMs = at,
            files = (0 until files).map { i ->
                TransferFile(tid, i, 0L, "f$b-$i.bin", 8L, "application/octet-stream", null, FileState.COMPLETED, 8L)
            },
        )
    }

    // ---- A15 / D5：传输记录返回最新的 limit 条，升序 ----

    @Test
    fun historyList_returnsNewestRecordsInAscendingOrder() {
        val peer = DeviceId(id16(1))
        for (i in 1..12) assertEquals(StoreResult.Ok, historyStore.appendText(text(peer, 100 + i, i * 10L)))
        assertEquals(StoreResult.Ok, taskStore.save(task(peer, 50, 15L)))
        assertEquals(StoreResult.Ok, taskStore.save(task(peer, 51, 95L)))
        assertEquals(StoreResult.Ok, taskStore.save(task(peer, 52, 125L, files = 2)))

        val items = (historyStore.list(5) as ListResult.Ok).items
        // 最新的 5 条：125 的两个文件、120、110、100
        assertEquals(listOf(100L, 110L, 120L, 125L, 125L), items.map { it.recordedAt.utcMs })
        assertTrue(items.take(3).all { it is HistoryRecord.Text })
        assertTrue(items.drop(3).all { it is HistoryRecord.File })
        // 同一时间按 seq 升序
        assertEquals(listOf(0, 1), items.drop(3).map { (it as HistoryRecord.File).record.file.index })

        val all = (historyStore.list() as ListResult.Ok).items
        assertEquals(16, all.size)
        assertEquals(all.sortedWith(compareBy<HistoryRecord>({ it.recordedAt.utcMs }, { it.seq })), all)
        assertTrue((historyStore.list(0) as ListResult.Ok).items.isEmpty())
    }

    // ---- D8：删除会话同时删除该对端的 pending_cancel ----

    @Test
    fun deletePeerRecords_alsoRemovesThatPeersPendingCancels() {
        val peerA = DeviceId(id16(1))
        val peerB = DeviceId(id16(2))
        val tA = TransferId(id16(30))
        val tB = TransferId(id16(31))
        assertEquals(StoreResult.Ok, historyStore.appendText(text(peerA, 10, 1L)))
        assertEquals(StoreResult.Ok, taskStore.save(task(peerA, 30, 2L)))
        assertEquals(StoreResult.Ok, taskStore.addPendingCancel(peerA, tA))
        assertEquals(StoreResult.Ok, taskStore.addPendingCancel(peerB, tB))

        assertEquals(StoreResult.Ok, historyStore.deletePeerRecords(peerA))

        assertTrue(taskStore.takePendingCancels(peerA).isEmpty())
        assertEquals(listOf(tB), taskStore.takePendingCancels(peerB))
        assertTrue((historyStore.list() as ListResult.Ok).items.isEmpty())
        assertNull(taskStore.get(tA))
    }

    @Test
    fun storedTempRef_returnsSavedTempReference() {
        val peer = DeviceId(id16(1))
        val t = task(peer, 40, 1L)
        val withTemp = t.copy(files = t.files.map { it.copy(state = FileState.TRANSFERRING, tempRef = TempRef("content://media/external/downloads/9")) })
        assertEquals(StoreResult.Ok, taskStore.save(withTemp))
        assertEquals(TempRef("content://media/external/downloads/9"), taskStore.storedTempRef(t.transferId, 0))
        assertNull(taskStore.storedTempRef(t.transferId, 1))
    }

    // ---- A9 / D4：身份载入的临时错误与损坏 ----

    // 测试用独立的身份目录：应用自己的 KeystoreIdentityStore 会在后台启动网络时读写 noBackupFilesDir/identity.bin
    private val identityDir: File by lazy { File(ctx.cacheDir, "identity-test-${System.nanoTime()}").apply { mkdirs() } }
    private val identityCtx: Context by lazy {
        object : ContextWrapper(ctx) {
            override fun getApplicationContext(): Context = this

            override fun getNoBackupFilesDir(): File = identityDir
        }
    }

    private fun identityStore(): KeystoreIdentityStore =
        KeystoreIdentityStore(identityCtx, (ctx.applicationContext as LanTransferApp).settingsStore, SecureRandomRng)

    private val identityFile get() = File(identityDir, "identity.bin")
    private val backupFile get() = File(identityDir, "identity.bin.bak")

    @Test
    fun identity_createdThenReloadedWithSameId() {
        identityFile.delete()
        val created = identityStore().loadOrCreate()
        assertTrue(created is IdentityLoad.Created)
        // 新实例重新从文件读取（含 Keystore 不可用时的明文回退格式）
        val loaded = identityStore().loadOrCreate()
        assertTrue("got $loaded", loaded is IdentityLoad.Loaded)
        assertEquals((created as IdentityLoad.Created).identity.deviceId, (loaded as IdentityLoad.Loaded).identity.deviceId)
    }

    @Test
    fun identity_corruptFileIsBackedUpAndReset() {
        val garbage = byteArrayOf(2, 1, 2, 3, 4, 5)
        identityFile.parentFile?.mkdirs()
        identityFile.writeBytes(garbage)
        backupFile.delete()

        val r = identityStore().loadOrCreate()
        assertTrue("got $r", r is IdentityLoad.ResetCorrupted)
        assertArrayEquals(garbage, backupFile.readBytes())
        assertTrue(identityStore().loadOrCreate() is IdentityLoad.Loaded)
    }

    @Test
    fun identity_unreadableFileIsTransientAndNotReplaced() {
        identityFile.delete()
        assertTrue(identityFile.mkdirs()) // 存在但无法按文件读取
        try {
            val r = identityStore().loadOrCreate()
            assertTrue("got $r", r is IdentityLoad.SaveFailed && !r.corrupted)
            assertTrue(identityFile.isDirectory)
        } finally {
            identityFile.deleteRecursively()
        }
    }

    @Test
    fun identity_keystoreUnavailableIsTransient() {
        assumeTrue(runCatching { KeyStore.getInstance("AndroidKeyStore").load(null) }.isFailure)
        val encrypted = ByteArray(1 + 12 + 80 + 16) { 7 }.also { it[0] = 1 }
        identityFile.parentFile?.mkdirs()
        identityFile.writeBytes(encrypted)

        val r = identityStore().loadOrCreate()
        assertTrue("got $r", r is IdentityLoad.SaveFailed && !r.corrupted)
        assertArrayEquals(encrypted, identityFile.readBytes())
        identityFile.delete()
    }

    // ---- A4：file:// 只接受本应用的文字缓存文件 ----

    @Test
    fun sourceFiles_rejectPrivateFileAndOwnProviderRefs() {
        val cache = AndroidOutgoingTextCache(ctx)
        val sources = ContentResolverSourceFiles(ctx, cache)

        val secret = File(ctx.filesDir, "secret.bin").apply { writeBytes(ByteArray(4) { 1 }) }
        val secretRef = SourceRef(Uri.fromFile(secret).toString())
        assertNull(sources.describe(secretRef))
        assertTrue(sources.open(secretRef, 0) is ReadResult.Failed)

        val traversal = SourceRef("file://" + File(ctx.cacheDir, "outgoing-text").absolutePath + "/../../files/secret.bin")
        assertFalse(sources.isAllowed(traversal))
        assertFalse(sources.isAllowed(SourceRef("content://${ctx.packageName}.fileprovider/cache/x")))
        // ContentResolver 接受的 “userId@authority” 形式同样被拒绝
        assertFalse(sources.isAllowed(SourceRef("content://0@${ctx.packageName}.fileprovider/cache/x")))
        assertFalse(sources.isAllowed(SourceRef("http://example.com/x")))
        assertTrue(sources.isAllowed(SourceRef("content://com.example.docs/document/1")))
    }

    @Test
    fun sourceFiles_acceptOwnTextCacheFile() {
        // file:// 引用要求 Unix 风格绝对路径（设备上总是如此；Windows 主机上的 Robolectric 路径带盘符）
        assumeTrue(File.separatorChar == '/')
        val cache = AndroidOutgoingTextCache(ctx)
        val sources = ContentResolverSourceFiles(ctx, cache)
        val written = cache.write("d1", "t.txt", "你好".toByteArray()) as WriteResult.Ok
        val meta = sources.describe(written.value)
        assertNotNull(meta)
        assertEquals("你好".toByteArray().size.toLong(), meta!!.size)
        assertTrue(sources.open(written.value, 0) is ReadResult.Ok)
    }

    // ---- A1：续传不能在比偏移短的临时文件上追加；MediaStore 查询包含待定项 ----

    @Test
    fun openAppend_failsWhenTempShorterThanOffset() {
        val storage = AndroidReceiveStorage(ctx, { emptyList() })
        val f = File(ctx.cacheDir, "t.part").apply { writeBytes(ByteArray(10) { 3 }) }
        assertTrue(storage.openAppend(TempRef(f.absolutePath), 20) is WriteResult.Failed)
        assertEquals(10L, f.length())

        val ok = storage.openAppend(TempRef(f.absolutePath), 5)
        assertTrue(ok is WriteResult.Ok)
        (ok as WriteResult.Ok).value.close()
        assertEquals(5L, f.length())
    }

    @Test
    fun mediaStoreQueries_includePendingItems() {
        val provider = Robolectric.buildContentProvider(FakeMediaProvider::class.java).create(MediaStore.AUTHORITY).get()
        val tid = TransferId(id16(0x2A))
        provider.rowName = ".lt-${tid.value.toHex()}-0.part"
        val storage = AndroidReceiveStorage(ctx, { emptyList() })

        val ref = storage.createTemp(DirRef.Default, tid, 0)
        assertEquals("${MediaStore.Downloads.EXTERNAL_CONTENT_URI}/7", ref.value)
        assertEquals(0, provider.inserts)
        assertTrue(provider.queries.isNotEmpty())
        assertTrue(provider.queries.all { it.getInt(MediaStore.QUERY_ARG_MATCH_PENDING) == MediaStore.MATCH_INCLUDE })

        provider.queries.clear()
        val temps = storage.listTemps()
        assertEquals(listOf(tid), temps.map { it.transferId })
        assertTrue(provider.queries.isNotEmpty())
        assertTrue(provider.queries.all { it.getInt(MediaStore.QUERY_ARG_MATCH_PENDING) == MediaStore.MATCH_INCLUDE })
    }

    @Test
    fun createTemp_reusesStoredPendingItem() {
        val provider = Robolectric.buildContentProvider(FakeMediaProvider::class.java).create(MediaStore.AUTHORITY).get()
        val tid = TransferId(id16(0x2B))
        provider.rowName = ".lt-${tid.value.toHex()}-0.part"
        val stored = TempRef("${MediaStore.Downloads.EXTERNAL_CONTENT_URI}/9")
        val storage = AndroidReceiveStorage(ctx, { emptyList() }, { t, i -> if (t == tid && i == 0) stored else null })

        assertEquals(stored, storage.createTemp(DirRef.Default, tid, 0))
        assertEquals(0, provider.inserts)
    }

    // ---- A8：系统分享文件的私有副本 ----

    private fun shareProvider(content: ByteArray, name: String = "报告.pdf"): Uri {
        val provider = Robolectric.buildContentProvider(FakeShareProvider::class.java).create(FakeShareProvider.AUTHORITY).get()
        provider.file = File(ctx.cacheDir, "share-src-${System.nanoTime()}").apply { writeBytes(content) }
        provider.name = name
        // Robolectric 的 StatFs 默认报告 0 可用空间：登记副本目录所在位置有 400 MB 可用
        ShadowStatFs.registerStats(File(ctx.filesDir, "shared-copies").absolutePath, 100_000, 100_000, 100_000)
        return Uri.parse("content://${FakeShareProvider.AUTHORITY}/doc/1")
    }

    @Test
    fun sharedCopy_keepsNameAndBytes_isAllowedAsSource_andIsDeletedWithItsDirectory() {
        val content = ByteArray(200_000) { (it % 251).toByte() }
        val uri = shareProvider(content)
        val copies = AndroidSharedFileCopies(ctx)
        val sources = ContentResolverSourceFiles(ctx, AndroidOutgoingTextCache(ctx), copies)

        val meta = sources.describe(SourceRef(uri.toString()))
        assertNotNull(meta)
        assertEquals("报告.pdf", meta!!.name)
        assertEquals(content.size.toLong(), meta.size)

        val copy = copies.copy(uri, meta.name, meta.size, "d1", reserveBytes = 0)
        assertNotNull(copy)
        val file = File(Uri.parse(copy!!.value).path!!)
        assertEquals(File(File(ctx.filesDir, "shared-copies"), "d1/报告.pdf").canonicalPath, file.canonicalPath)
        assertArrayEquals(content, file.readBytes())
        assertTrue(copies.owns(copy))
        assertTrue(sources.isAllowed(copy))
        val copyMeta = sources.describe(copy)
        assertNotNull(copyMeta)
        assertEquals("报告.pdf", copyMeta!!.name)
        assertEquals("application/pdf", copyMeta.mime)
        val reader = sources.open(copy, 0)
        assertTrue(reader is ReadResult.Ok)
        (reader as ReadResult.Ok).value.close()

        // 没有副本组件时 file:// 仍只接受文字缓存；副本目录外的路径（含 .. 穿越）不接受
        assertFalse(ContentResolverSourceFiles(ctx, AndroidOutgoingTextCache(ctx)).isAllowed(copy))
        val traversal = SourceRef("file://" + File(ctx.filesDir, "shared-copies").absolutePath + "/d1/../../secret.bin")
        assertFalse(copies.owns(traversal))
        assertFalse(sources.isAllowed(traversal))

        assertEquals(listOf(copy), copies.list())
        assertTrue(copies.delete(copy))
        assertFalse(file.parentFile!!.exists())
    }

    @Test
    fun sharedCopy_refusesOversizeLowSpaceAndChangedFiles_andLeavesNothingBehind() {
        val uri = shareProvider(ByteArray(1000) { 3 })
        val copies = AndroidSharedFileCopies(ctx)
        val root = File(ctx.filesDir, "shared-copies")

        assertNull(copies.copy(uri, "a.bin", 1000, "big", maxBytes = 999, reserveBytes = 0))
        assertNull(copies.copy(uri, "a.bin", 1000, "space", reserveBytes = Long.MAX_VALUE / 2))
        // 声明的大小与实际读到的不符（读取期间文件被改动）：不采用这个副本
        assertNull(copies.copy(uri, "a.bin", 999, "shrunk", reserveBytes = 0))
        assertNull(copies.copy(uri, "a.bin", 1001, "grown", reserveBytes = 0))
        assertTrue(root.listFiles().orEmpty().isEmpty())
    }

    @Test
    fun sharedCopy_deleteUnused_keepsOnlyReferencedCopies() {
        val uri = shareProvider(ByteArray(10) { 1 })
        val copies = AndroidSharedFileCopies(ctx)
        val kept = copies.copy(uri, "a.txt", 10, "k", reserveBytes = 0)!!
        val dropped = copies.copy(uri, "a.txt", 10, "x", reserveBytes = 0)!!
        File(File(ctx.filesDir, "shared-copies"), "empty").mkdirs()

        copies.deleteUnused(setOf(kept.value))
        assertEquals(listOf(kept), copies.list())
        assertFalse(File(Uri.parse(dropped.value).path!!).exists())
        assertFalse(File(File(ctx.filesDir, "shared-copies"), "empty").exists())
    }

    @Test
    fun sharedCopy_safeName_removesSeparatorsAndFitsInto255Utf8Bytes() {
        assertEquals("a_b_c.txt", AndroidSharedFileCopies.safeName("a/b\\c.txt"))
        assertEquals("file", AndroidSharedFileCopies.safeName(".."))
        assertEquals("file", AndroidSharedFileCopies.safeName("  "))
        assertEquals("a_b", AndroidSharedFileCopies.safeName("a\u0001b"))
        val long = AndroidSharedFileCopies.safeName("文".repeat(200) + ".docx")
        assertTrue(long.toByteArray(Charsets.UTF_8).size <= 255)
        assertTrue(long.endsWith(".docx"))
        assertTrue(long.startsWith("文文"))
    }
}

/** 记录查询参数的 MediaStore 替身：任何查询都返回一行（_ID = 7）。 */
class FakeMediaProvider : ContentProvider() {
    val queries: MutableList<Bundle> = java.util.concurrent.CopyOnWriteArrayList()
    var inserts = 0
    var rowName: String = ""

    override fun onCreate(): Boolean = true

    override fun query(uri: Uri, projection: Array<out String>?, queryArgs: Bundle?, cancellationSignal: CancellationSignal?): Cursor {
        queries += Bundle(queryArgs ?: Bundle())
        val cols = projection ?: arrayOf(MediaStore.Downloads._ID)
        val c = MatrixCursor(cols)
        c.addRow(
            cols.map { col ->
                when (col) {
                    MediaStore.Downloads._ID -> 7L
                    MediaStore.Downloads.DISPLAY_NAME -> rowName
                    MediaStore.Downloads.DATE_MODIFIED -> 1_700_000_000L
                    else -> null
                }
            },
        )
        return c
    }

    override fun query(uri: Uri, projection: Array<out String>?, selection: String?, selectionArgs: Array<out String>?, sortOrder: String?): Cursor? {
        val args = Bundle().apply {
            putString(android.content.ContentResolver.QUERY_ARG_SQL_SELECTION, selection)
            putStringArray(android.content.ContentResolver.QUERY_ARG_SQL_SELECTION_ARGS, selectionArgs?.map { it }?.toTypedArray())
        }
        return query(uri, projection, args, null)
    }

    override fun getType(uri: Uri): String? = null

    override fun insert(uri: Uri, values: ContentValues?): Uri? {
        inserts++
        return Uri.withAppendedPath(uri, "8")
    }

    override fun delete(uri: Uri, selection: String?, selectionArgs: Array<out String>?): Int = 0

    override fun update(uri: Uri, values: ContentValues?, selection: String?, selectionArgs: Array<out String>?): Int = 0
}

/** 系统分享方的替身：提供一个文件的名称、大小与内容。 */
class FakeShareProvider : ContentProvider() {
    var file: File? = null
    var name: String = "file"

    override fun onCreate(): Boolean = true

    override fun query(uri: Uri, projection: Array<out String>?, selection: String?, selectionArgs: Array<out String>?, sortOrder: String?): Cursor {
        val cols = projection ?: arrayOf(OpenableColumns.DISPLAY_NAME, OpenableColumns.SIZE)
        return MatrixCursor(cols).apply {
            addRow(
                cols.map { col ->
                    when (col) {
                        OpenableColumns.DISPLAY_NAME -> name
                        OpenableColumns.SIZE -> file?.length()
                        else -> null
                    }
                },
            )
        }
    }

    override fun getType(uri: Uri): String = "application/pdf"

    override fun openFile(uri: Uri, mode: String): ParcelFileDescriptor =
        ParcelFileDescriptor.open(requireNotNull(file), ParcelFileDescriptor.MODE_READ_ONLY)

    override fun insert(uri: Uri, values: ContentValues?): Uri? = null

    override fun delete(uri: Uri, selection: String?, selectionArgs: Array<out String>?): Int = 0

    override fun update(uri: Uri, values: ContentValues?, selection: String?, selectionArgs: Array<out String>?): Int = 0

    companion object {
        const val AUTHORITY = "com.example.share"
    }
}
