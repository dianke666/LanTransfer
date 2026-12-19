package com.lantransfer.app.platform

import android.Manifest
import android.content.ContentResolver
import android.content.ContentValues
import android.content.Context
import android.content.pm.PackageManager
import android.database.Cursor
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.os.Environment
import android.os.StatFs
import android.provider.DocumentsContract
import android.provider.MediaStore
import android.provider.OpenableColumns
import android.system.Os
import android.webkit.MimeTypeMap
import androidx.core.content.ContextCompat
import androidx.core.net.toUri
import com.lantransfer.app.ui.text.UiText
import com.lantransfer.domain.DirRef
import com.lantransfer.domain.DirStatus
import com.lantransfer.domain.FsProfile
import com.lantransfer.domain.NameCollisionResolver
import com.lantransfer.domain.SourceRef
import com.lantransfer.domain.SourceStat
import com.lantransfer.domain.StoredFileRef
import com.lantransfer.domain.TempInfo
import com.lantransfer.domain.TempRef
import com.lantransfer.engine.ports.ChunkReader
import com.lantransfer.engine.ports.CommitResult
import com.lantransfer.engine.ports.CommittedFile
import com.lantransfer.engine.ports.IoResult
import com.lantransfer.engine.ports.OutgoingTextCache
import com.lantransfer.engine.ports.ReadResult
import com.lantransfer.engine.ports.ReceiveStorage
import com.lantransfer.engine.ports.SourceFiles
import com.lantransfer.engine.ports.SourceMeta
import com.lantransfer.engine.ports.TempWriter
import com.lantransfer.engine.ports.WriteResult
import com.lantransfer.protocol.Bytes16
import com.lantransfer.protocol.TransferId
import java.io.File
import java.io.FileInputStream
import java.io.FileOutputStream
import java.io.IOException
import java.io.RandomAccessFile

/**
 * Android 接收存储适配（设计 C6.2、需求 16.1–16.14、17.7）：
 * - 默认目录：API 29+ 使用 MediaStore.Downloads（RelativePath = Download/LanTransfer/，IS_PENDING=1 -> 0）；
 *   API 26–28 使用公共 Downloads/LanTransfer/.lantransfer-tmp/ -> 原子重命名。
 * - 自定义目录（SAF DirRef.Tree）：在授权目录内使用 .lt-probe 探写与 .lt-<tid>-<index>.part 临时文件。
 */
class AndroidReceiveStorage(
    private val context: Context,
    private val knownDirs: () -> List<DirRef>,
    /** 已保存的该任务该文件的临时文件引用（进程重启后续传时复用，A1）。 */
    private val storedTemp: (TransferId, Int) -> TempRef? = { _, _ -> null },
) : ReceiveStorage {
    private val resolver = context.applicationContext.contentResolver
    private val tempMeta = HashMap<String, TempRecord>()

    /**
     * 提交互斥（AU-M7）：几个接收任务的写盘协程会同时提交，“查重名”和“改名”之间不能交错，
     * 否则两个同名文件都会判定为不重名、后改名的覆盖先改名的（Linux 的 rename 会替换已有文件）。
     */
    private val commitLock = Any()

    private data class TempRecord(val dir: DirRef, val task: TransferId, val index: Int)

    /** API 26–28 接收到默认公共下载目录需要 WRITE_EXTERNAL_STORAGE 运行时权限，且尚未授予（A2）。 */
    fun needsLegacyWritePermission(dir: DirRef): Boolean =
        dir == DirRef.Default &&
            Build.VERSION.SDK_INT < Build.VERSION_CODES.Q &&
            ContextCompat.checkSelfPermission(context, Manifest.permission.WRITE_EXTERNAL_STORAGE) != PackageManager.PERMISSION_GRANTED

    override fun probe(dir: DirRef): DirStatus = when (dir) {
        DirRef.Default -> {
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                DirStatus.USABLE
            } else if (needsLegacyWritePermission(dir)) {
                DirStatus.NOT_WRITABLE
            } else {
                val target = legacyDefaultDir()
                if (target.exists()) {
                    if (target.isDirectory && target.canWrite()) DirStatus.USABLE else DirStatus.NOT_WRITABLE
                } else {
                    val parent = target.parentFile
                    if (parent != null && (parent.exists() || parent.mkdirs())) DirStatus.USABLE else DirStatus.CANNOT_CREATE
                }
            }
        }
        is DirRef.Tree -> if (isSafWritable(Uri.parse(dir.uri))) DirStatus.USABLE else DirStatus.NOT_WRITABLE
        is DirRef.Path -> {
            val f = File(dir.path)
            if (f.exists()) {
                if (f.isDirectory && f.canWrite()) DirStatus.USABLE else DirStatus.NOT_WRITABLE
            } else {
                DirStatus.USABLE
            }
        }
    }

    override fun ensureDirectory(dir: DirRef): Boolean = when (dir) {
        DirRef.Default -> {
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                true
            } else {
                val d = legacyDefaultDir()
                val tmp = File(d, LEGACY_TMP_DIR)
                (d.exists() || d.mkdirs()) && (tmp.exists() || tmp.mkdirs())
            }
        }
        is DirRef.Tree -> isSafWritable(Uri.parse(dir.uri))
        is DirRef.Path -> {
            val d = File(dir.path)
            d.exists() || d.mkdirs()
        }
    }

    override fun isWritable(dir: DirRef): Boolean = when (dir) {
        DirRef.Default -> probe(dir) == DirStatus.USABLE
        is DirRef.Tree -> isSafWritable(Uri.parse(dir.uri))
        is DirRef.Path -> runCatching {
            val d = File(dir.path)
            if (!d.exists() && !d.mkdirs()) return@runCatching false
            val probeFile = File(d, ".lt-probe")
            probeFile.writeBytes(ByteArray(1))
            probeFile.delete()
            true
        }.getOrDefault(false)
    }

    override fun freeSpace(dir: DirRef): Long? = runCatching {
        val path = when (dir) {
            DirRef.Default -> Environment.getExternalStoragePublicDirectory(Environment.DIRECTORY_DOWNLOADS)
            is DirRef.Path -> File(dir.path)
            is DirRef.Tree -> return@runCatching safFreeSpace(Uri.parse(dir.uri))
        }
        if (path.exists()) StatFs(path.absolutePath).availableBytes else null
    }.getOrNull()

    /**
     * SAF 目录所在存储的可用空间（AU-D11）：在目录中建一个探测文件，对它的文件描述符做 fstatvfs。
     * 以前总按内部存储计算，目录在 SD 卡或 U 盘上时结果不对。提供方给出的不是真实文件（例如云盘提供方返回管道）时，
     * 统计信息中的总块数为 0，返回 null，按“无法获知可用空间”处理，不做空间检查（OfferPrecheck）。
     */
    private fun safFreeSpace(treeUri: Uri): Long? {
        val docId = DocumentsContract.getTreeDocumentId(treeUri)
        val parentDoc = DocumentsContract.buildDocumentUriUsingTree(treeUri, docId)
        val probe = DocumentsContract.createDocument(resolver, parentDoc, SourceMeta.OCTET_STREAM, ".lt-probe") ?: return null
        try {
            return resolver.openFileDescriptor(probe, "w")?.use { pfd ->
                val st = Os.fstatvfs(pfd.fileDescriptor)
                freeBytesOf(st.f_blocks, st.f_bavail, st.f_frsize)
            }
        } finally {
            runCatching { DocumentsContract.deleteDocument(resolver, probe) }
        }
    }

    override fun exists(dir: DirRef, name: String): Boolean = when (dir) {
        DirRef.Default -> {
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                queryMediaStoreItem(name) != null
            } else {
                File(legacyDefaultDir(), name).exists()
            }
        }
        is DirRef.Tree -> findSafChild(Uri.parse(dir.uri), name) != null
        is DirRef.Path -> File(dir.path, name).exists()
    }

    override fun createTemp(dir: DirRef, task: TransferId, index: Int): TempRef {
        val partName = ".lt-${task.value.toHex()}-$index.part"
        return when (dir) {
            DirRef.Default -> {
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                    // 续传必须写回原来的待定项：先用内存或已保存的引用，再按名称查（含 IS_PENDING=1 的项），都没有才新建
                    val known = knownTempRef(dir, task, index)?.takeIf { isPendingMediaStoreItem(it) }
                    val uri = known?.let { Uri.parse(it.value) }
                        ?: queryMediaStorePending(partName)
                        ?: insertMediaStorePending(partName)
                    TempRef(uri.toString()).also { synchronized(tempMeta) { tempMeta[it.value] = TempRecord(dir, task, index) } }
                } else {
                    val tmpDir = File(legacyDefaultDir(), LEGACY_TMP_DIR).apply { mkdirs() }
                    val file = File(tmpDir, partName)
                    TempRef(file.absolutePath).also { synchronized(tempMeta) { tempMeta[it.value] = TempRecord(dir, task, index) } }
                }
            }
            is DirRef.Tree -> {
                val treeUri = Uri.parse(dir.uri)
                val existing = findSafChild(treeUri, partName)
                val docUri = existing ?: createSafDocument(treeUri, partName)
                TempRef(docUri.toString()).also { synchronized(tempMeta) { tempMeta[it.value] = TempRecord(dir, task, index) } }
            }
            is DirRef.Path -> {
                val tmpDir = File(dir.path, LEGACY_TMP_DIR).apply { mkdirs() }
                val file = File(tmpDir, partName)
                TempRef(file.absolutePath).also { synchronized(tempMeta) { tempMeta[it.value] = TempRecord(dir, task, index) } }
            }
        }
    }

    /**
     * 截断到 [offset] 后追加。临时文件比 [offset] 短时返回 Failed：
     * 不能用 0 填充缺失的部分继续写（前缀哈希来自原临时文件，填 0 后校验仍会通过，A1）。
     */
    override fun openAppend(temp: TempRef, offset: Long): WriteResult<TempWriter> {
        return try {
            if (temp.value.startsWith("content://")) {
                val uri = Uri.parse(temp.value)
                val pfd = resolver.openFileDescriptor(uri, "rw")
                    ?: return WriteResult.Failed("无法打开临时文件")
                val fos = FileOutputStream(pfd.fileDescriptor)
                if (offset > 0 && runCatching { fos.channel.size() }.getOrDefault(-1L) < offset) {
                    runCatching { fos.close() }
                    runCatching { pfd.close() }
                    return WriteResult.Failed(UiText.errorTempIncomplete(context))
                }
                fos.channel.truncate(offset)
                fos.channel.position(offset)
                WriteResult.Ok(PfdTempWriter(pfd, fos))
            } else {
                val file = File(temp.value)
                file.parentFile?.mkdirs()
                val raf = RandomAccessFile(file, "rw")
                if (raf.length() < offset) {
                    runCatching { raf.close() }
                    return WriteResult.Failed(UiText.errorTempIncomplete(context))
                }
                raf.setLength(offset)
                raf.seek(offset)
                WriteResult.Ok(RafTempWriter(raf))
            }
        } catch (e: Throwable) {
            WriteResult.Failed(e.message ?: "无法写入临时文件")
        }
    }

    override fun openRead(temp: TempRef): ReadResult<ChunkReader> {
        return try {
            if (temp.value.startsWith("content://")) {
                val uri = Uri.parse(temp.value)
                val stream = resolver.openInputStream(uri)
                    ?: return ReadResult.Failed("无法读取临时文件")
                ReadResult.Ok(StreamChunkReader(stream))
            } else {
                val file = File(temp.value)
                if (!file.exists()) return ReadResult.Failed("临时文件不存在")
                ReadResult.Ok(StreamChunkReader(FileInputStream(file)))
            }
        } catch (e: Throwable) {
            ReadResult.Failed(e.message ?: "无法读取临时文件")
        }
    }

    override fun length(temp: TempRef): Long? = runCatching {
        if (temp.value.startsWith("content://")) {
            val uri = Uri.parse(temp.value)
            resolver.openFileDescriptor(uri, "r")?.use { it.statSize.takeIf { s -> s >= 0 } }
        } else {
            val f = File(temp.value)
            if (f.exists()) f.length() else null
        }
    }.getOrNull()

    override fun commit(temp: TempRef, sanitizedName: String): CommitResult = synchronized(commitLock) { commitLocked(temp, sanitizedName) }

    /** 按 [finalName] 不覆盖地提交（AU-D17）；三种目录的做法与 [commitLocked] 相同，只是名称已被占用时返回 NameTaken。 */
    override fun commitAs(temp: TempRef, finalName: String): CommitResult = synchronized(commitLock) {
        val meta = synchronized(tempMeta) { tempMeta[temp.value] }
        val dir = meta?.dir ?: DirRef.Default
        try {
            when {
                dir is DirRef.Default && Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q && temp.value.startsWith("content://") -> {
                    if (exists(dir, finalName)) return@synchronized CommitResult.NameTaken
                    val uri = Uri.parse(temp.value)
                    val values = ContentValues().apply {
                        put(MediaStore.Downloads.DISPLAY_NAME, finalName)
                        put(MediaStore.Downloads.IS_PENDING, 0)
                    }
                    // RV-D10：没有更新任何行（该项已被删除等）时提交失败。以前照样返回成功，任务记为完成，文件却不存在
                    if (resolver.update(uri, values, null, null) <= 0) return@synchronized CommitResult.Failed(COMMIT_NOT_APPLIED)
                    // MediaProvider 遇到重名时可能自行改名：以实际的名称为准
                    val actual = displayNameOf(uri) ?: finalName
                    CommitResult.Ok(actual, "Download/$DEFAULT_SUBDIR/$actual", StoredFileRef(uri.toString()))
                }
                dir is DirRef.Tree && temp.value.startsWith("content://") -> {
                    if (findSafChild(Uri.parse(dir.uri), finalName) != null) return@synchronized CommitResult.NameTaken
                    val srcUri = Uri.parse(temp.value)
                    // RV-D10：renameDocument 在提供方出错时返回 null（名称未变时返回原 URI），按提交失败处理
                    val renamed = DocumentsContract.renameDocument(resolver, srcUri, finalName)
                        ?: return@synchronized CommitResult.Failed(COMMIT_NOT_APPLIED)
                    val actual = displayNameOf(renamed) ?: finalName
                    CommitResult.Ok(actual, "${formatTreeDisplayPath(dir.uri)}/$actual", StoredFileRef(renamed.toString()))
                }
                else -> {
                    val dest = File(directDir(dir).apply { mkdirs() }, finalName)
                    try {
                        // 不带 REPLACE_EXISTING：目标已存在时抛 FileAlreadyExistsException，不覆盖（AU-M7）
                        java.nio.file.Files.move(File(temp.value).toPath(), dest.toPath())
                    } catch (_: java.nio.file.FileAlreadyExistsException) {
                        return@synchronized CommitResult.NameTaken
                    }
                    CommitResult.Ok(dest.name, dest.absolutePath, StoredFileRef(dest.absolutePath))
                }
            }
        } catch (e: Throwable) {
            CommitResult.Failed(e.message ?: "提交接收文件失败")
        }
    }

    override fun findCommitted(dir: DirRef, finalName: String): CommittedFile? = runCatching {
        when (dir) {
            DirRef.Default -> if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                // 默认查询不含待定项（IS_PENDING = 1），查到的就是已提交的文件
                queryMediaStoreItem(finalName)?.let { uri ->
                    sizeOf(uri)?.let { CommittedFile(CommitResult.Ok(finalName, "Download/$DEFAULT_SUBDIR/$finalName", StoredFileRef(uri.toString())), it) }
                }
            } else {
                directCommitted(dir, finalName)
            }
            is DirRef.Tree -> findSafChild(Uri.parse(dir.uri), finalName)?.let { uri ->
                sizeOf(uri)?.let { CommittedFile(CommitResult.Ok(finalName, "${formatTreeDisplayPath(dir.uri)}/$finalName", StoredFileRef(uri.toString())), it) }
            }
            is DirRef.Path -> directCommitted(dir, finalName)
        }
    }.getOrNull()

    /**
     * MediaStore 的临时文件就是最终文件（RV-D1）：该项仍在下载集合中、已不是待定项（IS_PENDING = 0）时，
     * 返回实际的名称（MediaProvider 遇到重名时可能自行改名）与长度。按 authority、downloads 段与 id 识别，
     * 不比较 URI 的字面写法（insert 可能返回 external 或 external_primary 卷）。其他目录的临时文件与最终文件是两个文件，返回 null。
     */
    override fun committedTemp(temp: TempRef): CommittedFile? = runCatching {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.Q || !temp.value.startsWith("content://")) return@runCatching null
        val uri = Uri.parse(temp.value)
        if (uri.authority != MediaStore.AUTHORITY || "downloads" !in uri.pathSegments) return@runCatching null
        val id = uri.lastPathSegment?.toLongOrNull() ?: return@runCatching null
        val proj = arrayOf(MediaStore.Downloads.DISPLAY_NAME, MediaStore.Downloads.SIZE, MediaStore.Downloads.IS_PENDING)
        queryDownloadsIncludingPending(proj, "${MediaStore.Downloads._ID} = ?", arrayOf(id.toString()))?.use { c ->
            if (!c.moveToFirst() || c.getInt(2) != 0) return@use null
            val name = c.getString(0) ?: return@use null
            val size = if (c.isNull(1)) sizeOf(uri) else c.getLong(1)
            size?.let { CommittedFile(CommitResult.Ok(name, "Download/$DEFAULT_SUBDIR/$name", StoredFileRef(temp.value)), it) }
        }
    }.getOrNull()

    private fun directDir(dir: DirRef): File = when (dir) {
        is DirRef.Path -> File(dir.path)
        else -> legacyDefaultDir()
    }

    private fun directCommitted(dir: DirRef, finalName: String): CommittedFile? {
        val f = File(directDir(dir), finalName)
        if (!f.isFile) return null
        return CommittedFile(CommitResult.Ok(f.name, f.absolutePath, StoredFileRef(f.absolutePath)), f.length())
    }

    private fun displayNameOf(uri: Uri): String? = runCatching {
        resolver.query(uri, arrayOf(OpenableColumns.DISPLAY_NAME), null, null, null)?.use { c -> if (c.moveToFirst()) c.getString(0) else null }
    }.getOrNull()

    private fun sizeOf(uri: Uri): Long? = runCatching {
        resolver.query(uri, arrayOf(OpenableColumns.SIZE), null, null, null)?.use { c ->
            if (c.moveToFirst() && !c.isNull(0)) c.getLong(0) else null
        }
    }.getOrNull()

    private fun commitLocked(temp: TempRef, sanitizedName: String): CommitResult {
        val meta = synchronized(tempMeta) { tempMeta[temp.value] }
        val dir = meta?.dir ?: DirRef.Default
        val finalName = NameCollisionResolver.resolve(sanitizedName, FsProfile.ANDROID, exists = { candidate ->
            exists(dir, candidate)
        })
        return try {
            when {
                dir is DirRef.Default && Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q && temp.value.startsWith("content://") -> {
                    val uri = Uri.parse(temp.value)
                    val values = ContentValues().apply {
                        put(MediaStore.Downloads.DISPLAY_NAME, finalName)
                        put(MediaStore.Downloads.IS_PENDING, 0)
                    }
                    if (resolver.update(uri, values, null, null) <= 0) return CommitResult.Failed(COMMIT_NOT_APPLIED) // RV-D10
                    val fullPath = "Download/$DEFAULT_SUBDIR/$finalName"
                    CommitResult.Ok(finalName, fullPath, StoredFileRef(uri.toString()))
                }
                dir is DirRef.Tree && temp.value.startsWith("content://") -> {
                    val srcUri = Uri.parse(temp.value)
                    val renamed = DocumentsContract.renameDocument(resolver, srcUri, finalName)
                        ?: return CommitResult.Failed(COMMIT_NOT_APPLIED) // RV-D10
                    val displayDir = formatTreeDisplayPath(dir.uri)
                    CommitResult.Ok(finalName, "$displayDir/$finalName", StoredFileRef(renamed.toString()))
                }
                else -> {
                    val srcFile = File(temp.value)
                    val targetDir = when (dir) {
                        is DirRef.Path -> File(dir.path)
                        else -> legacyDefaultDir()
                    }.apply { mkdirs() }
                    // 不覆盖已存在的文件（AU-M7）：Files.move 不带 REPLACE_EXISTING，目标已存在时抛 FileAlreadyExistsException，
                    // 例如其他应用刚好建了同名文件；此时换下一个序号再试
                    var name = finalName
                    var startAt = 1
                    var moved: File? = null
                    for (attempt in 0 until MAX_COMMIT_ATTEMPTS) {
                        val dest = File(targetDir, name)
                        try {
                            java.nio.file.Files.move(srcFile.toPath(), dest.toPath())
                            moved = dest
                            break
                        } catch (_: java.nio.file.FileAlreadyExistsException) {
                            startAt++
                            name = NameCollisionResolver.resolve(sanitizedName, FsProfile.ANDROID, exists = { File(targetDir, it).exists() }, startAt = startAt)
                        }
                    }
                    val dest = moved ?: return CommitResult.Failed("重名冲突次数过多")
                    CommitResult.Ok(dest.name, dest.absolutePath, StoredFileRef(dest.absolutePath))
                }
            }
        } catch (e: Throwable) {
            CommitResult.Failed(e.message ?: "提交接收文件失败")
        }
    }

    override fun delete(temp: TempRef): Boolean = runCatching {
        synchronized(tempMeta) { tempMeta.remove(temp.value) }
        if (temp.value.startsWith("content://")) {
            val uri = Uri.parse(temp.value)
            runCatching { DocumentsContract.deleteDocument(resolver, uri) }.getOrElse {
                resolver.delete(uri, null, null) > 0
            }
        } else {
            File(temp.value).delete()
        }
    }.getOrDefault(false)

    override fun listTemps(): List<TempInfo> {
        val out = mutableListOf<TempInfo>()
        // 1. API 29+ MediaStore pending items
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            runCatching {
                val proj = arrayOf(
                    MediaStore.Downloads._ID,
                    MediaStore.Downloads.DISPLAY_NAME,
                    MediaStore.Downloads.DATE_MODIFIED,
                )
                val sel = "${MediaStore.Downloads.IS_PENDING} = 1 AND ${MediaStore.Downloads.RELATIVE_PATH} LIKE ?"
                queryDownloadsIncludingPending(proj, sel, arrayOf("%$DEFAULT_SUBDIR%"))?.use { c ->
                    while (c.moveToNext()) {
                        val id = c.getLong(0)
                        val name = c.getString(1) ?: continue
                        val modMs = c.getLong(2) * 1000L
                        val uri = Uri.withAppendedPath(MediaStore.Downloads.EXTERNAL_CONTENT_URI, id.toString())
                        out += TempInfo(TempRef(uri.toString()), parseTransferId(name), modMs)
                    }
                }
            }
        }
        // 2. Legacy / path directories
        for (dir in knownDirs().distinct()) {
            val tmpFolder = when (dir) {
                DirRef.Default -> if (Build.VERSION.SDK_INT < Build.VERSION_CODES.Q) File(legacyDefaultDir(), LEGACY_TMP_DIR) else null
                is DirRef.Path -> File(dir.path, LEGACY_TMP_DIR)
                is DirRef.Tree -> null
            } ?: continue
            tmpFolder.listFiles()?.forEach { f ->
                if (f.isFile && f.name.endsWith(".part")) {
                    out += TempInfo(TempRef(f.absolutePath), parseTransferId(f.name), f.lastModified())
                }
            }
        }
        return out
    }

    fun formatDirDisplay(dir: DirRef): String = when (dir) {
        DirRef.Default -> "Download/$DEFAULT_SUBDIR"
        is DirRef.Tree -> formatTreeDisplayPath(dir.uri)
        is DirRef.Path -> dir.path
    }

    private fun legacyDefaultDir(): File =
        File(Environment.getExternalStoragePublicDirectory(Environment.DIRECTORY_DOWNLOADS), DEFAULT_SUBDIR)

    private fun queryMediaStoreItem(displayName: String): Uri? {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.Q) return null
        val proj = arrayOf(MediaStore.Downloads._ID)
        val sel = "${MediaStore.Downloads.DISPLAY_NAME} = ? AND ${MediaStore.Downloads.RELATIVE_PATH} LIKE ?"
        return resolver.query(
            MediaStore.Downloads.EXTERNAL_CONTENT_URI,
            proj,
            sel,
            arrayOf(displayName, "%$DEFAULT_SUBDIR%"),
            null,
        )?.use { c ->
            if (c.moveToFirst()) Uri.withAppendedPath(MediaStore.Downloads.EXTERNAL_CONTENT_URI, c.getLong(0).toString()) else null
        }
    }

    private fun queryMediaStorePending(partName: String): Uri? {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.Q) return null
        val proj = arrayOf(MediaStore.Downloads._ID)
        // MediaProvider 可能给以“.”开头的显示名加“_”前缀（不允许隐藏文件），两种写法都查
        val sel = "(${MediaStore.Downloads.DISPLAY_NAME} = ? OR ${MediaStore.Downloads.DISPLAY_NAME} = ?) AND " +
            "${MediaStore.Downloads.IS_PENDING} = 1"
        return queryDownloadsIncludingPending(proj, sel, arrayOf(partName, "_$partName"))?.use { c ->
            if (c.moveToFirst()) Uri.withAppendedPath(MediaStore.Downloads.EXTERNAL_CONTENT_URI, c.getLong(0).toString()) else null
        }
    }

    /**
     * 查询 MediaStore.Downloads 且包含 IS_PENDING=1 的待定项：查询默认排除待定项（A1），
     * API 30+ 用 QUERY_ARG_MATCH_PENDING = MATCH_INCLUDE，API 29 用 setIncludePending。
     */
    @androidx.annotation.RequiresApi(Build.VERSION_CODES.Q)
    private fun queryDownloadsIncludingPending(projection: Array<String>, selection: String, args: Array<String>): Cursor? =
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
            val queryArgs = Bundle().apply {
                putString(ContentResolver.QUERY_ARG_SQL_SELECTION, selection)
                putStringArray(ContentResolver.QUERY_ARG_SQL_SELECTION_ARGS, args)
                putInt(MediaStore.QUERY_ARG_MATCH_PENDING, MediaStore.MATCH_INCLUDE)
            }
            resolver.query(MediaStore.Downloads.EXTERNAL_CONTENT_URI, projection, queryArgs, null)
        } else {
            @Suppress("DEPRECATION")
            val uri = MediaStore.setIncludePending(MediaStore.Downloads.EXTERNAL_CONTENT_URI)
            resolver.query(uri, projection, selection, args, null)
        }

    /** 本进程内或已保存的该任务该文件的临时文件引用。 */
    private fun knownTempRef(dir: DirRef, task: TransferId, index: Int): TempRef? {
        val inMemory = synchronized(tempMeta) {
            tempMeta.entries.firstOrNull { (_, r) -> r.dir == dir && r.task == task && r.index == index }?.key
        }
        return inMemory?.let { TempRef(it) } ?: runCatching { storedTemp(task, index) }.getOrNull()
    }

    /** [ref] 是下载集合中仍处于待定状态（IS_PENDING=1，尚未提交）的项。 */
    @androidx.annotation.RequiresApi(Build.VERSION_CODES.Q)
    private fun isPendingMediaStoreItem(ref: TempRef): Boolean = runCatching {
        // insert 返回的 URI 可能是 external 或 external_primary 卷：按 authority、downloads 段与 id 识别，不比较字面前缀
        val uri = Uri.parse(ref.value)
        if (uri.authority != MediaStore.AUTHORITY || "downloads" !in uri.pathSegments) return@runCatching false
        val id = uri.lastPathSegment?.toLongOrNull() ?: return@runCatching false
        val sel = "${MediaStore.Downloads._ID} = ? AND ${MediaStore.Downloads.IS_PENDING} = 1"
        queryDownloadsIncludingPending(arrayOf(MediaStore.Downloads._ID), sel, arrayOf(id.toString()))?.use { it.moveToFirst() } ?: false
    }.getOrDefault(false)

    @androidx.annotation.RequiresApi(Build.VERSION_CODES.Q)
    private fun insertMediaStorePending(partName: String): Uri {
        val values = ContentValues().apply {
            put(MediaStore.Downloads.DISPLAY_NAME, partName)
            put(MediaStore.Downloads.MIME_TYPE, SourceMeta.OCTET_STREAM)
            put(MediaStore.Downloads.RELATIVE_PATH, "${Environment.DIRECTORY_DOWNLOADS}/$DEFAULT_SUBDIR")
            put(MediaStore.Downloads.IS_PENDING, 1)
        }
        return resolver.insert(MediaStore.Downloads.EXTERNAL_CONTENT_URI, values)
            ?: throw IOException("无法在下载目录创建临时文件")
    }

    private fun isSafWritable(treeUri: Uri): Boolean = runCatching {
        val docId = DocumentsContract.getTreeDocumentId(treeUri)
        val parentDoc = DocumentsContract.buildDocumentUriUsingTree(treeUri, docId)
        val probe = DocumentsContract.createDocument(resolver, parentDoc, "application/octet-stream", ".lt-probe")
            ?: return@runCatching false
        DocumentsContract.deleteDocument(resolver, probe)
        true
    }.getOrDefault(false)

    private fun findSafChild(treeUri: Uri, displayName: String): Uri? = runCatching {
        val parentId = DocumentsContract.getTreeDocumentId(treeUri)
        val childrenUri = DocumentsContract.buildChildDocumentsUriUsingTree(treeUri, parentId)
        val proj = arrayOf(DocumentsContract.Document.COLUMN_DOCUMENT_ID, DocumentsContract.Document.COLUMN_DISPLAY_NAME)
        resolver.query(childrenUri, proj, null, null, null)?.use { c ->
            while (c.moveToNext()) {
                if (c.getString(1) == displayName) {
                    return@runCatching DocumentsContract.buildDocumentUriUsingTree(treeUri, c.getString(0))
                }
            }
        }
        null
    }.getOrNull()

    private fun createSafDocument(treeUri: Uri, displayName: String): Uri {
        val parentId = DocumentsContract.getTreeDocumentId(treeUri)
        val parentDoc = DocumentsContract.buildDocumentUriUsingTree(treeUri, parentId)
        return DocumentsContract.createDocument(resolver, parentDoc, SourceMeta.OCTET_STREAM, displayName)
            ?: throw IOException("无法在所选目录创建临时文件")
    }

    private fun formatTreeDisplayPath(uriStr: String): String = runCatching {
        val docId = DocumentsContract.getTreeDocumentId(Uri.parse(uriStr))
        docId.replace("primary:", "内部存储/")
    }.getOrDefault(uriStr)

    private fun parseTransferId(rawName: String): TransferId? {
        val name = rawName.removePrefix("_") // MediaProvider 可能加的前缀，见 queryMediaStorePending
        if (!name.startsWith(".lt-") || !name.endsWith(".part")) return null
        val hex = name.removePrefix(".lt-").substringBefore('-')
        if (hex.length != 32) return null
        return runCatching {
            val bytes = ByteArray(16) { i -> hex.substring(i * 2, i * 2 + 2).toInt(16).toByte() }
            TransferId(Bytes16.of(bytes))
        }.getOrNull()
    }

    companion object {
        const val DEFAULT_SUBDIR = "LanTransfer"

        /** 提交没有生效（MediaStore 没有更新任何行、SAF 改名失败）时的写入失败说明（RV-D10）。 */
        internal const val COMMIT_NOT_APPLIED = "提交接收文件失败"
        private const val LEGACY_TMP_DIR = ".lantransfer-tmp"

        /** 提交时目标被占用后换序号重试的次数上限（AU-M7，与 Windows 一致）。 */
        private const val MAX_COMMIT_ATTEMPTS = 256
    }
}

private class PfdTempWriter(
    private val pfd: android.os.ParcelFileDescriptor,
    private val fos: FileOutputStream,
) : TempWriter {
    override fun write(b: ByteArray, off: Int, len: Int): IoResult = try {
        fos.write(b, off, len)
        IoResult.Ok
    } catch (e: IOException) {
        IoResult.Failed(e.message ?: "写入失败")
    }

    override fun flushSync(): IoResult = try {
        fos.flush()
        fos.fd.sync()
        IoResult.Ok
    } catch (e: IOException) {
        IoResult.Failed(e.message ?: "落盘失败")
    }

    override fun close() {
        runCatching { fos.close() }
        runCatching { pfd.close() }
    }
}

private class RafTempWriter(private val raf: RandomAccessFile) : TempWriter {
    override fun write(b: ByteArray, off: Int, len: Int): IoResult = try {
        raf.write(b, off, len)
        IoResult.Ok
    } catch (e: IOException) {
        IoResult.Failed(e.message ?: "写入失败")
    }

    override fun flushSync(): IoResult = try {
        raf.fd.sync()
        IoResult.Ok
    } catch (e: IOException) {
        IoResult.Failed(e.message ?: "落盘失败")
    }

    override fun close() {
        runCatching { raf.close() }
    }
}

private class StreamChunkReader(private val input: java.io.InputStream) : ChunkReader {
    override fun read(buf: ByteArray, off: Int, len: Int): ReadResult<Int> = try {
        val n = input.read(buf, off, len)
        ReadResult.Ok(n)
    } catch (e: IOException) {
        ReadResult.Failed(e.message ?: "读取失败")
    }

    override fun close() {
        runCatching { input.close() }
    }
}

/**
 * Android 源文件读取适配（设计 C5.2、需求 14.4、14.9）：
 * 读取其他应用提供的 content://；file:// 只接受本应用“以 .txt 文件发送”的缓存文件，
 * 指向本应用自身 ContentProvider 的 content:// 一律拒绝，避免外部传入的引用读出应用私有文件（A4）。
 */
class ContentResolverSourceFiles(
    private val context: Context,
    private val textCache: OutgoingTextCache,
    private val sharedCopies: AndroidSharedFileCopies? = null,
) : SourceFiles {
    private val resolver = context.applicationContext.contentResolver
    private val ownPackage = context.packageName

    /** [ref] 是否允许作为发送源。 */
    fun isAllowed(ref: SourceRef): Boolean {
        val uri = runCatching { Uri.parse(ref.value) }.getOrNull() ?: return false
        return when (uri.scheme?.lowercase()) {
            // file:// 只接受本应用为发送准备的文件：.txt 缓存与系统分享文件的副本
            "file" -> textCache.owns(ref) || sharedCopies?.owns(ref) == true
            "content" -> {
                // ContentResolver 接受 “userId@authority” 形式并去掉前缀后再解析：比较前同样去掉，避免绕过检查
                val authority = uri.authority?.substringAfterLast('@')?.lowercase() ?: return false
                val own = ownPackage.lowercase()
                authority != own && !authority.startsWith("$own.")
            }
            else -> false
        }
    }

    override fun describe(ref: SourceRef): SourceMeta? {
        if (!isAllowed(ref)) return null
        if (ref.value.startsWith("file://")) {
            val file = File(Uri.parse(ref.value).path ?: return null)
            if (!file.exists()) return null
            val mime = guessMime(file.name)
            return SourceMeta(
                name = file.name,
                size = if (file.isDirectory) 0L else file.length(),
                mtime = file.lastModified(),
                mime = mime,
                isDirectory = file.isDirectory,
            )
        }
        val uri = Uri.parse(ref.value)
        return runCatching {
            val mime = resolver.getType(uri)?.takeIf { it.isNotBlank() } ?: SourceMeta.OCTET_STREAM
            val isDir = mime == DocumentsContract.Document.MIME_TYPE_DIR
            var name: String? = null
            var size: Long? = null
            var mtime: Long? = null
            resolver.query(uri, null, null, null, null)?.use { c ->
                if (c.moveToFirst()) {
                    val nameIdx = c.getColumnIndex(OpenableColumns.DISPLAY_NAME)
                    if (nameIdx >= 0) name = c.getString(nameIdx)
                    val sizeIdx = c.getColumnIndex(OpenableColumns.SIZE)
                    if (sizeIdx >= 0 && !c.isNull(sizeIdx)) size = c.getLong(sizeIdx)
                    val modIdx = c.getColumnIndex(DocumentsContract.Document.COLUMN_LAST_MODIFIED)
                    if (modIdx >= 0 && !c.isNull(modIdx)) mtime = c.getLong(modIdx)
                }
            }
            val resolvedSize = size ?: resolver.openFileDescriptor(uri, "r")?.use { it.statSize.takeIf { s -> s >= 0 } }
                ?: return@runCatching null
            SourceMeta(
                name = name?.takeIf { it.isNotBlank() } ?: uri.lastPathSegment ?: "file",
                size = resolvedSize,
                mtime = mtime,
                mime = sanitizeMime(mime),
                isDirectory = isDir,
            )
        }.getOrNull()
    }

    override fun stat(ref: SourceRef): SourceStat? = describe(ref)?.let { SourceStat(it.size, it.mtime) }

    override fun open(ref: SourceRef, offset: Long): ReadResult<ChunkReader> {
        if (!isAllowed(ref)) return ReadResult.Failed("无法打开源文件")
        return try {
            val stream = if (ref.value.startsWith("file://")) {
                val file = File(Uri.parse(ref.value).path ?: return ReadResult.Failed("无效路径"))
                FileInputStream(file)
            } else {
                resolver.openInputStream(Uri.parse(ref.value)) ?: return ReadResult.Failed("无法打开源文件")
            }
            if (offset > 0) {
                var remaining = offset
                val skipBuf = ByteArray(8192)
                while (remaining > 0) {
                    val skipped = stream.skip(remaining)
                    if (skipped > 0) {
                        remaining -= skipped
                    } else {
                        val n = stream.read(skipBuf, 0, minOf(skipBuf.size.toLong(), remaining).toInt())
                        if (n < 0) {
                            stream.close()
                            return ReadResult.Failed("源文件偏移超出长度")
                        }
                        remaining -= n
                    }
                }
            }
            ReadResult.Ok(StreamChunkReader(stream))
        } catch (e: Throwable) {
            ReadResult.Failed(e.message ?: "无法读取源文件")
        }
    }

    private fun guessMime(name: String): String = when (name.substringAfterLast('.', "").lowercase()) {
        "txt" -> "text/plain"
        "jpg", "jpeg" -> "image/jpeg"
        "png" -> "image/png"
        "pdf" -> "application/pdf"
        "mp4" -> "video/mp4"
        "mp3" -> "audio/mpeg"
        "zip" -> "application/zip"
        // 系统分享文件的副本可以是任意类型：其余按系统的扩展名表推断，接收方据此选择打开它的应用
        else -> name.substringAfterLast('.', "").takeIf { it.isNotEmpty() }
            ?.let { MimeTypeMap.getSingleton().getMimeTypeFromExtension(it.lowercase()) }
            ?.let(::sanitizeMime)
            ?: SourceMeta.OCTET_STREAM
    }

    private fun sanitizeMime(mime: String): String =
        if (mime.length <= 255 && mime.all { it in ' '..'~' }) mime else SourceMeta.OCTET_STREAM
}

/** fstatvfs 结果换算为可用字节数；总块数或块大小为 0（不是真实的文件系统）时返回 null（AU-D11）。 */
internal fun freeBytesOf(blocks: Long, availableBlocks: Long, blockSize: Long): Long? =
    if (blocks <= 0 || blockSize <= 0 || availableBlocks < 0) null else availableBlocks * blockSize

/** “以 .txt 文件发送”的缓存目录（cacheDir/outgoing-text/，设计 M4）。 */
class AndroidOutgoingTextCache(context: Context) : OutgoingTextCache {
    private val root = File(context.applicationContext.cacheDir, "outgoing-text")

    override fun write(dirName: String, fileName: String, content: ByteArray): WriteResult<SourceRef> = try {
        val dir = File(root, dirName).apply { mkdirs() }
        val file = File(dir, fileName)
        file.writeBytes(content)
        WriteResult.Ok(SourceRef(Uri.fromFile(file).toString()))
    } catch (e: Throwable) {
        WriteResult.Failed(e.message ?: "写入临时文本文件失败")
    }

    override fun list(): List<SourceRef> =
        root.listFiles()?.flatMap { sub ->
            sub.listFiles()?.filter { it.isFile }?.map { SourceRef(Uri.fromFile(it).toString()) }.orEmpty()
        }.orEmpty()

    override fun owns(ref: SourceRef): Boolean {
        if (!ref.value.startsWith("file://")) return false
        val path = Uri.parse(ref.value).path ?: return false
        return runCatching { File(path).canonicalPath.startsWith(root.canonicalPath + File.separator) }.getOrDefault(false)
    }

    override fun delete(ref: SourceRef): Boolean {
        if (!owns(ref)) return false
        val path = Uri.parse(ref.value).path ?: return false
        val parent = File(path).parentFile ?: return false
        return parent.deleteRecursively()
    }
}

/**
 * 在独立线程中调用分享方的内容提供方（RV-L3）：[timeoutMs] 内没有结果时放弃并返回 null，调用方按“无法复制”处理。
 * 阻塞在提供方中的线程无法中断；放弃之后它返回的结果交给 [onAbandoned]（例如关闭打开的流）。[block] 抛出异常时同样返回 null。
 * RC-13：结果归谁由一次比较并交换决定。工作线程先拿到结果时结果交给调用方，调用方此时已超时就自己关闭；
 * 调用方先放弃时由工作线程关闭。以前两边分别读、写标志，结果恰好在超时时产生会没人关闭。
 * [afterHandOff] 只供测试在交接之后插入等待。
 */
internal fun <T : Any> providerCall(
    timeoutMs: Long,
    onAbandoned: (T) -> Unit = {},
    afterHandOff: () -> Unit = {},
    block: () -> T?,
): T? {
    val decided = java.util.concurrent.atomic.AtomicBoolean(false)
    val future = PROVIDER_CALLS.submit(
        java.util.concurrent.Callable<T?> {
            val r = block()
            if (r != null && !decided.compareAndSet(false, true)) {
                // 调用方已经放弃
                runCatching { onAbandoned(r) }
                return@Callable null
            }
            afterHandOff()
            r
        },
    )
    return try {
        future.get(timeoutMs, java.util.concurrent.TimeUnit.MILLISECONDS)
    } catch (_: java.util.concurrent.TimeoutException) {
        if (!decided.compareAndSet(false, true)) {
            // 工作线程已经拿到结果、正在返回：等它返回后关闭
            runCatching { future.get() }.getOrNull()?.let { r -> runCatching { onAbandoned(r) } }
        }
        null
    } catch (_: java.util.concurrent.ExecutionException) {
        null
    } catch (_: InterruptedException) {
        Thread.currentThread().interrupt()
        null
    }
}

/** 调用分享方提供方的线程（守护线程，按需创建；阻塞在提供方中的线程放弃后不再复用）。 */
private val PROVIDER_CALLS = java.util.concurrent.Executors.newCachedThreadPool { r ->
    Thread(r, "share-provider-call").apply { isDaemon = true }
}

/**
 * 系统分享传入、拿不到持久化读权限的文件的私有副本（A8）：filesDir/shared-copies/<随机 hex>/<原文件名>。
 * 分享方给的临时读权限在本应用界面关闭或进程结束后失效，复制一份才能在离开应用后继续发送和续传。
 * 放在 filesDir 而不是 cacheDir：系统空间紧张时会清理 cacheDir，未完成任务的源文件不能被清掉。
 * 副本由 [LanTransferApp] 在不再被待发送列表和未结束任务引用时删除。
 */
class AndroidSharedFileCopies(context: Context) {
    private val app = context.applicationContext
    private val resolver = app.contentResolver
    private val root = File(app.filesDir, "shared-copies")

    /**
     * 把 [uri]（名称 [name]、大小 [size]）复制到新的子目录 [dirName] 中，返回副本的 file:// 引用。
     * 超过 [maxBytes]、复制后剩余空间会少于 [reserveBytes]、读取失败或读到的长度与 [size] 不符时返回 null，
     * 已写入的部分一并删除（调用方改为直接引用原 URI）。耗时与文件大小成正比，须在 IO 线程调用。
     */
    fun copy(
        uri: Uri,
        name: String,
        size: Long,
        dirName: String,
        maxBytes: Long = MAX_COPY_BYTES,
        reserveBytes: Long = FREE_SPACE_RESERVE,
        stallMs: Long = STALL_TIMEOUT_MS,
        openTimeoutMs: Long = PROVIDER_CALL_TIMEOUT_MS,
        totalTimeoutMs: Long = totalTimeoutFor(size),
        open: (Uri) -> java.io.InputStream? = { resolver.openInputStream(it) },
    ): SourceRef? {
        if (size < 0 || size > maxBytes) return null
        var dir: File? = null
        return try {
            root.mkdirs()
            if (StatFs(root.absolutePath).availableBytes - size < reserveBytes) return null
            dir = File(root, dirName).apply { mkdirs() }
            val file = File(dir, safeName(name))
            var copied = 0L
            // RV-L3：打开也限时。分享方的提供方可能在 openFile 中一直不返回，以前这次复制会一直占住线程
            val input = providerCall(openTimeoutMs, onAbandoned = { runCatching { it.close() } }) { open(uri) } ?: run {
                dir.deleteRecursively()
                return null
            }
            // 看门狗（AU-L11）：连续 [stallMs] 没有读到新数据时关闭输入流，阻塞中的 read 随之抛出异常，这次复制放弃。
            // RV-L3：整次复制另有总时限 [totalTimeoutMs]，对方每隔不到 [stallMs] 给 1 个字节也会在到期后放弃
            val startedAt = System.nanoTime()
            val progress = java.util.concurrent.atomic.AtomicLong(startedAt)
            val stalled = java.util.concurrent.atomic.AtomicBoolean(false)
            val watchdog = WATCHDOG.scheduleWithFixedDelay({
                val now = System.nanoTime()
                val expired = now - progress.get() > stallMs * 1_000_000 || now - startedAt > totalTimeoutMs * 1_000_000
                if (expired && stalled.compareAndSet(false, true)) {
                    runCatching { input.close() }
                }
            }, WATCHDOG_TICK_MS, WATCHDOG_TICK_MS, java.util.concurrent.TimeUnit.MILLISECONDS)
            try {
                input.use { ins ->
                    FileOutputStream(file).use { out ->
                        val buf = ByteArray(64 * 1024)
                        while (true) {
                            val n = ins.read(buf)
                            if (stalled.get()) throw IOException("source stalled while copying")
                            if (n < 0) break
                            progress.set(System.nanoTime())
                            copied += n
                            // 实际内容比声明的大小长：不是一个稳定的文件，不复制
                            if (copied > size) throw IOException("source grew while copying")
                            out.write(buf, 0, n)
                        }
                        out.fd.sync()
                    }
                }
            } finally {
                watchdog.cancel(false)
            }
            if (copied != size) throw IOException("source size changed while copying")
            SourceRef(Uri.fromFile(file).toString())
        } catch (e: Throwable) {
            dir?.deleteRecursively()
            null
        }
    }

    /** [ref] 是否是本目录中的副本（防路径穿越：按规范路径比较）。 */
    fun owns(ref: SourceRef): Boolean {
        if (!ref.value.startsWith("file://")) return false
        val path = ref.value.toUri().path ?: return false
        return runCatching { File(path).canonicalPath.startsWith(root.canonicalPath + File.separator) }.getOrDefault(false)
    }

    /** 全部副本的引用。 */
    fun list(): List<SourceRef> =
        root.listFiles()?.flatMap { sub ->
            sub.listFiles()?.filter { it.isFile }?.map { SourceRef(Uri.fromFile(it).toString()) }.orEmpty()
        }.orEmpty()

    /** 删除 [ref] 所在的整个子目录；不是本目录中的副本时返回 false。 */
    fun delete(ref: SourceRef): Boolean {
        if (!owns(ref)) return false
        val parent = ref.value.toUri().path?.let { File(it).parentFile } ?: return false
        return parent.deleteRecursively()
    }

    /** 删除不在 [keep] 中的副本及其子目录，以及没有文件的空子目录；[keepDirs] 中的子目录（正在复制）不动。 */
    fun deleteUnused(keep: Set<String>, keepDirs: Set<String> = emptySet()) {
        root.listFiles()?.forEach { sub ->
            if (sub.name in keepDirs) return@forEach
            val files = sub.listFiles()?.filter { it.isFile }.orEmpty()
            if (files.none { Uri.fromFile(it).toString() in keep }) sub.deleteRecursively()
        }
    }

    companion object {
        /** 超过这个大小的分享文件不复制（直接引用原 URI，离开应用后可能无法续传）。 */
        const val MAX_COPY_BYTES = 512L * 1024 * 1024

        /** 复制时连续这么久读不到新数据就放弃（AU-L11）。 */
        const val STALL_TIMEOUT_MS = 30_000L

        /** 打开分享的文件、读取它的名称和大小时，等待分享方提供方的时限（RV-L3）。 */
        const val PROVIDER_CALL_TIMEOUT_MS = 30_000L

        /** 整次复制的总时限 = 60 s + 按每秒 256 KiB 计算的时间（RV-L3）；512 MiB 约 35 分钟。 */
        internal fun totalTimeoutFor(size: Long): Long = 60_000L + maxOf(size, 0L) * 1000 / (256 * 1024)

        /** 看门狗检查进度的间隔。 */
        private const val WATCHDOG_TICK_MS = 1_000L

        /** 所有复制共用的看门狗线程（守护线程，不阻止进程退出）。 */
        private val WATCHDOG = java.util.concurrent.Executors.newSingleThreadScheduledExecutor { r ->
            Thread(r, "shared-copy-watchdog").apply { isDaemon = true }
        }

        /** 复制后至少保留的剩余空间，避免把存储写满影响接收和系统。 */
        const val FREE_SPACE_RESERVE = 1024L * 1024 * 1024

        /** 副本文件名：保留原名（对端看到的名称），去掉路径分隔符与控制字符，按 UTF‑8 截到 255 字节以内。 */
        internal fun safeName(raw: String): String {
            val cleaned = raw.map { if (it == '/' || it == '\\' || it == '\u0000' || it.isISOControl()) '_' else it }
                .joinToString("").trim().ifEmpty { "file" }
                .let { if (it == "." || it == "..") "file" else it }
            if (cleaned.toByteArray(Charsets.UTF_8).size <= 255) return cleaned
            val dot = cleaned.lastIndexOf('.')
            val ext = if (dot > 0 && cleaned.length - dot <= 16) cleaned.substring(dot) else ""
            var base = cleaned.substring(0, cleaned.length - ext.length)
            while ((base + ext).toByteArray(Charsets.UTF_8).size > 255 && base.isNotEmpty()) {
                base = base.substring(0, base.offsetByCodePoints(base.length, -1).coerceAtLeast(0))
            }
            return base + ext
        }
    }
}
