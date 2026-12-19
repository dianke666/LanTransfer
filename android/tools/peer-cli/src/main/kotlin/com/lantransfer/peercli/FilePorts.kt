package com.lantransfer.peercli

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
import java.io.IOException
import java.nio.ByteBuffer
import java.nio.channels.FileChannel
import java.nio.file.FileAlreadyExistsException
import java.nio.file.Files
import java.nio.file.LinkOption
import java.nio.file.Path
import java.nio.file.Paths
import java.nio.file.StandardOpenOption
import java.util.concurrent.ConcurrentHashMap

// 文件端口的 java.nio 实现（设计 C5.2）：接收目录下的隐藏子目录 .lantransfer-tmp/ 存放临时文件 <transferId>-<index>.part，
// 提交时不覆盖地改名（目标已存在时 Files.move 失败）。与 Windows 端 FileSystemReceiveStorage 的约定一致，便于场景脚本检查残留。

internal const val TEMP_DIR_NAME = ".lantransfer-tmp"

internal class DirectoryReceiveStorage(private val defaultDir: Path, private val profile: FsProfile) : ReceiveStorage {
    private val commitGate = Any()
    private val tempPattern = Regex("^([0-9a-fA-F]{32})-(\\d+)\\.part$")

    private fun resolve(dir: DirRef): Path = when (dir) {
        DirRef.Default -> defaultDir
        is DirRef.Path -> Paths.get(dir.path)
        is DirRef.Tree -> defaultDir
    }

    override fun probe(dir: DirRef): DirStatus {
        val p = resolve(dir)
        if (Files.isDirectory(p)) return if (Files.isWritable(p)) DirStatus.USABLE else DirStatus.NOT_WRITABLE
        var cur: Path? = p.parent
        while (cur != null && !Files.exists(cur)) cur = cur.parent
        return if (cur != null && Files.isDirectory(cur) && Files.isWritable(cur)) DirStatus.USABLE else DirStatus.CANNOT_CREATE
    }

    override fun ensureDirectory(dir: DirRef): Boolean = try {
        val p = resolve(dir)
        Files.createDirectories(p)
        Files.isWritable(p)
    } catch (_: IOException) {
        false
    }

    override fun isWritable(dir: DirRef): Boolean = resolve(dir).let { Files.isDirectory(it) && Files.isWritable(it) }

    override fun freeSpace(dir: DirRef): Long? {
        var cur: Path? = resolve(dir)
        while (cur != null && !Files.exists(cur)) cur = cur.parent
        return try {
            cur?.let { Files.getFileStore(it).usableSpace }
        } catch (_: IOException) {
            null
        }
    }

    override fun exists(dir: DirRef, name: String): Boolean = Files.exists(resolve(dir).resolve(name), LinkOption.NOFOLLOW_LINKS)

    override fun createTemp(dir: DirRef, task: TransferId, index: Int): TempRef =
        TempRef(resolve(dir).resolve(TEMP_DIR_NAME).resolve("${task.value.toHex()}-$index.part").toAbsolutePath().toString())

    override fun openAppend(temp: TempRef, offset: Long): WriteResult<TempWriter> = try {
        val p = Paths.get(temp.value)
        Files.createDirectories(p.parent)
        val ch = FileChannel.open(p, StandardOpenOption.CREATE, StandardOpenOption.WRITE)
        // 临时文件比 offset 短时失败，不能改为从 0 写（与两端的正式实现一致）
        if (offset < 0 || offset > ch.size()) {
            ch.close()
            WriteResult.Failed("临时文件比续传位置短")
        } else {
            ch.truncate(offset)
            ch.position(offset)
            WriteResult.Ok(ChannelTempWriter(ch))
        }
    } catch (e: IOException) {
        WriteResult.Failed(e.message ?: e.javaClass.simpleName)
    }

    override fun openRead(temp: TempRef): ReadResult<ChunkReader> = openChannelReader(Paths.get(temp.value), 0)

    override fun length(temp: TempRef): Long? = try {
        val p = Paths.get(temp.value)
        if (Files.isRegularFile(p)) Files.size(p) else null
    } catch (_: IOException) {
        null
    }

    override fun commit(temp: TempRef, sanitizedName: String): CommitResult {
        val src = Paths.get(temp.value)
        if (!Files.isRegularFile(src)) return CommitResult.Failed("临时文件不存在")
        val dir = src.parent.parent
        val dirRef = DirRef.Path(dir.toString())
        synchronized(commitGate) {
            val taken = HashSet<String>()
            repeat(MAX_ATTEMPTS) {
                val name = NameCollisionResolver.resolve(sanitizedName, profile, exists = { n -> n in taken || exists(dirRef, n) })
                when (val r = move(src, dir, name)) {
                    CommitResult.NameTaken -> taken += name
                    else -> return r
                }
            }
        }
        return CommitResult.Failed("重名冲突次数过多")
    }

    override fun commitAs(temp: TempRef, finalName: String): CommitResult {
        val src = Paths.get(temp.value)
        if (!Files.isRegularFile(src)) return CommitResult.Failed("临时文件不存在")
        synchronized(commitGate) {
            return move(src, src.parent.parent, finalName)
        }
    }

    private fun move(src: Path, dir: Path, name: String): CommitResult = try {
        Files.createDirectories(dir)
        val dest = dir.resolve(name)
        if (Files.exists(dest, LinkOption.NOFOLLOW_LINKS)) {
            CommitResult.NameTaken
        } else {
            Files.move(src, dest)
            CommitResult.Ok(name, dest.toAbsolutePath().toString(), StoredFileRef(dest.toAbsolutePath().toString()))
        }
    } catch (_: FileAlreadyExistsException) {
        CommitResult.NameTaken
    } catch (e: IOException) {
        CommitResult.Failed(e.message ?: e.javaClass.simpleName)
    }

    override fun findCommitted(dir: DirRef, finalName: String): CommittedFile? = try {
        val p = resolve(dir).resolve(finalName)
        if (Files.isRegularFile(p, LinkOption.NOFOLLOW_LINKS)) {
            val full = p.toAbsolutePath().toString()
            CommittedFile(CommitResult.Ok(p.fileName.toString(), full, StoredFileRef(full)), Files.size(p))
        } else {
            null
        }
    } catch (_: IOException) {
        null
    }

    override fun delete(temp: TempRef): Boolean = try {
        Files.deleteIfExists(Paths.get(temp.value))
    } catch (_: IOException) {
        false
    }

    override fun listTemps(): List<TempInfo> {
        val tmp = defaultDir.resolve(TEMP_DIR_NAME)
        if (!Files.isDirectory(tmp)) return emptyList()
        return try {
            Files.newDirectoryStream(tmp, "*.part").use { ds ->
                ds.mapNotNull { p ->
                    val m = tempPattern.matchEntire(p.fileName.toString())
                    val id = m?.let { TransferId(Bytes16.ofHex(it.groupValues[1].lowercase())) }
                    runCatching { TempInfo(TempRef(p.toAbsolutePath().toString()), id, Files.getLastModifiedTime(p).toMillis()) }.getOrNull()
                }
            }
        } catch (_: IOException) {
            emptyList()
        }
    }

    private companion object {
        const val MAX_ATTEMPTS = 256
    }
}

private class ChannelTempWriter(private val ch: FileChannel) : TempWriter {
    override fun write(b: ByteArray, off: Int, len: Int): IoResult = try {
        val buf = ByteBuffer.wrap(b, off, len)
        while (buf.hasRemaining()) ch.write(buf)
        IoResult.Ok
    } catch (e: IOException) {
        IoResult.Failed(e.message ?: e.javaClass.simpleName)
    }

    override fun flushSync(): IoResult = try {
        ch.force(true)
        IoResult.Ok
    } catch (e: IOException) {
        IoResult.Failed(e.message ?: e.javaClass.simpleName)
    }

    override fun close() {
        runCatching { ch.close() }
    }
}

private class ChannelChunkReader(private val ch: FileChannel) : ChunkReader {
    override fun read(buf: ByteArray, off: Int, len: Int): ReadResult<Int> = try {
        val n = ch.read(ByteBuffer.wrap(buf, off, len))
        ReadResult.Ok(if (n <= 0) -1 else n)
    } catch (e: IOException) {
        ReadResult.Failed(e.message ?: e.javaClass.simpleName)
    }

    override fun close() {
        runCatching { ch.close() }
    }
}

private fun openChannelReader(p: Path, offset: Long): ReadResult<ChunkReader> = try {
    val ch = FileChannel.open(p, StandardOpenOption.READ)
    try {
        if (offset > 0) ch.position(offset)
        ReadResult.Ok(ChannelChunkReader(ch))
    } catch (e: IOException) {
        ch.close()
        throw e
    }
} catch (e: IOException) {
    ReadResult.Failed(e.message ?: e.javaClass.simpleName)
}

/**
 * 源文件：SourceRef 为完整路径。[advertisedNames] 可为某个路径指定 FILE_OFFER 中的文件名（模拟 Android 上
 * Windows 不允许的名称，如含“:”“\\”或保留设备名），用于检查接收方的文件名处理。
 */
internal class PathSourceFiles : SourceFiles {
    val advertisedNames = ConcurrentHashMap<String, String>()

    override fun describe(ref: SourceRef): SourceMeta? = try {
        val p = Paths.get(ref.value)
        val name = advertisedNames[ref.value] ?: p.fileName.toString()
        when {
            Files.isDirectory(p) -> SourceMeta(name, 0, null, SourceMeta.OCTET_STREAM, isDirectory = true)
            Files.isRegularFile(p) ->
                SourceMeta(name, Files.size(p), Files.getLastModifiedTime(p).toMillis(), mimeOf(name), isDirectory = false)
            else -> null
        }
    } catch (_: IOException) {
        null
    }

    override fun stat(ref: SourceRef): SourceStat? = try {
        val p = Paths.get(ref.value)
        if (Files.isRegularFile(p)) SourceStat(Files.size(p), Files.getLastModifiedTime(p).toMillis()) else null
    } catch (_: IOException) {
        null
    }

    override fun open(ref: SourceRef, offset: Long): ReadResult<ChunkReader> = openChannelReader(Paths.get(ref.value), offset)

    private fun mimeOf(name: String): String =
        if (name.substringAfterLast('.', "").equals("txt", ignoreCase = true)) "text/plain" else SourceMeta.OCTET_STREAM
}

/** “以 .txt 文件发送”的缓存目录。 */
internal class DirectoryTextCache(private val root: Path) : OutgoingTextCache {
    override fun write(dirName: String, fileName: String, content: ByteArray): WriteResult<SourceRef> = try {
        val dir = root.resolve(dirName)
        Files.createDirectories(dir)
        val f = dir.resolve(fileName)
        Files.write(f, content)
        WriteResult.Ok(SourceRef(f.toAbsolutePath().toString()))
    } catch (e: IOException) {
        WriteResult.Failed(e.message ?: e.javaClass.simpleName)
    }

    override fun list(): List<SourceRef> = try {
        if (!Files.isDirectory(root)) {
            emptyList()
        } else {
            Files.newDirectoryStream(root).use { subs ->
                subs.filter { Files.isDirectory(it) }.flatMap { sub ->
                    Files.newDirectoryStream(sub).use { files -> files.map { SourceRef(it.toAbsolutePath().toString()) } }
                }
            }
        }
    } catch (_: IOException) {
        emptyList()
    }

    override fun owns(ref: SourceRef): Boolean = runCatching { Paths.get(ref.value).toAbsolutePath().startsWith(root.toAbsolutePath()) }.getOrDefault(false)

    override fun delete(ref: SourceRef): Boolean {
        if (!owns(ref)) return false
        val dir = Paths.get(ref.value).toAbsolutePath().parent ?: return false
        return try {
            if (!Files.exists(dir)) return false
            Files.walk(dir).use { s -> s.sorted(Comparator.reverseOrder()).forEach { Files.deleteIfExists(it) } }
            true
        } catch (_: IOException) {
            false
        }
    }
}
