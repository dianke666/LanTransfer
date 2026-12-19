package com.lantransfer.app

import android.content.ClipboardManager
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
import android.provider.MediaStore
import android.provider.OpenableColumns
import androidx.test.core.app.ApplicationProvider
import com.lantransfer.app.platform.AndroidClipboard
import com.lantransfer.app.platform.AndroidFileLocator
import com.lantransfer.app.platform.AndroidOutgoingTextCache
import com.lantransfer.app.platform.AndroidReceiveStorage
import com.lantransfer.app.platform.AndroidSharedFileCopies
import com.lantransfer.app.platform.IdentityKeySource
import com.lantransfer.app.platform.ContentResolverSourceFiles
import com.lantransfer.app.platform.KeystoreIdentityStore
import com.lantransfer.app.platform.SecureRandomRng
import com.lantransfer.app.ui.canDeleteFileRecord
import com.lantransfer.app.platform.problemStatusText
import com.lantransfer.app.ui.text.UiText
import com.lantransfer.app.platform.externalStorageDocumentUri
import com.lantransfer.app.platform.freeBytesOf
import com.lantransfer.app.storage.LanTransferDatabase
import com.lantransfer.app.storage.RoomHistoryStore
import com.lantransfer.app.storage.RoomTaskStore
import com.lantransfer.domain.DirRef
import com.lantransfer.domain.Direction
import com.lantransfer.domain.FileState
import com.lantransfer.domain.RecordTime
import com.lantransfer.domain.SourceRef
import com.lantransfer.domain.StoredFileRef
import com.lantransfer.domain.TaskRecord
import com.lantransfer.domain.TaskState
import com.lantransfer.domain.TempRef
import com.lantransfer.domain.TextRecord
import com.lantransfer.domain.TextStatus
import com.lantransfer.domain.TransferFile
import com.lantransfer.engine.ports.ClipWrite
import com.lantransfer.engine.ports.Clock
import com.lantransfer.engine.ports.CommitResult
import com.lantransfer.engine.ports.HistoryRecord
import com.lantransfer.engine.ports.IdentityLoad
import com.lantransfer.engine.ports.LocateResult
import com.lantransfer.engine.ports.ListResult
import com.lantransfer.engine.ports.ReadResult
import com.lantransfer.engine.ports.StoreResult
import com.lantransfer.engine.ports.WriteResult
import com.lantransfer.protocol.Bytes
import com.lantransfer.protocol.Bytes16
import com.lantransfer.protocol.DeviceId
import com.lantransfer.protocol.MessageId
import com.lantransfer.protocol.TransferId
import com.lantransfer.protocol.X25519KeyPair
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.test.UnconfinedTestDispatcher
import kotlinx.coroutines.test.resetMain
import kotlinx.coroutines.test.setMain
import org.junit.After
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotEquals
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
import org.robolectric.Shadows.shadowOf
import org.robolectric.shadows.ShadowStatFs
import android.webkit.MimeTypeMap
import android.content.Intent
import java.io.File
import java.security.KeyStore
import java.time.LocalDateTime
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey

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

    /** 软件 AES 密钥，代替 Robolectric 中没有的 AndroidKeyStore。 */
    private class SoftwareKeys(var available: Boolean) : IdentityKeySource {
        private var key: SecretKey? = null

        override fun find(): SecretKey? = key

        override fun getOrCreate(): SecretKey? =
            if (!available) null else key ?: KeyGenerator.getInstance("AES").apply { init(256) }.generateKey().also { key = it }
    }

    @Test
    fun identity_plainFileIsEncryptedOnceTheKeystoreIsAvailable() {
        // Keystore 不可用时写入的明文格式（格式字节 2）：Keystore 恢复后读取时改为加密保存（AU-L13）
        val priv = ByteArray(32) { (it + 1).toByte() }
        val kp = X25519KeyPair.fromPrivateKey(priv)
        val id = ByteArray(16) { 0x5A }
        val plainFile = byteArrayOf(2) + id + kp.privateKeyBytes() + kp.publicKey.toByteArray()
        identityFile.parentFile?.mkdirs()
        identityFile.writeBytes(plainFile)
        val keys = SoftwareKeys(available = false)
        fun store() = KeystoreIdentityStore(identityCtx, (ctx.applicationContext as LanTransferApp).settingsStore, SecureRandomRng, keys)

        // 仍不可用：照常读出，文件保持明文
        val first = store().loadOrCreate()
        assertTrue("got $first", first is IdentityLoad.Loaded)
        assertArrayEquals(plainFile, identityFile.readBytes())

        keys.available = true
        val second = store().loadOrCreate() as IdentityLoad.Loaded
        assertArrayEquals(id, second.identity.deviceId.value.toByteArray())
        val stored = identityFile.readBytes()
        assertEquals(1, stored[0].toInt())
        assertEquals(1 + 12 + 80 + 16, stored.size)
        assertFalse(stored.toList().windowed(32).any { it == kp.privateKeyBytes().toList() })

        // 加密后的文件能读回同一身份
        val third = store().loadOrCreate() as IdentityLoad.Loaded
        assertEquals(second.identity.deviceId, third.identity.deviceId)
        assertEquals(kp.publicKey, third.identity.keyPair.publicKey)
        identityFile.delete()
    }

    // ---- RV-D13：身份文件原子替换 ----

    @Test
    fun replaceAtomically_replacesTheFile_andOnRenameFailureLeavesTheOldFileIntact() {
        val dir = File(ctx.cacheDir, "atomic-${System.nanoTime()}").apply { mkdirs() }
        val target = File(dir, "identity.bin")
        com.lantransfer.app.platform.replaceAtomically(target, byteArrayOf(1, 2, 3))
        assertArrayEquals(byteArrayOf(1, 2, 3), target.readBytes())
        com.lantransfer.app.platform.replaceAtomically(target, byteArrayOf(4, 5))
        assertArrayEquals(byteArrayOf(4, 5), target.readBytes())
        // 改名失败：报告失败，原文件不变（不退回直接覆写），临时文件不留下
        val failed = runCatching {
            com.lantransfer.app.platform.replaceAtomically(target, byteArrayOf(9, 9, 9, 9)) { _, _ -> throw java.io.IOException("rename failed") }
        }
        assertTrue(failed.isFailure)
        assertArrayEquals(byteArrayOf(4, 5), target.readBytes())
        assertEquals(listOf("identity.bin"), dir.list()!!.toList())
        dir.deleteRecursively()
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

    // ---- AU-M7：并发提交同名文件不互相覆盖 ----

    @Test
    fun commitAs_usesTheExactName_neverOverwrites_andFindCommittedLocatesIt() {
        // AU-D17：引擎先选定名称并写库，再按这个名称不覆盖地改名；续传时按名称找回
        val dir = File(ctx.cacheDir, "recv-as-${System.nanoTime()}").apply { mkdirs() }
        val ref = DirRef.Path(dir.absolutePath)
        val storage = AndroidReceiveStorage(ctx, { listOf(ref) })
        File(dir, "taken.txt").writeText("old")
        val t = storage.createTemp(ref, TransferId(id16(0x51)), 0)
        val w = (storage.openAppend(t, 0) as WriteResult.Ok).value
        w.write("new".toByteArray())
        w.flushSync()
        w.close()

        assertEquals(CommitResult.NameTaken, storage.commitAs(t, "taken.txt"))
        assertEquals("old", File(dir, "taken.txt").readText())
        val ok = storage.commitAs(t, "exact.txt") as CommitResult.Ok
        assertEquals("exact.txt", ok.finalName)
        assertEquals("new", File(dir, "exact.txt").readText())

        val found = storage.findCommitted(ref, "exact.txt")
        assertNotNull(found)
        assertEquals(3L, found!!.length)
        assertEquals(ok.storedRef, found.result.storedRef)
        assertNull(storage.findCommitted(ref, "missing.txt"))
    }

    @Test
    fun commitAs_mediaStoreUpdateThatChangesNoRow_isAFailure_notASuccess() {
        // RV-D10：MediaStore 的 update 没有更新任何行（该项已被删除等）时，不能当作提交成功
        val media = Robolectric.buildContentProvider(CommitMediaProvider::class.java).create(MediaStore.AUTHORITY).get()
        val storage = AndroidReceiveStorage(ctx, { listOf(DirRef.Default) })
        val temp = TempRef("content://${MediaStore.AUTHORITY}/external/downloads/4242")
        media.updateResult = 0
        assertTrue(storage.commitAs(temp, "a.txt") is CommitResult.Failed)
        assertTrue(storage.commit(temp, "a.txt") is CommitResult.Failed)
        media.updateResult = 1
        assertEquals("a.txt", (storage.commitAs(temp, "a.txt") as CommitResult.Ok).finalName)
    }

    @Test
    fun commit_concurrentSameName_keepsEveryFile_andNeverOverwritesExisting() {
        val dir = File(ctx.cacheDir, "recv-${System.nanoTime()}").apply { mkdirs() }
        val ref = DirRef.Path(dir.absolutePath)
        val storage = AndroidReceiveStorage(ctx, { listOf(ref) })
        File(dir, "same.txt").writeText("existing")
        val n = 8
        val temps = (0 until n).map { i ->
            val t = storage.createTemp(ref, TransferId(id16(0x60 + i)), 0)
            val w = (storage.openAppend(t, 0) as WriteResult.Ok).value
            w.write("content-$i".toByteArray())
            w.flushSync()
            w.close()
            t
        }
        val start = java.util.concurrent.CountDownLatch(1)
        val results = java.util.concurrent.ConcurrentHashMap<Int, CommitResult>()
        val threads = temps.mapIndexed { i, t ->
            Thread {
                start.await()
                results[i] = storage.commit(t, "same.txt")
            }.also { it.start() }
        }
        start.countDown()
        threads.forEach { it.join(10_000) }
        val names = results.values.map { (it as CommitResult.Ok).finalName }
        assertEquals(n, names.toSet().size)
        assertTrue("same.txt" !in names)
        assertEquals("existing", File(dir, "same.txt").readText())
        val contents = names.map { File(dir, it).readText() }.toSet()
        assertEquals((0 until n).map { "content-$it" }.toSet(), contents)
    }

    // ---- A8：系统分享文件的私有副本 ----

    private fun shareProvider(content: ByteArray, name: String = "报告.pdf"): Uri {
        val provider = Robolectric.buildContentProvider(FakeShareProvider::class.java).create(FakeShareProvider.AUTHORITY).get()
        provider.file = File(ctx.cacheDir, "share-src-${System.nanoTime()}").apply { writeBytes(content) }
        provider.name = name
        // Robolectric 的 StatFs 默认报告 0 可用空间：登记副本目录所在位置有 400 MB 可用
        ShadowStatFs.registerStats(File(ctx.filesDir, "shared-copies").absolutePath, 100_000, 100_000, 100_000)
        ShadowStatFs.registerStats(File(copiesDir, "shared-copies").absolutePath, 100_000, 100_000, 100_000)
        return Uri.parse("content://${FakeShareProvider.AUTHORITY}/doc/1")
    }

    // 直接测试 AndroidSharedFileCopies 时用独立的目录：应用启动网络后会在后台清理 filesDir/shared-copies 中
    // 没有被待发送列表引用的副本，与测试中直接生成的副本并发，可能刚复制完就被删掉
    private val copiesDir: File by lazy { File(ctx.cacheDir, "copies-test-${System.nanoTime()}").apply { mkdirs() } }
    private val copiesCtx: Context by lazy {
        object : ContextWrapper(ctx) {
            override fun getApplicationContext(): Context = this

            override fun getFilesDir(): File = copiesDir
        }
    }

    @Test
    fun sharedCopy_keepsNameAndBytes_isAllowedAsSource_andIsDeletedWithItsDirectory() {
        val content = ByteArray(200_000) { (it % 251).toByte() }
        val uri = shareProvider(content)
        val copies = AndroidSharedFileCopies(copiesCtx)
        val sources = ContentResolverSourceFiles(ctx, AndroidOutgoingTextCache(ctx), copies)

        val meta = sources.describe(SourceRef(uri.toString()))
        assertNotNull(meta)
        assertEquals("报告.pdf", meta!!.name)
        assertEquals(content.size.toLong(), meta.size)

        val copy = copies.copy(uri, meta.name, meta.size, "d1", reserveBytes = 0)
        assertNotNull(copy)
        val file = File(Uri.parse(copy!!.value).path!!)
        assertEquals(File(File(copiesDir, "shared-copies"), "d1/报告.pdf").canonicalPath, file.canonicalPath)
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
        val traversal = SourceRef("file://" + File(copiesDir, "shared-copies").absolutePath + "/d1/../../secret.bin")
        assertFalse(copies.owns(traversal))
        assertFalse(sources.isAllowed(traversal))

        assertEquals(listOf(copy), copies.list())
        assertTrue(copies.delete(copy))
        assertFalse(file.parentFile!!.exists())
    }

    @Test
    fun sharedCopy_refusesOversizeLowSpaceAndChangedFiles_andLeavesNothingBehind() {
        val uri = shareProvider(ByteArray(1000) { 3 })
        val copies = AndroidSharedFileCopies(copiesCtx)
        val root = File(copiesDir, "shared-copies")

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
        val copies = AndroidSharedFileCopies(copiesCtx)
        val kept = copies.copy(uri, "a.txt", 10, "k", reserveBytes = 0)!!
        val dropped = copies.copy(uri, "a.txt", 10, "x", reserveBytes = 0)!!
        File(File(copiesDir, "shared-copies"), "empty").mkdirs()

        copies.deleteUnused(setOf(kept.value))
        assertEquals(listOf(kept), copies.list())
        assertFalse(File(Uri.parse(dropped.value).path!!).exists())
        assertFalse(File(File(copiesDir, "shared-copies"), "empty").exists())
    }

    // ---- AU-L11：复制在锁外进行，没有进度时放弃 ----

    @Test
    fun sharedCopy_stalledSource_isAbandonedAndLeavesNothing() {
        shareProvider(ByteArray(1)) // 登记副本目录的可用空间
        val copies = AndroidSharedFileCopies(copiesCtx)
        val closed = java.util.concurrent.CountDownLatch(1)
        // 永远不给数据、直到被关闭的输入流（模拟一直不结束的分享方）
        val never = object : java.io.InputStream() {
            override fun read(): Int = read(ByteArray(1), 0, 1)
            override fun read(b: ByteArray, off: Int, len: Int): Int {
                closed.await()
                throw java.io.IOException("closed")
            }
            override fun close() = closed.countDown()
        }
        val started = System.nanoTime()
        val r = copies.copy(Uri.parse("content://${FakeShareProvider.AUTHORITY}/doc/1"), "a.bin", 10, "stall", reserveBytes = 0, stallMs = 300) { never }
        assertNull(r)
        assertTrue((System.nanoTime() - started) / 1_000_000 < 5_000)
        assertTrue(File(copiesDir, "shared-copies").listFiles().orEmpty().none { it.name == "stall" })
    }

    // ---- RV-D8：唤醒锁续期 ----

    @Test
    fun wakeLockRenewal_holdAgainWhileHeld_restartsTheTimeout_soThereIsNoGap() {
        var now = 0L
        var expiresAt = Long.MIN_VALUE
        val pending = ArrayList<Pair<Long, Runnable>>()
        val renewal = WakeLockRenewal(
            acquire = { timeout -> expiresAt = now + timeout },
            schedule = { r, delay -> pending += (now + delay) to r },
            cancel = { r -> pending.removeAll { it.second === r } },
            stillNeeded = { true },
        )
        fun advanceTo(t: Long) {
            while (true) {
                val next = pending.minByOrNull { it.first }?.takeIf { it.first <= t } ?: break
                pending.remove(next)
                now = next.first
                assertTrue("锁在 ${now / 60_000} min 已到期", expiresAt > now)
                next.second.run()
            }
            now = t
        }
        renewal.hold()
        // 传输进行中回到前台：服务重新同步，再次 hold
        advanceTo(30 * 60_000L)
        renewal.hold()
        // 之后每一分钟检查一次，锁一直有效
        for (m in 31..300) {
            advanceTo(m * 60_000L)
            assertTrue("锁在 $m min 已到期", expiresAt > now)
        }
        renewal.stop()
        assertTrue(pending.isEmpty())
    }

    // ---- RV-L3：打开、读取信息和整次复制都有时限 ----

    @Test
    fun sharedCopy_openThatNeverReturns_isAbandonedAndTheStreamIsClosedLater() {
        shareProvider(ByteArray(1))
        val copies = AndroidSharedFileCopies(copiesCtx)
        val release = java.util.concurrent.CountDownLatch(1)
        val closed = java.util.concurrent.CountDownLatch(1)
        val late = object : java.io.InputStream() {
            override fun read(): Int = -1
            override fun close() = closed.countDown()
        }
        // 提供方 3 s 后才返回：没有打开时限时，这次复制要等满 3 s
        Thread {
            Thread.sleep(3_000)
            release.countDown()
        }.apply { isDaemon = true }.start()
        val started = System.nanoTime()
        val r = copies.copy(Uri.parse("content://${FakeShareProvider.AUTHORITY}/doc/1"), "a.bin", 10, "open", reserveBytes = 0, openTimeoutMs = 300) {
            release.await()
            late
        }
        assertNull(r)
        assertTrue((System.nanoTime() - started) / 1_000_000 < 2_000)
        assertTrue(File(copiesDir, "shared-copies").listFiles().orEmpty().none { it.name == "open" })
        // 放弃之后提供方才返回的流被关闭，不泄漏
        assertTrue(closed.await(10, java.util.concurrent.TimeUnit.SECONDS))
    }

    @Test
    fun sharedCopy_sourceThatTricklesBytes_isAbandonedAtTheTotalDeadline() {
        shareProvider(ByteArray(1))
        val copies = AndroidSharedFileCopies(copiesCtx)
        val closed = java.util.concurrent.atomic.AtomicBoolean(false)
        // 每 50 ms 给 1 个字节，共 80 个字节（约 4 s）：不会触发“没有进度”的时限，只有总时限能让它提前放弃
        val total = 80
        var sent = 0
        val trickle = object : java.io.InputStream() {
            override fun read(): Int = read(ByteArray(1), 0, 1)
            override fun read(b: ByteArray, off: Int, len: Int): Int {
                if (closed.get()) throw java.io.IOException("closed")
                if (sent >= total) return -1
                Thread.sleep(50)
                b[off] = 1
                sent++
                return 1
            }
            override fun close() = closed.set(true)
        }
        val started = System.nanoTime()
        val r = copies.copy(Uri.parse("content://${FakeShareProvider.AUTHORITY}/doc/1"), "a.bin", total.toLong(), "trickle", reserveBytes = 0, stallMs = 2_000, totalTimeoutMs = 1_000) { trickle }
        assertNull(r)
        assertTrue((System.nanoTime() - started) / 1_000_000 < 3_500)
        assertTrue(sent < total)
        assertTrue(File(copiesDir, "shared-copies").listFiles().orEmpty().none { it.name == "trickle" })
    }

    @Test
    fun providerCall_returnsTheResult_orNullOnTimeoutOrError() {
        assertEquals("ok", com.lantransfer.app.platform.providerCall(1_000) { "ok" })
        assertNull(com.lantransfer.app.platform.providerCall<String>(1_000) { throw IllegalStateException("x") })
        val started = System.nanoTime()
        assertNull(com.lantransfer.app.platform.providerCall(200) { Thread.sleep(3_000); "late" })
        assertTrue((System.nanoTime() - started) / 1_000_000 < 2_000)
        assertEquals(60_000L, AndroidSharedFileCopies.totalTimeoutFor(0))
        assertEquals(60_000L + 2_048_000L, AndroidSharedFileCopies.totalTimeoutFor(512L * 1024 * 1024))
    }

    @Test
    fun providerCall_resultProducedAtTheTimeout_isStillClosed() {
        // RC-13：工作线程刚拿到结果（交接已完成）时调用方超时，结果必须由调用方关闭，不能没人关闭
        val closed = java.util.concurrent.CountDownLatch(1)
        val result = com.lantransfer.app.platform.providerCall(
            timeoutMs = 100,
            onAbandoned = { _: String -> closed.countDown() },
            afterHandOff = { Thread.sleep(400) },
        ) { "stream" }
        assertNull(result)
        assertTrue(closed.await(5, java.util.concurrent.TimeUnit.SECONDS))

        // 调用方先放弃、之后才拿到结果：由工作线程关闭
        val closedLate = java.util.concurrent.CountDownLatch(1)
        assertNull(
            com.lantransfer.app.platform.providerCall(100, onAbandoned = { _: String -> closedLate.countDown() }) {
                Thread.sleep(400)
                "late"
            },
        )
        assertTrue(closedLate.await(5, java.util.concurrent.TimeUnit.SECONDS))
    }

    @Test
    fun sharedCopy_deleteUnused_skipsDirectoriesStillBeingCopied() {
        val uri = shareProvider(ByteArray(10) { 1 })
        val copies = AndroidSharedFileCopies(copiesCtx)
        val inFlight = copies.copy(uri, "a.txt", 10, "busy", reserveBytes = 0)!!
        copies.deleteUnused(emptySet(), keepDirs = setOf("busy"))
        assertTrue(File(Uri.parse(inFlight.value).path!!).exists())
        copies.deleteUnused(emptySet())
        assertFalse(File(Uri.parse(inFlight.value).path!!).exists())
    }

    // ---- AU-D10：发送时只移除发出的文件，进行中的发送引用的副本不删 ----

    /** Room 不允许在主线程读库（读失败时清理什么都不删）：清理相关的调用放到后台线程执行。 */
    private fun offMain(block: () -> Unit) {
        var error: Throwable? = null
        val t = Thread { try { block() } catch (e: Throwable) { error = e } }
        t.start()
        t.join(10_000)
        error?.let { throw it }
    }

    @Test
    fun finishSend_removesOnlySentFiles_andInFlightSendKeepsItsCopies() {
        val app = ctx.applicationContext as LanTransferApp
        val peer = DeviceId(id16(0x70))
        val uri = shareProvider(ByteArray(10) { 2 })
        val copy = app.sharedCopies.copy(uri, "c.txt", 10, "sendcopy", reserveBytes = 0)!!
        val r1 = SourceRef("content://com.example.docs/document/1")
        val r2 = SourceRef("content://com.example.docs/document/2")
        app.setPendingFiles(peer, listOf(copy, r1))
        assertTrue(app.beginSend(peer, listOf(copy, r1)))
        assertFalse(app.beginSend(peer, listOf(copy, r1))) // 进行中再次点击被忽略
        // 发送期间用户清空列表又加入新文件：副本仍被进行中的发送引用，不删除
        app.setPendingFiles(peer, listOf(r2))
        offMain { app.releaseUnusedSharedCopies() }
        assertTrue(File(Uri.parse(copy.value).path!!).exists())
        offMain { app.finishSend(peer, sent = true) }
        assertEquals(listOf(r2), app.getPendingFiles(peer))
        // 发送结束、副本不再被引用（测试中没有引擎任务）：删除
        assertFalse(File(Uri.parse(copy.value).path!!).exists())
        app.setPendingFiles(peer, emptyList())
    }

    @Test
    fun addPendingSources_grantsTakenForTheBatch_surviveAReleaseWhileAnotherFileIsBeingCopied() {
        val app = ctx.applicationContext as LanTransferApp
        val resolver = ctx.contentResolver
        val peer = DeviceId(id16(0x72))
        val slow = shareProvider(ByteArray(10) { 3 })
        // 应用路径的复制要求复制后至少保留 1 GiB：登记 4 GB 可用
        ShadowStatFs.registerStats(File(ctx.filesDir, "shared-copies").absolutePath, 1_000_000, 1_000_000, 1_000_000)
        // 先占满持久化授权预算，只留 1 个：本批第 1 个文件持久化，第 2 个只能复制（带写权限的授权不会被释放）
        val budget = 512 - 32 // LanTransferApp 的 GRANT_HEADROOM（API 30 起上限 512）
        val rw = Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_GRANT_WRITE_URI_PERMISSION
        val fillers = (0 until budget - 1).map { Uri.parse("content://com.example.fill/doc/$it") }
        fillers.forEach { resolver.takePersistableUriPermission(it, rw) }
        val persisted = Uri.parse("content://com.example.docs/document/persist")
        val entered = java.util.concurrent.CountDownLatch(1)
        val gate = java.util.concurrent.CountDownLatch(1)
        FakeShareProvider.openEntered = entered
        FakeShareProvider.openGate = gate
        try {
            var result: LanTransferApp.AddSourcesResult? = null
            val adding = Thread { result = app.addPendingSources(peer, listOf(persisted, slow)) }.apply { start() }
            val ok = entered.await(10, java.util.concurrent.TimeUnit.SECONDS)
            assertTrue(ok)
            assertTrue(resolver.persistedUriPermissions.any { it.uri == persisted })
            // 复制期间，另一次添加先释放未使用的授权
            offMain { app.addPendingSources(DeviceId(id16(0x73)), listOf(Uri.parse("content://com.example.none/doc/1"))) }
            assertTrue("本批已持久化的授权被释放", resolver.persistedUriPermissions.any { it.uri == persisted })
            gate.countDown()
            adding.join(10_000)
            assertEquals(false, result?.tooMany)
            assertEquals(SourceRef(persisted.toString()), app.getPendingFiles(peer).first())
        } finally {
            FakeShareProvider.openEntered = null
            FakeShareProvider.openGate = null
            gate.countDown()
            app.setPendingFiles(peer, emptyList())
            app.setPendingFiles(DeviceId(id16(0x73)), emptyList())
            fillers.forEach { runCatching { resolver.releasePersistableUriPermission(it, rw) } }
        }
    }

    @Test
    fun finishSend_whenNotSent_keepsTheList() {
        val app = ctx.applicationContext as LanTransferApp
        val peer = DeviceId(id16(0x71))
        val r1 = SourceRef("content://com.example.docs/document/1")
        app.setPendingFiles(peer, listOf(r1))
        assertTrue(app.beginSend(peer, listOf(r1)))
        app.finishSend(peer, sent = false)
        assertEquals(listOf(r1), app.getPendingFiles(peer))
        assertTrue(app.beginSend(peer, listOf(r1)))
        app.finishSend(peer, sent = false)
        app.setPendingFiles(peer, emptyList())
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

    @Test
    fun fileRecord_cannotBeDeletedWhileItsTaskIsWaitingRunningOrResuming() {
        // 20.9（AU-D22）：等待接收方响应、传输中、正在续传时不显示删除，其余状态（含已中断）可以删除
        val blocked = setOf(TaskState.OFFERING, TaskState.AWAITING_USER, TaskState.RUNNING, TaskState.RESUMING)
        for (s in TaskState.entries) assertEquals(s.name, s !in blocked, canDeleteFileRecord(s))
    }

    @Test
    fun problemNotification_showsTextForEveryStatusTheEngineCanReport() {
        // 引擎给出的代码：失败的文件状态，或 "INTERRUPTED:<原因>"。每一种都要有中文说明，不能显示代码本身（AU-D15）
        val fallback = UiText.statusTaskInterrupted(ctx)
        val codes = listOf(FileState.READ_FAILED, FileState.CHECKSUM_FAILED, FileState.WRITE_FAILED).map { it.name } +
            com.lantransfer.domain.InterruptReason.entries.map { "INTERRUPTED:${it.name}" }
        for (code in codes) {
            val text = problemStatusText(ctx, code)
            assertNotEquals(code, fallback, text)
            assertFalse(code, text.any { it in 'A'..'Z' || it == '_' })
        }
        assertEquals(fallback, problemStatusText(ctx, "INTERRUPTED:null"))
    }

    @Test
    fun externalStorageDocumentUri_mapsDirectPathsToTheDocumentsProvider() {
        // Android 8/9 的默认接收目录是直接路径：交给文件管理器时用外部存储提供方的文档 URI，不用 file://（AU-D14）
        val root = File(ctx.cacheDir, "ext-root")
        val dir = File(root, "Download/LanTransfer").apply { mkdirs() }
        assertEquals(
            "content://com.android.externalstorage.documents/document/primary%3ADownload%2FLanTransfer",
            externalStorageDocumentUri(dir, root).toString(),
        )
        assertEquals("content://com.android.externalstorage.documents/document/primary%3A", externalStorageDocumentUri(root, root).toString())
        assertNull(externalStorageDocumentUri(File(ctx.cacheDir, "elsewhere"), root))
    }

    @Test
    fun freeBytesOf_treatsAFilesystemWithoutBlocksAsUnknown() {
        // SAF 提供方返回的不是真实文件（如云盘的管道）时总块数为 0：按“无法获知”处理，不能当成没有空间（AU-D11）
        assertEquals(4096L * 10, freeBytesOf(blocks = 100, availableBlocks = 10, blockSize = 4096))
        assertEquals(0L, freeBytesOf(blocks = 100, availableBlocks = 0, blockSize = 4096))
        assertNull(freeBytesOf(blocks = 0, availableBlocks = 0, blockSize = 4096))
        assertNull(freeBytesOf(blocks = 100, availableBlocks = 10, blockSize = 0))
    }

    @Test
    fun openFile_choosesTheAppByTheSavedExtension_notByThePeerSuppliedType() {
        // 对端把 PDF 标成安装包类型（AU-L12）：打开时按本机文件名的扩展名推断类型
        assertEquals("application/pdf", MimeTypeMap.getSingleton().getMimeTypeFromExtension("pdf"))
        val app = ctx.applicationContext as android.app.Application
        val shadowApp = shadowOf(app)
        val locator = AndroidFileLocator(ctx)

        // content:// 地址（MediaStore / SAF 保存的文件即为此形式）；名称取自提供方的 DISPLAY_NAME
        val pdf = shareProvider(ByteArray(4), "报告.pdf")
        assertEquals(LocateResult.OK, locator.openFile(StoredFileRef(pdf.toString()), "application/vnd.android.package-archive"))
        val first = shadowApp.nextStartedActivity
        assertEquals(Intent.ACTION_VIEW, first.action)
        assertEquals("application/pdf", first.type)

        // 扩展名推断不出类型：不用对端的类型，交给用户选择应用
        val unknown = shareProvider(ByteArray(4), "data.zzunknown")
        assertEquals(LocateResult.OK, locator.openFile(StoredFileRef(unknown.toString()), "text/html"))
        assertEquals("*/*", shadowApp.nextStartedActivity.type)
    }

    @OptIn(ExperimentalCoroutinesApi::class)
    private fun <T> onTestMain(block: suspend () -> T): T {
        Dispatchers.setMain(UnconfinedTestDispatcher())
        try {
            return runBlocking { block() }
        } finally {
            Dispatchers.resetMain()
        }
    }

    @Test
    fun clipboard_inBackground_writesWithoutReadBack_andMarksSensitive() {
        // Android 10 起后台读不到剪贴板（读回得到 null）：后台自动复制只写入，不能报告失败（AU-D13）
        val cm = ctx.getSystemService(Context.CLIPBOARD_SERVICE) as ClipboardManager
        val text = "密码 a\r\nb\u0000c"
        val bg = AndroidClipboard(ctx, isForeground = { false }, readBack = { null })
        assertEquals(ClipWrite.Ok, onTestMain { bg.writeText(text) })
        val clip = cm.primaryClip!!
        assertEquals(text, clip.getItemAt(0).text.toString())
        // 标记为敏感内容（AU-L15）
        assertTrue(clip.description.extras!!.getBoolean(AndroidClipboard.EXTRA_IS_SENSITIVE))
    }

    @Test
    fun clipboard_inForeground_stillVerifiesByReadingBack() {
        val unreadable = AndroidClipboard(ctx, isForeground = { true }, readBack = { null })
        assertEquals(ClipWrite.Failed, onTestMain { unreadable.writeText("x") })
        val changed = AndroidClipboard(ctx, isForeground = { true }, readBack = { "y" })
        assertEquals(ClipWrite.Failed, onTestMain { changed.writeText("x") })
        val normal = AndroidClipboard(ctx, isForeground = { true })
        assertEquals(ClipWrite.Ok, onTestMain { normal.writeText("中文\uD83D\uDE00\n") })
    }

    @Test
    fun foregroundServiceStop_isDeferredUntilTheStartRequestIsHandled() {
        // RC-4：发出启动请求后、服务进入前台之前停止，系统会终止应用；这段时间的停止推迟到服务处理完启动请求
        val app = ctx.applicationContext as LanTransferApp
        val shadow = shadowOf(app)
        fun setBackground(on: Boolean) {
            assertTrue(app.settingsStore.update { it.copy(backgroundReceive = on) } is StoreResult.Ok)
        }
        fun drainStops(): Int {
            var n = 0
            while (shadow.nextStoppedService != null) n++
            return n
        }
        try {
            setBackground(true)
            app.syncForegroundServiceState()
            drainStops()
            assertNotNull(shadow.peekNextStartedService())

            // 启动请求尚未处理：不 stopService
            setBackground(false)
            app.syncForegroundServiceState()
            assertEquals(0, drainStops())

            // 服务处理启动请求时得知不再需要运行，自行停止；之后的停止照常直接执行
            assertFalse(app.onForegroundServiceStartHandled())
            setBackground(true)
            app.syncForegroundServiceState()
            assertTrue(app.onForegroundServiceStartHandled())
            setBackground(false)
            app.syncForegroundServiceState()
            assertEquals(1, drainStops())
        } finally {
            setBackground(false)
        }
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

/** 只够测试提交的 MediaStore 提供方（RV-D10）：查询总是空的，update 返回 [updateResult]。 */
class CommitMediaProvider : ContentProvider() {
    @Volatile
    var updateResult = 1

    override fun onCreate(): Boolean = true

    override fun query(uri: Uri, projection: Array<out String>?, selection: String?, selectionArgs: Array<out String>?, sortOrder: String?): Cursor =
        MatrixCursor(projection ?: arrayOf(MediaStore.Downloads._ID))

    override fun getType(uri: Uri): String? = null

    override fun insert(uri: Uri, values: ContentValues?): Uri? = null

    override fun delete(uri: Uri, selection: String?, selectionArgs: Array<out String>?): Int = 0

    override fun update(uri: Uri, values: ContentValues?, selection: String?, selectionArgs: Array<out String>?): Int = updateResult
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

    override fun openFile(uri: Uri, mode: String): ParcelFileDescriptor {
        openEntered?.countDown()
        openGate?.await(10, java.util.concurrent.TimeUnit.SECONDS)
        return ParcelFileDescriptor.open(requireNotNull(file), ParcelFileDescriptor.MODE_READ_ONLY)
    }

    override fun insert(uri: Uri, values: ContentValues?): Uri? = null

    override fun delete(uri: Uri, selection: String?, selectionArgs: Array<out String>?): Int = 0

    override fun update(uri: Uri, values: ContentValues?, selection: String?, selectionArgs: Array<out String>?): Int = 0

    companion object {
        const val AUTHORITY = "com.example.share"

        /** 非 null 时 openFile 先通知 [openEntered]，再等 [openGate] 放行（模拟复制很慢的分享方，RV-D9）。 */
        @Volatile
        var openEntered: java.util.concurrent.CountDownLatch? = null

        @Volatile
        var openGate: java.util.concurrent.CountDownLatch? = null
    }
}
