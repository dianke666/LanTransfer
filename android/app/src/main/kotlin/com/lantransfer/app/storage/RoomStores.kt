package com.lantransfer.app.storage

import com.lantransfer.domain.DirRef
import com.lantransfer.domain.Direction
import com.lantransfer.domain.FileState
import com.lantransfer.domain.InterruptInfo
import com.lantransfer.domain.InterruptReason
import com.lantransfer.domain.Ipv4
import com.lantransfer.domain.RecordTime
import com.lantransfer.domain.SourceRef
import com.lantransfer.domain.StoredFileRef
import com.lantransfer.domain.TaskRecord
import com.lantransfer.domain.TaskState
import com.lantransfer.domain.TempRef
import com.lantransfer.domain.TextRecord
import com.lantransfer.domain.TextStatus
import com.lantransfer.domain.TransferFile
import com.lantransfer.domain.TransferTask
import com.lantransfer.domain.TrustedDevice
import com.lantransfer.engine.ports.Clock
import com.lantransfer.engine.ports.FileRecord
import com.lantransfer.engine.ports.HistoryRecord
import com.lantransfer.engine.ports.HistoryStore
import com.lantransfer.engine.ports.ListResult
import com.lantransfer.engine.ports.RecordId
import com.lantransfer.engine.ports.StoreResult
import com.lantransfer.engine.ports.TaskStore
import com.lantransfer.engine.ports.TextHeader
import com.lantransfer.engine.ports.TrustStore
import com.lantransfer.protocol.Bytes
import com.lantransfer.protocol.Bytes16
import com.lantransfer.protocol.DeviceId
import com.lantransfer.protocol.DeviceType
import com.lantransfer.protocol.MessageId
import com.lantransfer.protocol.TransferId
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.MutableSharedFlow
import kotlinx.coroutines.flow.asSharedFlow
import java.time.LocalDateTime
import java.util.WeakHashMap

class RoomTrustStore(private val db: LanTransferDatabase) : TrustStore {
    private val changesFlow = MutableSharedFlow<Unit>(extraBufferCapacity = 16)
    override val changes: Flow<Unit> = changesFlow.asSharedFlow()

    override fun all(): List<TrustedDevice> = runCatching {
        db.dao().allTrusted().map { it.toDomain() }
    }.getOrDefault(emptyList())

    override fun get(id: DeviceId): TrustedDevice? = runCatching {
        db.dao().getTrusted(id.value.toByteArray())?.toDomain()
    }.getOrNull()

    override fun upsert(d: TrustedDevice): StoreResult = runWrite {
        db.dao().upsertTrusted(d.toEntity())
        changesFlow.tryEmit(Unit)
    }

    override fun delete(id: DeviceId): StoreResult = runWrite {
        db.dao().deleteTrusted(id.value.toByteArray())
        changesFlow.tryEmit(Unit)
    }

    override fun setAutoAccept(id: DeviceId, on: Boolean): StoreResult = runWrite {
        db.dao().updateAutoAccept(id.value.toByteArray(), if (on) 1 else 0)
        changesFlow.tryEmit(Unit)
    }

    override fun updateName(id: DeviceId, name: String): StoreResult = runWrite {
        db.dao().updateTrustedName(id.value.toByteArray(), name)
        changesFlow.tryEmit(Unit)
    }

    override fun recordAddress(id: DeviceId, ip: Ipv4, port: Int): StoreResult = runWrite {
        db.dao().updateTrustedAddress(id.value.toByteArray(), ip.bits.toLong() and 0xFFFF_FFFFL, port)
        changesFlow.tryEmit(Unit)
    }
}

class RoomHistoryStore(private val db: LanTransferDatabase) : HistoryStore {
    private val savedRows = SavedFileRows.of(db)

    override fun findText(peer: DeviceId, id: MessageId): TextRecord? = runCatching {
        db.dao().findText(peer.value.toByteArray(), id.value.toByteArray())?.toDomain()
    }.getOrNull()

    override fun appendText(r: TextRecord): StoreResult = try {
        var dup = false
        db.runInTransaction {
            val d = db.dao()
            if (d.findText(r.peer.value.toByteArray(), r.messageId.value.toByteArray()) != null) {
                dup = true
                return@runInTransaction
            }
            val seq = db.allocateSeq()
            val rowId = d.insertText(
                TextMessageEntity(
                    seq = seq,
                    peerId = r.peer.value.toByteArray(),
                    messageId = r.messageId.value.toByteArray(),
                    direction = r.direction.code,
                    peerName = r.peerName,
                    textUtf8 = r.textUtf8.toByteArray(),
                    sentAt = r.sentAtUtcMs,
                    recordedAt = r.recordedAt.utcMs,
                    recordedTz = r.recordedAt.offsetMin,
                    status = r.status.code,
                ),
            )
            if (rowId == -1L) dup = true
        }
        if (dup) StoreResult.Duplicate else StoreResult.Ok
    } catch (e: Throwable) {
        StoreResult.Failed(e.message ?: "写入文字记录失败")
    }

    override fun updateTextStatus(id: MessageId, peer: DeviceId, s: TextStatus): StoreResult = runWrite {
        db.dao().updateTextStatus(peer.value.toByteArray(), id.value.toByteArray(), s.code)
    }

    override fun upsertFile(r: FileRecord): StoreResult = runWrite {
        db.runInTransaction {
            val d = db.dao()
            val tidBytes = r.file.transferId.value.toByteArray()
            if (d.getTask(tidBytes) == null) {
                d.upsertTask(
                    TransferTaskEntity(
                        transferId = tidBytes,
                        peerId = r.peer.value.toByteArray(),
                        peerName = r.peerName,
                        direction = r.direction.code,
                        state = r.taskState.code,
                        interruptReason = r.interrupt?.reason?.code,
                        interruptDetail = r.interrupt?.detail,
                        receiveDir = null,
                        recordedAt = r.recordedAt.utcMs,
                        recordedTz = r.recordedAt.offsetMin,
                        updatedAt = r.recordedAt.utcMs,
                    ),
                )
            }
            val existing = d.getFile(tidBytes, r.file.index)
            val seq = existing?.seq ?: db.allocateSeq()
            d.upsertFile(r.file.toEntity(seq))
        }
    }.also { savedRows.invalidate(r.file.transferId.value) }

    /**
     * 最新的 [limit] 条记录（按 recorded_at、seq），升序返回（20.2、D5）。
     * 文字和文件各取最新的 [limit] 条再合并，合并后保留最后 [limit] 条。
     */
    override fun list(limit: Int, textPrefixBytes: Int): ListResult<HistoryRecord> = if (limit <= 0) ListResult.Ok(emptyList()) else try {
        val d = db.dao()
        val texts = if (textPrefixBytes == Int.MAX_VALUE) {
            d.listTexts(limit).map { HistoryRecord.Text(it.toDomain()) }
        } else {
            // RV-M4：传输记录页只读正文前缀，完整正文在复制或搜索时再按 seq 读取
            d.listTextPrefixes(limit, maxOf(textPrefixBytes, 0)).map { row ->
                val rec = row.text.toDomain()
                HistoryRecord.Text(rec, row.fullLength.takeIf { it > rec.textUtf8.size })
            }
        }
        val files = d.recentFilesWithTask(limit).map { row ->
            val interrupt = row.interruptReason?.let { code ->
                InterruptReason.fromCode(code)?.let { InterruptInfo(it, row.interruptDetail) }
            }
            HistoryRecord.File(
                FileRecord(
                    file = row.file.toDomain(),
                    peer = DeviceId(Bytes16.of(row.peerId)),
                    peerName = row.peerName,
                    direction = Direction.fromCode(row.direction) ?: Direction.RECEIVE,
                    recordedAt = RecordTime(row.recordedAt, row.recordedTz),
                    taskState = TaskState.fromCode(row.state) ?: TaskState.INTERRUPTED,
                    interrupt = interrupt,
                ),
            )
        }
        val merged = (texts + files)
            .sortedWith(compareBy<HistoryRecord>({ it.recordedAt.utcMs }, { it.seq }))
            .takeLast(limit)
        ListResult.Ok(merged)
    } catch (e: Throwable) {
        ListResult.Failed(e.message ?: "读取传输记录失败")
    }

    override fun listTextHeaders(limit: Int): ListResult<TextHeader> = if (limit <= 0) ListResult.Ok(emptyList()) else try {
        val rows = db.dao().listTextHeaders(limit).asReversed()
        ListResult.Ok(
            rows.map {
                TextHeader(
                    seq = it.seq,
                    peer = DeviceId(Bytes16.of(it.peerId)),
                    direction = Direction.fromCode(it.direction) ?: Direction.RECEIVE,
                    status = TextStatus.fromCode(it.status) ?: TextStatus.RECEIVED,
                    byteLength = it.byteLength,
                )
            },
        )
    } catch (e: Throwable) {
        ListResult.Failed(e.message ?: "读取传输记录失败")
    }

    override fun loadTexts(seqs: List<Long>): ListResult<TextRecord> = try {
        // 每条语句的参数个数低于 SQLite 旧版本的 999 个上限
        ListResult.Ok(seqs.chunked(LOAD_TEXTS_CHUNK).flatMap { chunk -> db.dao().textsBySeq(chunk).map { it.toDomain() } })
    } catch (e: Throwable) {
        ListResult.Failed(e.message ?: "读取传输记录失败")
    }

    override fun delete(id: RecordId): StoreResult = runWrite {
        db.dao().deleteText(id.seq)
    }

    override fun deleteFileRecord(id: TransferId, index: Int): StoreResult = runWrite {
        db.runInTransaction {
            val d = db.dao()
            val tidBytes = id.value.toByteArray()
            d.deleteFile(tidBytes, index)
            if (d.countFiles(tidBytes) == 0) {
                d.deleteTask(tidBytes)
            }
        }
    }.also { savedRows.invalidate(id.value) }

    override fun clearAll(): StoreResult = runWrite {
        db.runInTransaction {
            val d = db.dao()
            d.clearTexts()
            d.clearFiles()
            d.clearTasks()
        }
    }.also { savedRows.invalidateAll() }

    /**
     * 删除与 [peer] 的全部文字、任务、文件行和待发送的取消通知（设备列表“删除会话”，D8），
     * 在同一事务内完成；trusted_device 由 PairingService.unpair 负责删除。
     */
    fun deletePeerRecords(peer: DeviceId): StoreResult = runWrite {
        db.runInTransaction {
            val d = db.dao()
            val peerBytes = peer.value.toByteArray()
            d.deleteTextsForPeer(peerBytes)
            d.deleteFilesForPeer(peerBytes)
            d.deleteTasksForPeer(peerBytes)
            d.deletePendingCancels(peerBytes)
        }
    }.also { savedRows.invalidateAll() } // 不逐个查出被删除的任务：全部作废，下一次保存重新写入全部文件行
}

class RoomTaskStore(
    private val db: LanTransferDatabase,
    private val clock: Clock,
) : TaskStore {
    private val savedRows = SavedFileRows.of(db)

    /**
     * 任务行每次都写；文件行只写与该任务上次成功保存时不同的行（引擎在每次文件状态、临时文件引用变化时都会保存整个任务，
     * 逐行写入全部文件行会使 1000 个文件的任务产生 O(n²) 次写入）。没有缓存时一次查出已有文件行的 seq，代替逐行查询。
     */
    override fun save(t: TaskRecord): StoreResult {
        val key = t.transferId.value
        val (epoch, cached) = savedRows.get(key)
        val next = HashMap<Int, SavedFileRow>(t.files.size)
        val result = runWrite {
            db.runInTransaction {
                val d = db.dao()
                val tidBytes = t.transferId.value.toByteArray()
                d.upsertTask(
                    TransferTaskEntity(
                        transferId = tidBytes,
                        peerId = t.peer.value.toByteArray(),
                        peerName = t.peerName,
                        direction = t.direction.code,
                        state = t.state.code,
                        interruptReason = t.interrupt?.reason?.code,
                        interruptDetail = t.interrupt?.detail,
                        receiveDir = t.receiveDir?.serialize(),
                        recordedAt = t.recordedAt.utcMs,
                        recordedTz = t.recordedAt.offsetMin,
                        updatedAt = t.updatedAtUtcMs,
                    ),
                )
                val existingSeq = if (cached == null) d.filesForTask(tidBytes).associate { it.fileIndex to it.seq } else null
                for (f in t.files) {
                    val prev = cached?.get(f.index)
                    if (prev != null && prev.file == f) {
                        next[f.index] = prev
                        continue
                    }
                    val seq = prev?.seq
                        ?: existingSeq?.get(f.index)
                        ?: (if (cached != null) d.getFile(tidBytes, f.index)?.seq else null)
                        ?: db.allocateSeq()
                    d.upsertFile(f.toEntity(seq))
                    next[f.index] = SavedFileRow(seq, f)
                }
            }
        }
        // 写失败时数据库内容未知，作废缓存；已结束的任务很少再保存，不再保留
        if (result == StoreResult.Ok && !t.state.isTerminal) savedRows.put(key, next, epoch) else savedRows.invalidate(key)
        return result
    }

    override fun get(id: TransferId): TaskRecord? = runCatching {
        val d = db.dao()
        val tidBytes = id.value.toByteArray()
        val task = d.getTask(tidBytes) ?: return@runCatching null
        val files = d.filesForTask(tidBytes).map { it.toDomain() }
        task.toDomain(files)
    }.getOrNull()

    override fun unfinished(): List<TaskRecord> = unfinishedOrNull().orEmpty()

    /** 未结束的任务；读取失败时返回 null（调用方据此区分“没有”与“读不到”）。 */
    fun unfinishedOrNull(): List<TaskRecord>? = runCatching {
        val d = db.dao()
        d.unfinishedTasks().map { t ->
            val files = d.filesForTask(t.transferId).map { it.toDomain() }
            t.toDomain(files)
        }
    }.getOrNull()

    /** 与 [peer] 的最近 [limit] 个任务（含已结束的），按记录时间升序；会话界面据此显示上次运行留下的文件任务。 */
    fun recentForPeer(peer: DeviceId, limit: Int): List<TaskRecord> = runCatching {
        val d = db.dao()
        d.recentTasksForPeer(peer.value.toByteArray(), limit).asReversed().map { t ->
            t.toDomain(d.filesForTask(t.transferId).map { it.toDomain() })
        }
    }.getOrDefault(emptyList())

    /** 已保存的第 [index] 个文件的临时文件引用（续传时接收存储优先复用它，A1）；没有时为 null。 */
    fun storedTempRef(id: TransferId, index: Int): TempRef? = runCatching {
        db.dao().getFile(id.value.toByteArray(), index)?.tempRef?.let { TempRef(it) }
    }.getOrNull()

    override fun addPendingCancel(peer: DeviceId, id: TransferId): StoreResult = runWrite {
        db.dao().insertPendingCancel(
            PendingCancelEntity(
                peerId = peer.value.toByteArray(),
                transferId = id.value.toByteArray(),
                createdAt = clock.wallMs(),
            ),
        )
    }

    override fun takePendingCancels(peer: DeviceId): List<TransferId> = runCatching {
        var result: List<TransferId> = emptyList()
        db.runInTransaction {
            val d = db.dao()
            val peerBytes = peer.value.toByteArray()
            val rows = d.getPendingCancels(peerBytes)
            result = rows.map { TransferId(Bytes16.of(it.transferId)) }
            if (rows.isNotEmpty()) {
                d.deletePendingCancels(peerBytes)
            }
        }
        result
    }.getOrDefault(emptyList())
}

/** 某个文件行上次成功写入时的 seq 与内容。 */
private class SavedFileRow(val seq: Long, val file: TransferFile)

/**
 * 每个未结束任务上次成功写入的文件行（RoomTaskStore.save 只写有变化的行）。同一个数据库实例上的 RoomTaskStore 与
 * RoomHistoryStore 共用一份：历史界面直接改动文件行（删除、清空、upsertFile）后作废对应任务，下一次保存重新写入全部文件行。
 * [epoch] 在每次作废时加 1，与作废并发进行的保存不会写回过期的缓存。
 */
private class SavedFileRows {
    private val byTask = HashMap<Bytes16, Map<Int, SavedFileRow>>()
    private var epoch = 0L

    @Synchronized
    fun get(task: Bytes16): Pair<Long, Map<Int, SavedFileRow>?> = epoch to byTask[task]

    @Synchronized
    fun put(task: Bytes16, rows: Map<Int, SavedFileRow>, seenEpoch: Long) {
        if (epoch == seenEpoch) byTask[task] = rows else byTask.remove(task)
    }

    @Synchronized
    fun invalidate(task: Bytes16) {
        epoch++
        byTask.remove(task)
    }

    @Synchronized
    fun invalidateAll() {
        epoch++
        byTask.clear()
    }

    companion object {
        private val byDb = WeakHashMap<LanTransferDatabase, SavedFileRows>()

        fun of(db: LanTransferDatabase): SavedFileRows = synchronized(byDb) { byDb.getOrPut(db) { SavedFileRows() } }
    }
}

/** loadTexts 每条语句的参数个数（RV-M3），低于 SQLite 旧版本的 999 个上限。 */
private const val LOAD_TEXTS_CHUNK = 500

private inline fun runWrite(block: () -> Unit): StoreResult = try {
    block()
    StoreResult.Ok
} catch (e: Throwable) {
    StoreResult.Failed(e.message ?: "数据库写入失败")
}

private fun TrustedDeviceEntity.toDomain(): TrustedDevice = TrustedDevice(
    deviceId = DeviceId(Bytes16.of(deviceId)),
    displayName = displayName,
    deviceType = DeviceType.fromCode(deviceType) ?: DeviceType.ANDROID,
    publicKey = Bytes.of(publicKey),
    autoAccept = autoAccept != 0,
    pairedAtUtcMs = pairedAt,
    lastAddress = lastIp?.let { Ipv4(it.toInt()) },
    lastPort = lastPort,
)

private fun TrustedDevice.toEntity(): TrustedDeviceEntity = TrustedDeviceEntity(
    deviceId = deviceId.value.toByteArray(),
    displayName = displayName,
    deviceType = deviceType.code,
    publicKey = publicKey.toByteArray(),
    autoAccept = if (autoAccept) 1 else 0,
    pairedAt = pairedAtUtcMs,
    lastIp = lastAddress?.let { it.bits.toLong() and 0xFFFF_FFFFL },
    lastPort = lastPort,
)

private fun TextMessageEntity.toDomain(): TextRecord = TextRecord(
    seq = seq,
    peer = DeviceId(Bytes16.of(peerId)),
    peerName = peerName,
    messageId = MessageId(Bytes16.of(messageId)),
    direction = Direction.fromCode(direction) ?: Direction.RECEIVE,
    textUtf8 = Bytes.of(textUtf8),
    sentAtUtcMs = sentAt,
    recordedAt = RecordTime(recordedAt, recordedTz),
    status = TextStatus.fromCode(status) ?: TextStatus.RECEIVED,
)

private fun TransferTaskEntity.toDomain(files: List<TransferFile>): TransferTask = TransferTask(
    transferId = TransferId(Bytes16.of(transferId)),
    peer = DeviceId(Bytes16.of(peerId)),
    peerName = peerName,
    direction = Direction.fromCode(direction) ?: Direction.RECEIVE,
    state = TaskState.fromCode(state) ?: TaskState.INTERRUPTED,
    interrupt = interruptReason?.let { code -> InterruptReason.fromCode(code)?.let { InterruptInfo(it, interruptDetail) } },
    receiveDir = receiveDir?.let { DirRef.parse(it) },
    recordedAt = RecordTime(recordedAt, recordedTz),
    updatedAtUtcMs = updatedAt,
    files = files,
)

private fun TransferFileEntity.toDomain(): TransferFile = TransferFile(
    transferId = TransferId(Bytes16.of(transferId)),
    index = fileIndex,
    seq = seq,
    originalName = originalName,
    size = size,
    mime = mime,
    mtime = mtime,
    state = FileState.fromCode(state) ?: FileState.WAITING,
    persisted = persisted,
    sha256 = sha256?.let { Bytes.of(it) },
    sourceRef = sourceRef?.let { SourceRef(it) },
    tempRef = tempRef?.let { TempRef(it) },
    startedAt = startedAt?.let { runCatching { LocalDateTime.parse(it) }.getOrNull() },
    lastWriteAtUtcMs = lastWriteAt,
    finalName = finalName,
    fullPath = fullPath,
    storedRef = storedRef?.let { StoredFileRef(it) },
)

private fun TransferFile.toEntity(seq: Long): TransferFileEntity = TransferFileEntity(
    transferId = transferId.value.toByteArray(),
    fileIndex = index,
    seq = seq,
    originalName = originalName,
    size = size,
    mime = mime,
    mtime = mtime,
    state = state.code,
    persisted = persisted,
    sha256 = sha256?.toByteArray(),
    sourceRef = sourceRef?.value,
    tempRef = tempRef?.value,
    startedAt = startedAt?.toString(),
    lastWriteAt = lastWriteAtUtcMs,
    finalName = finalName,
    fullPath = fullPath,
    storedRef = storedRef?.value,
)
