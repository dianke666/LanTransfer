package com.lantransfer.peercli

import com.lantransfer.domain.DeviceIdentity
import com.lantransfer.domain.Ipv4
import com.lantransfer.domain.PendingCancel
import com.lantransfer.domain.Settings
import com.lantransfer.domain.TaskRecord
import com.lantransfer.domain.TextRecord
import com.lantransfer.domain.TextStatus
import com.lantransfer.domain.TransferFile
import com.lantransfer.domain.TransferTask
import com.lantransfer.domain.TrustedDevice
import com.lantransfer.engine.ports.FileRecord
import com.lantransfer.engine.ports.HistoryRecord
import com.lantransfer.engine.ports.HistoryStore
import com.lantransfer.engine.ports.IdentityLoad
import com.lantransfer.engine.ports.IdentityStore
import com.lantransfer.engine.ports.ListResult
import com.lantransfer.engine.ports.RecordId
import com.lantransfer.engine.ports.SettingsStore
import com.lantransfer.engine.ports.StoreResult
import com.lantransfer.engine.ports.TaskStore
import com.lantransfer.engine.ports.TextHeader
import com.lantransfer.engine.ports.TrustStore
import com.lantransfer.protocol.Bytes
import com.lantransfer.protocol.DeviceId
import com.lantransfer.protocol.MessageId
import com.lantransfer.protocol.TransferId
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.MutableSharedFlow
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow

// 进程内存储（设计 C5.3、M2）：语义与正式实现一致，进程退出即丢弃。每次场景运行都使用新的身份与空的存储。

internal class MemoryIdentityStore(private val identity: DeviceIdentity) : IdentityStore {
    @Volatile
    private var name = identity.displayName

    override fun loadOrCreate(): IdentityLoad = IdentityLoad.Created(DeviceIdentity(identity.deviceId, identity.keyPair, name))

    override fun displayName(): String = name

    override fun setDisplayName(name: String): StoreResult {
        this.name = name
        return StoreResult.Ok
    }
}

internal class MemoryTrustStore : TrustStore {
    private val devices = LinkedHashMap<DeviceId, TrustedDevice>()
    private val changeFlow = MutableSharedFlow<Unit>(extraBufferCapacity = 64)

    override val changes: Flow<Unit> get() = changeFlow

    private inline fun write(block: () -> Unit): StoreResult {
        synchronized(this) { block() }
        changeFlow.tryEmit(Unit)
        return StoreResult.Ok
    }

    override fun all(): List<TrustedDevice> = synchronized(this) { devices.values.toList() }

    override fun get(id: DeviceId): TrustedDevice? = synchronized(this) { devices[id] }

    override fun upsert(d: TrustedDevice): StoreResult = write { devices[d.deviceId] = d }

    override fun delete(id: DeviceId): StoreResult = write { devices.remove(id) }

    override fun setAutoAccept(id: DeviceId, on: Boolean): StoreResult = write { devices[id]?.let { devices[id] = it.copy(autoAccept = on) } }

    override fun updateName(id: DeviceId, name: String): StoreResult = write { devices[id]?.let { devices[id] = it.copy(displayName = name) } }

    override fun recordAddress(id: DeviceId, ip: Ipv4, port: Int): StoreResult =
        write { devices[id]?.let { devices[id] = it.copy(lastAddress = ip, lastPort = port) } }
}

/** HistoryStore 与 TaskStore 共用的数据：文字与文件行共用 seq 计数器（M2）。 */
internal class MemoryDatabase(private val wallMs: () -> Long) {
    var nextSeq = 1L
    val texts = LinkedHashMap<Pair<DeviceId, MessageId>, TextRecord>()
    val tasks = LinkedHashMap<TransferId, TransferTask>()
    val pendingCancels = LinkedHashMap<Pair<DeviceId, TransferId>, PendingCancel>()

    fun now() = wallMs()

    inline fun <T> tx(block: MemoryDatabase.() -> T): T = synchronized(this) { block() }

    /** 已存在的行保留 seq，新行按 index 顺序分配 seq。 */
    fun mergeFiles(existing: List<TransferFile>, files: List<TransferFile>): List<TransferFile> {
        val byIndex = existing.associateBy { it.index }.toMutableMap()
        for (f in files.sortedBy { it.index }) {
            val old = byIndex[f.index]
            byIndex[f.index] = f.copy(seq = old?.seq ?: nextSeq++)
        }
        return byIndex.values.sortedBy { it.index }
    }
}

internal class MemoryHistoryStore(private val db: MemoryDatabase) : HistoryStore {
    override fun findText(peer: DeviceId, id: MessageId): TextRecord? = db.tx { texts[peer to id] }

    override fun appendText(r: TextRecord): StoreResult = db.tx {
        val key = r.peer to r.messageId
        if (key in texts) {
            StoreResult.Duplicate
        } else {
            texts[key] = r.copy(seq = nextSeq++)
            StoreResult.Ok
        }
    }

    override fun updateTextStatus(id: MessageId, peer: DeviceId, s: TextStatus): StoreResult = db.tx {
        texts[peer to id]?.let { texts[peer to id] = it.copy(status = s) }
        StoreResult.Ok
    }

    override fun upsertFile(r: FileRecord): StoreResult = db.tx {
        val id = r.file.transferId
        val task = tasks[id] ?: TransferTask(id, r.peer, r.peerName, r.direction, r.taskState, r.interrupt, null, r.recordedAt, now(), emptyList())
        tasks[id] = task.copy(files = mergeFiles(task.files, listOf(r.file)))
        StoreResult.Ok
    }

    override fun list(limit: Int, textPrefixBytes: Int): ListResult<HistoryRecord> = db.tx {
        val all = ArrayList<HistoryRecord>()
        texts.values.mapTo(all) {
            val size = it.textUtf8.size
            if (size <= textPrefixBytes) {
                HistoryRecord.Text(it)
            } else {
                HistoryRecord.Text(it.copy(textUtf8 = Bytes.of(it.textUtf8.toByteArray().copyOf(maxOf(textPrefixBytes, 0)))), size.toLong())
            }
        }
        for (t in tasks.values) {
            t.files.mapTo(all) { f -> HistoryRecord.File(FileRecord(f, t.peer, t.peerName, t.direction, t.recordedAt, t.state, t.interrupt)) }
        }
        ListResult.Ok(all.sortedWith(compareBy<HistoryRecord>({ it.recordedAt.utcMs }, { it.seq })).takeLast(limit))
    }

    override fun listTextHeaders(limit: Int): ListResult<TextHeader> = db.tx {
        val newest = texts.values.sortedWith(compareBy<TextRecord>({ it.recordedAt.utcMs }, { it.seq })).takeLast(limit)
        ListResult.Ok(newest.map { TextHeader(it.seq, it.peer, it.direction, it.status, it.textUtf8.size.toLong()) })
    }

    override fun loadTexts(seqs: List<Long>): ListResult<TextRecord> = db.tx {
        val wanted = seqs.toHashSet()
        ListResult.Ok(texts.values.filter { it.seq in wanted })
    }

    override fun delete(id: RecordId): StoreResult = db.tx {
        texts.entries.removeAll { it.value.seq == id.seq }
        StoreResult.Ok
    }

    override fun deleteFileRecord(id: TransferId, index: Int): StoreResult = db.tx {
        tasks[id]?.let { t ->
            val rest = t.files.filter { it.index != index }
            if (rest.isEmpty()) tasks.remove(id) else tasks[id] = t.copy(files = rest)
        }
        StoreResult.Ok
    }

    override fun clearAll(): StoreResult = db.tx {
        texts.clear()
        tasks.clear()
        StoreResult.Ok
    }
}

internal class MemoryTaskStore(private val db: MemoryDatabase) : TaskStore {
    override fun save(t: TaskRecord): StoreResult = db.tx {
        val existing = tasks[t.transferId]?.files ?: emptyList()
        tasks[t.transferId] = t.copy(files = mergeFiles(existing, t.files))
        StoreResult.Ok
    }

    override fun get(id: TransferId): TaskRecord? = db.tx { tasks[id] }

    override fun unfinished(): List<TaskRecord> = db.tx { tasks.values.filter { !it.state.isTerminal } }

    override fun addPendingCancel(peer: DeviceId, id: TransferId): StoreResult = db.tx {
        pendingCancels.getOrPut(peer to id) { PendingCancel(peer, id, now()) }
        StoreResult.Ok
    }

    override fun takePendingCancels(peer: DeviceId): List<TransferId> = db.tx {
        val mine = pendingCancels.values.filter { it.peer == peer }
        mine.forEach { pendingCancels.remove(it.peer to it.transferId) }
        mine.map { it.transferId }
    }
}

internal class MemorySettingsStore(initial: Settings) : SettingsStore {
    private val flow = MutableStateFlow(initial)

    override val changes: StateFlow<Settings> get() = flow

    override fun current(): Settings = flow.value

    override fun update(transform: (Settings) -> Settings): StoreResult {
        flow.value = transform(flow.value)
        return StoreResult.Ok
    }
}
