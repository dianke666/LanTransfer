package com.lantransfer.engine

import com.lantransfer.domain.DirRef
import com.lantransfer.domain.Direction
import com.lantransfer.domain.FileNameSanitizer
import com.lantransfer.domain.FileState
import com.lantransfer.domain.FsProfile
import com.lantransfer.domain.InterruptReason
import com.lantransfer.domain.NameCollisionResolver
import com.lantransfer.domain.OfferPrecheck
import com.lantransfer.domain.PrecheckDecision
import com.lantransfer.domain.Progress
import com.lantransfer.domain.ProgressCalculator
import com.lantransfer.domain.ResumePlanEntry
import com.lantransfer.domain.ResumePlanner
import com.lantransfer.domain.Rng
import com.lantransfer.domain.SourceRef
import com.lantransfer.domain.TaskState
import com.lantransfer.domain.TempFileSelector
import com.lantransfer.domain.TempRef
import com.lantransfer.domain.TextRules
import com.lantransfer.domain.TransferEffect
import com.lantransfer.domain.TransferEvent
import com.lantransfer.domain.TransferFile
import com.lantransfer.domain.TransferReducer
import com.lantransfer.domain.TransferTask
import com.lantransfer.domain.VerifyOutcome
import com.lantransfer.engine.ports.AppLifecycle
import com.lantransfer.engine.ports.ChunkReader
import com.lantransfer.engine.ports.Clock
import com.lantransfer.engine.ports.CommitResult
import com.lantransfer.engine.ports.IoResult
import com.lantransfer.engine.ports.Notifier
import com.lantransfer.engine.ports.NotifyKey
import com.lantransfer.engine.ports.OutgoingTextCache
import com.lantransfer.engine.ports.ReadResult
import com.lantransfer.engine.ports.ReceiveStorage
import com.lantransfer.engine.ports.RequestKind
import com.lantransfer.engine.ports.SettingsStore
import com.lantransfer.engine.ports.SourceFiles
import com.lantransfer.engine.ports.SourceMeta
import com.lantransfer.engine.ports.StoreResult
import com.lantransfer.engine.ports.TaskStore
import com.lantransfer.engine.ports.TempWriter
import com.lantransfer.engine.ports.TrustStore
import com.lantransfer.engine.ports.WriteResult
import com.lantransfer.protocol.Bytes
import com.lantransfer.protocol.Bytes16
import com.lantransfer.protocol.DeviceId
import com.lantransfer.protocol.FileAck
import com.lantransfer.protocol.FileChunk
import com.lantransfer.protocol.FileEnd
import com.lantransfer.protocol.FileEntry
import com.lantransfer.protocol.FileOffer
import com.lantransfer.protocol.FileOfferReply
import com.lantransfer.protocol.FileReadFailed
import com.lantransfer.protocol.FileResult
import com.lantransfer.protocol.OfferDecision
import com.lantransfer.protocol.ProtocolConstants
import com.lantransfer.protocol.ProtocolMessage
import com.lantransfer.protocol.ResumeAction
import com.lantransfer.protocol.ResumeFileState
import com.lantransfer.protocol.ResumeFileStatus
import com.lantransfer.protocol.ResumePlan
import com.lantransfer.protocol.ResumeRequest
import com.lantransfer.protocol.ResumeState
import com.lantransfer.protocol.TransferCancel
import com.lantransfer.protocol.TransferCancelReason
import com.lantransfer.protocol.TransferId
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.Job
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.channels.ChannelResult
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.delay
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.flow.MutableSharedFlow
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.SharedFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.selects.onTimeout
import kotlinx.coroutines.selects.select
import java.security.MessageDigest
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.atomic.AtomicLong
import kotlin.coroutines.CoroutineContext
import kotlin.coroutines.EmptyCoroutineContext

// 文件传输引擎（设计 C4.5、C1.13，需求 14–18、25）：执行 TransferReducer 的 effects。
//
// - 一个 actor 协程持有全部任务（TransferTask + 运行期状态）；收到的消息由分发器经 [FileTransferEngine.onMessage] 交进来。
// - FileSender：每个发送任务一个读盘协程，把 FILE_CHUNK / FILE_END 放进容量为 2 的 ChunkSource（P2），保证未确认数据 ≤ 4 MiB。
//   FILE_END 与数据块走同一个 ChunkSource，保证它排在该文件的全部数据块之后。
// - FileReceiver：每个接收任务一个写盘协程，按到达顺序处理该任务的 FILE_CHUNK / FILE_END / FILE_READ_FAILED 与校验、提交、删除。
//   actor 在入队前检查 offset 连续性与 4 MiB 窗口（违反时按 PROTOCOL_ERROR 关闭连接，E3）；写盘结果按顺序回到 actor，
//   再交给 TransferReducer，因此 ChunkWritten 总是先于同一文件的 EndReceived。
// - 读写盘协程运行在 [io] 上（生产环境传 Dispatchers.IO，测试用调用方的调度器）。
// - [dispatcherReportsClose] 为 true 时（EngineHost）不直接订阅 SessionEvent.Closed，由分发器在该 Session 已收到的消息全部
//   交给 [onMessage] 之后调用 [onSessionClosed]：关闭不会越过它之前收到的 FILE_END、FILE_RESULT 等消息（S3）。
// - 内存中只保留全部未结束的任务与最近结束的 [TransferTimings.settledKept] 个任务；更早结束的任务移出 [tasks]，界面从 TaskStore 读取。

class FileTransferEngine(
    private val sessions: SessionManager,
    private val storage: ReceiveStorage,
    private val sources: SourceFiles,
    private val store: TaskStore,
    private val trust: TrustStore,
    private val notifier: Notifier,
    private val settings: SettingsStore,
    private val lifecycle: AppLifecycle,
    private val textCache: OutgoingTextCache,
    private val clock: Clock,
    private val rng: Rng,
    private val scope: CoroutineScope,
    private val profile: FsProfile,
    private val io: CoroutineContext = EmptyCoroutineContext,
    private val timings: TransferTimings = TransferTimings(),
    private val dispatcherReportsClose: Boolean = false,
) {
    private val inbox = Channel<Cmd>(Channel.UNLIMITED)
    private val tasksFlow = MutableStateFlow<List<TransferTaskView>>(emptyList())
    private val unfinishedFlow = MutableStateFlow(0)
    private val noticeFlow = MutableSharedFlow<TransferNotice>(extraBufferCapacity = 64)

    // ---- 只在 actor 中访问 ----

    /** 按创建顺序。 */
    private val entries = LinkedHashMap<TransferId, Entry>()

    /** 已结束的任务，按结束的先后顺序（T6：超过 settledKept 时移出最早结束的）。 */
    private val settled = LinkedHashSet<TransferId>()

    /** 每个对端、每种拒绝原因（空间不足、目录不可用）最近一次记录“预检拒绝”任务的时刻（AU-M4），只在 actor 内访问。 */
    private val lastPrecheckRecord = HashMap<Pair<DeviceId, OfferDecision>, Long>()

    /** 每个对端最近 [NEW_RECEIVE_WINDOW_MS] 内新建接收任务的时刻（RV-M2），按时间先后，只在 actor 内访问。 */
    private val recentReceiveCreations = HashMap<DeviceId, ArrayDeque<Long>>()

    /** 每个对端最近发出过的任务 / 文件通知（R7）：任务移出内存时不清除，删除会话时全部撤销。 */
    private val notifiedKeys = HashMap<DeviceId, LinkedHashSet<NotifyKey>>()
    private var publishScheduled = false
    private var janitorStarted = false

    init {
        scope.launch { for (cmd in inbox) handle(cmd) }
        // 构造时就订阅（UNDISPATCHED）：EngineHost 随后开始监听，不能漏掉第一个 Session 的 Opened
        scope.launch(start = CoroutineStart.UNDISPATCHED) {
            sessions.events.collect { e ->
                when (e) {
                    is SessionEvent.Opened -> inbox.send(Cmd.SessionOpened(e.session))
                    is SessionEvent.Closed -> if (!dispatcherReportsClose) inbox.send(Cmd.SessionClosed(e.session, e.reason))
                }
            }
        }
    }

    val tasks: StateFlow<List<TransferTaskView>> get() = tasksFlow

    val notices: SharedFlow<TransferNotice> get() = noticeFlow

    /** OFFERING、AWAITING_USER、RUNNING、RESUMING、INTERRUPTED 的任务数（20.11）。 */
    fun unfinishedCount(): StateFlow<Int> = unfinishedFlow

    /**
     * 点击“发送”（14.4、14.10）：读取元数据，10 s 内建立 Session，然后创建任务并发出 FILE_OFFER。
     * 无法建立 Session 时不发送 Offer（调用方保留待发送列表）。
     */
    suspend fun send(peer: DeviceId, files: List<SourceRef>): SendOfferResult {
        if (files.isEmpty()) return SendOfferResult.Empty
        if (files.size > ProtocolConstants.MAX_FILES_PER_OFFER) return SendOfferResult.TooMany
        val metas = files.map { it to sources.describe(it) }
        val bad = metas.filter { (_, m) -> m == null || m.isDirectory || m.size > ProtocolConstants.MAX_FILE_SIZE }.map { it.first }
        if (bad.isNotEmpty()) return SendOfferResult.Unreadable(bad)
        val session = when (val r = sessions.open(Target.Device(peer))) {
            is OpenResult.Ok -> r.session
            is OpenResult.Failed -> return SendOfferResult.ConnectFailed(r.failure)
            is OpenResult.Pairing -> {
                r.connection.close()
                return SendOfferResult.ConnectFailed(OpenFailure.NotTrusted)
            }
        }
        val done = CompletableDeferred<TransferId>()
        inbox.send(Cmd.StartSend(session, metas.map { (ref, m) -> ref to m!! }, done))
        val id = try {
            done.await()
        } catch (e: CancellationException) {
            throw e
        } catch (e: Exception) {
            // 创建任务时出现未预期的异常（已发出 StoreFailed 提示）：按未发出 Offer 处理，调用方保留待发送列表（T8）
            return SendOfferResult.ConnectFailed(OpenFailure.ProtocolError)
        }
        return SendOfferResult.Sent(id)
    }

    /** 接收方点击“接收”（15.6）：固定当前接收目录（16.3），写第一个字节之前创建目录（16.14）。 */
    fun accept(id: TransferId) {
        inbox.trySend(Cmd.Accept(id))
    }

    /** 接收方点击“拒绝”（15.3）。 */
    fun reject(id: TransferId) {
        inbox.trySend(Cmd.Reject(id))
    }

    /** 取消（18.2、18.3、18.9）。 */
    fun cancel(id: TransferId) {
        inbox.trySend(Cmd.Cancel(id))
    }

    /**
     * “继续”（17.4、17.10）：10 s 内重新建立 Session，之后交换 RESUME_STATE / RESUME_PLAN（接收方重算临时文件哈希不计入 10 s）。
     * Session 建立后返回 [ResumeResult.Started]；连接阶段被取消或中止时返回 [ResumeResult.NotResumable]。
     */
    suspend fun resume(id: TransferId): ResumeResult {
        val d = CompletableDeferred<ResumeResult>()
        inbox.send(Cmd.Resume(id, d))
        return d.await()
    }

    /** 启动恢复（17.9、M3.2）：未结束的任务 → “已中断” / “连接已断开”，随后运行一次 TempFileJanitor，之后每小时一次（17.7）。 */
    suspend fun restoreOnStartup() = request { Cmd.Restore(it) }

    /** 清空记录前放弃全部未结束任务（20.5）；返回后这些任务不再出现在 [tasks] 中。 */
    suspend fun abandonAll() = request { Cmd.AbandonAll(it) }

    /** 删除“已中断”任务的文件记录前取消整个任务（20.10）。 */
    suspend fun abandon(id: TransferId) = request { Cmd.Abandon(id, it) }

    /** 解除配对（Q7）：对该对端全部未结束的任务按本机取消处理，并发送 TRANSFER_CANCEL(UNPAIRED)。供 PairingService.unpair 使用。 */
    suspend fun cancelPeer(peer: DeviceId) = request { Cmd.CancelPeer(peer, it) }

    /**
     * 删除与该对端的会话（设备列表“删除会话”，D8）：对该对端未结束的任务按本机取消处理，然后把该对端的全部任务移出 [tasks]，
     * 删除这些任务的临时文件与“以 .txt 文件发送”的缓存，并撤销它们的系统通知；已收到的文件保留。
     * 调用方随后删除 History_Store 中该对端的记录。
     */
    suspend fun forgetPeer(peer: DeviceId) = request { Cmd.ForgetPeer(peer, it) }

    /** 分发器交来的应用消息；文件传输相关的消息返回 true。 */
    fun onMessage(session: Session, msg: ProtocolMessage): Boolean {
        when (msg) {
            is FileOffer, is FileOfferReply, is FileChunk, is FileEnd, is FileAck, is FileResult, is FileReadFailed,
            is TransferCancel, is ResumeRequest, is ResumeState, is ResumePlan,
            -> inbox.trySend(Cmd.Inbound(session, msg))
            else -> return false
        }
        return true
    }

    /**
     * 分发器在 [session] 已收到的消息全部交给 [onMessage] 之后调用（S3）：此后才把该 Session 上进行中的任务按断开处理。
     * 与 [dispatcherReportsClose] 配合使用；重复调用无副作用。
     */
    fun onSessionClosed(session: Session) {
        scope.launch { inbox.send(Cmd.SessionClosed(session, session.closed.await())) }
    }

    /** 立即运行一次 TempFileJanitor（测试与宿主使用）。 */
    suspend fun runJanitor() = request { Cmd.Janitor(it) }

    private suspend fun request(make: (CompletableDeferred<Unit>) -> Cmd) {
        val d = CompletableDeferred<Unit>()
        inbox.send(make(d))
        d.await()
    }

    // ---- 命令 ----

    private sealed interface Cmd {
        class StartSend(val session: Session, val files: List<Pair<SourceRef, SourceMeta>>, val done: CompletableDeferred<TransferId>) : Cmd {
            /** 已创建的任务（处理中途出现异常时仍把它交给调用方，T8）。 */
            var created: TransferId? = null
        }

        class Accept(val id: TransferId) : Cmd

        class Reject(val id: TransferId) : Cmd

        class Cancel(val id: TransferId) : Cmd

        class Resume(val id: TransferId, val done: CompletableDeferred<ResumeResult>) : Cmd

        class ResumeOpened(val id: TransferId, val attempt: Any, val result: OpenResult, val done: CompletableDeferred<ResumeResult>?) : Cmd

        /** 接收方：上一次的写盘协程已结束、它的结果都已回到 actor，可以读取文件列表并重算哈希（T5）。 */
        class ResumeCapture(val id: TransferId, val attempt: Any, val session: Session) : Cmd

        /** [recovered]：按记录的最终名称找回、已改名但还没记为完成的文件（index → 提交结果，AU-D17）。 */
        class ResumeStateReady(
            val id: TransferId,
            val attempt: Any,
            val session: Session,
            val states: List<ResumeFileState>,
            val digests: Map<Int, PrefixDigest>,
            val recovered: Map<Int, CommitResult.Ok> = emptyMap(),
        ) : Cmd

        /** 写盘协程改名之前请 actor 把最终名称写进任务记录；[ack] 为 false 时不再提交（AU-D17）。 */
        class PlanCommit(val id: TransferId, val index: Int, val name: String, val ack: CompletableDeferred<Boolean>) : Cmd

        class ResumeTimeout(val id: TransferId, val attempt: Any) : Cmd

        class Restore(val done: CompletableDeferred<Unit>) : Cmd

        class AbandonAll(val done: CompletableDeferred<Unit>) : Cmd

        class Abandon(val id: TransferId, val done: CompletableDeferred<Unit>) : Cmd

        class CancelPeer(val peer: DeviceId, val done: CompletableDeferred<Unit>) : Cmd

        class ForgetPeer(val peer: DeviceId, val done: CompletableDeferred<Unit>) : Cmd

        class Janitor(val done: CompletableDeferred<Unit>?) : Cmd

        class Inbound(val session: Session, val msg: ProtocolMessage) : Cmd

        class SessionOpened(val session: Session) : Cmd

        class SessionClosed(val session: Session, val reason: CloseReason) : Cmd

        class OfferTimeout(val id: TransferId) : Cmd

        /** 发送方读盘协程的结果。 */
        class SenderEvent(val sender: Sender, val event: TransferEvent) : Cmd

        class SenderChecking(val sender: Sender, val on: Boolean) : Cmd

        /** 接收方写盘协程的结果。 */
        class ReceiverEvent(val receiver: Receiver, val event: TransferEvent) : Cmd

        class TempReady(val receiver: Receiver, val index: Int, val ref: TempRef) : Cmd

        /** 写盘协程结束时当前文件的哈希状态（与临时文件 [PrefixDigest.length] 字节对应），供下次续传复用（T1）。 */
        class DigestKept(val receiver: Receiver, val index: Int, val digest: PrefixDigest) : Cmd

        data object Publish : Cmd
    }

    /** 临时文件 [ref] 前 [length] 字节的哈希状态；只读，使用时先 clone。 */
    private class PrefixDigest(val ref: TempRef, val length: Long, val md: MessageDigest)

    /** 一个任务的运行期状态。 */
    private inner class Entry(var task: TransferTask) {
        var session: Session? = null
        var offerTimer: Job? = null

        /** 已显示文件接收请求通知（21.8）。 */
        var requestShown = false

        /** RESUMING → RUNNING 时要先删除的临时文件（RESTART），交给新的写盘协程按顺序处理。 */
        val pendingDeletes = ArrayList<Pair<Int, TempRef>>()
        var sender: Sender? = null
        var receiver: Receiver? = null
        val progress = ProgressCalculator()
        var checkingPrefix = false
        var lastSaved: TransferTask? = null
        var lastSavedAt = Long.MIN_VALUE

        /** 当前这次续传尝试的标识（过期的结果按它丢弃）与续传前的中断原因（续传未完成时恢复，17.10）。 */
        var resumeAttempt: Any? = null

        /** 接收方准备 RESUME_STATE 的协程（等待旧写盘协程、重算哈希）；续传被中止时取消。 */
        var resumeJob: Job? = null

        /** 续传计时：连接阶段 10 s（17.10），Session 建立后为等待对方下一条续传消息的时限；本机重算哈希期间不计时（T1）。 */
        var resumeTimer: Job? = null
        var resumeReason: InterruptReason? = null

        /** 用户点击“继续”的调用方在等的结果；连接阶段结束或续传被中止时完成（T7）。 */
        var resumeDone: CompletableDeferred<ResumeResult>? = null

        /** 接收方正在为这条 Session 准备 RESUME_STATE；同一 Session 上重复的 RESUME_REQUEST 等它准备好后一并回复。 */
        var preparingOn: Session? = null

        /**
         * 本机（接收方）发出 RESUME_STATE 的 Session；收到对应的 RESUME_PLAN 后清空（AU-L21）。
         * 只接受对本机 RESUME_STATE 的回复：写入失败等中断之后，对方不能不经续传请求直接发计划让任务恢复写入。
         */
        var resumeStateSentOn: Session? = null

        /** 已知的临时文件前缀哈希（index → 哈希状态）：临时文件长度不变时续传不再从头重算（T1）。 */
        val digests = HashMap<Int, PrefixDigest>()

        /** 后台进度通知（21.1）。 */
        var progressNotifiedAt = Long.MIN_VALUE
        var progressShown = false

        /** 已发出的任务级通知（中断提示）与文件级通知（完成、失败）；删除会话时撤销（D8）。 */
        var transferNotified = false
        val filesNotified = HashSet<Int>()

        /** 已结束任务的快照（不再变化，发布时复用，T6）。 */
        var settledView: TransferTaskView? = null

        val id: TransferId get() = task.transferId
        val peer: DeviceId get() = task.peer
    }

    // ---- actor ----

    private fun handle(cmd: Cmd) {
        try {
            dispatch(cmd)
            trimSettled()
        } catch (e: Exception) {
            // 只有 scope 已取消时 CancellationException 才表示关闭；端口抛出的按这一条命令失败处理，actor 继续运行（R8）
            if (e is CancellationException && !scope.isActive) throw e
            // 兜底（设计“处理原则”）：未预期的异常不让 actor 退出，并完成该命令的等待方（T8）
            noticeFlow.tryEmit(TransferNotice.StoreFailed("internal error: ${e.javaClass.simpleName}"))
            release(cmd)
        }
    }

    /** 处理命令时出现异常：完成该命令的等待方，调用方（含在互斥锁内等待恢复的 EngineHost.startNetworking）不会一直等待。 */
    private fun release(cmd: Cmd) {
        when (cmd) {
            is Cmd.StartSend -> {
                val id = cmd.created
                if (id != null) cmd.done.complete(id) else cmd.done.completeExceptionally(IllegalStateException("start send failed"))
            }
            is Cmd.Resume -> cmd.done.complete(ResumeResult.NotResumable)
            is Cmd.ResumeOpened -> cmd.done?.complete(ResumeResult.NotResumable)
            is Cmd.Restore -> cmd.done.complete(Unit)
            is Cmd.AbandonAll -> cmd.done.complete(Unit)
            is Cmd.Abandon -> cmd.done.complete(Unit)
            is Cmd.CancelPeer -> cmd.done.complete(Unit)
            is Cmd.ForgetPeer -> cmd.done.complete(Unit)
            is Cmd.Janitor -> cmd.done?.complete(Unit)
            else -> Unit
        }
    }

    private fun dispatch(cmd: Cmd) {
        when (cmd) {
            is Cmd.StartSend -> startSend(cmd)
            is Cmd.Accept -> entries[cmd.id]?.let { e ->
                if (e.task.direction == Direction.RECEIVE && e.task.state == TaskState.AWAITING_USER) acceptNow(e)
            }
            is Cmd.Reject -> entries[cmd.id]?.let { step(it, TransferEvent.UserRejected) }
            is Cmd.Cancel -> entries[cmd.id]?.let { localCancel(it, TransferCancelReason.USER) }
            is Cmd.Resume -> startResumeByUser(cmd)
            is Cmd.ResumeOpened -> onResumeOpened(cmd)
            is Cmd.ResumeCapture -> onResumeCapture(cmd)
            is Cmd.ResumeStateReady -> onResumeStateReady(cmd)
            is Cmd.PlanCommit -> onPlanCommit(cmd)
            is Cmd.ResumeTimeout -> entries[cmd.id]?.let { e ->
                if (e.resumeAttempt === cmd.attempt && e.task.state == TaskState.RESUMING) {
                    // 连接阶段到期：10 s 内未能重新建立 Session，调用方显示无法连接的提示（17.10）；
                    // Session 建立之后到期：对方没有回应续传消息。两种情况都回到“已中断”并保留临时文件
                    val done = e.resumeDone
                    e.resumeDone = null
                    e.resumeAttempt = null
                    step(e, TransferEvent.ResumeFailed(e.resumeReason ?: InterruptReason.PEER_UNRESPONSIVE))
                    // 先更新状态再完成：调用方拿到结果时任务已是“已中断”
                    done?.complete(ResumeResult.ConnectFailed(OpenFailure.Timeout))
                }
            }
            is Cmd.Restore -> {
                restore()
                cmd.done.complete(Unit)
            }
            is Cmd.AbandonAll -> {
                entries.values.toList().forEach { if (!it.task.state.isTerminal) localCancel(it, TransferCancelReason.USER) }
                entries.values.toList().forEach { dispose(it) }
                entries.clear()
                settled.clear()
                publish()
                cmd.done.complete(Unit)
            }
            is Cmd.Abandon -> {
                entries[cmd.id]?.let { localCancel(it, TransferCancelReason.USER) }
                cmd.done.complete(Unit)
            }
            is Cmd.CancelPeer -> {
                entries.values.filter { it.peer == cmd.peer && !it.task.state.isTerminal }.forEach { localCancel(it, TransferCancelReason.UNPAIRED) }
                cmd.done.complete(Unit)
            }
            is Cmd.ForgetPeer -> {
                forgetPeerNow(cmd.peer)
                cmd.done.complete(Unit)
            }
            is Cmd.Janitor -> {
                janitor()
                cmd.done?.complete(Unit)
            }
            is Cmd.Inbound -> inbound(cmd.session, cmd.msg)
            is Cmd.SessionOpened -> deliverPendingCancels(cmd.session)
            is Cmd.SessionClosed -> {
                val reason = cmd.reason.interruptReason ?: return
                for (e in entries.values.toList()) {
                    if (e.session === cmd.session && !e.task.state.isTerminal) step(e, TransferEvent.Disconnected(reason))
                }
            }
            is Cmd.OfferTimeout -> entries[cmd.id]?.let { step(it, TransferEvent.OfferTimedOut) }
            is Cmd.SenderEvent -> entryOf(cmd.sender)?.let { e -> step(e, cmd.event) }
            is Cmd.SenderChecking -> entryOf(cmd.sender)?.let { e ->
                e.checkingPrefix = cmd.on
                publish()
            }
            is Cmd.ReceiverEvent -> onReceiverEvent(cmd)
            is Cmd.TempReady -> entryOf(cmd.receiver)?.let { e ->
                val pos = e.task.files.indexOfFirst { it.index == cmd.index }
                if (pos >= 0 && e.task.files[pos].tempRef != cmd.ref) {
                    e.task = e.task.copy(files = e.task.files.toMutableList().also { it[pos] = it[pos].copy(tempRef = cmd.ref) })
                    save(e, force = true)
                }
            }
            is Cmd.DigestKept -> entries[cmd.receiver.id]?.let { e ->
                val f = e.task.files.firstOrNull { it.index == cmd.index }
                if (!e.task.state.isTerminal && f != null && !f.state.isTerminal) e.digests[cmd.index] = cmd.digest
            }
            Cmd.Publish -> {
                publishScheduled = false
                publish()
            }
        }
    }

    private fun entryOf(s: Sender): Entry? = entries[s.id]?.takeIf { it.sender === s }

    private fun entryOf(r: Receiver): Entry? = entries[r.id]?.takeIf { it.receiver === r }

    // ---- 发送方：创建任务与 Offer ----

    private fun startSend(cmd: Cmd.StartSend) {
        var id: TransferId
        do {
            id = TransferId(Bytes16.of(rng.nextBytes(16)))
        } while (id in entries)
        val now = clock.wallMs()
        // 文件名中的孤立代理项无法编码为 UTF-8（AU-L2）：替换为 U+FFFD，否则 FILE_OFFER 编码失败
        val files = cmd.files.mapIndexed { i, (ref, m) ->
            TransferFile(id, i, 0, TextRules.replaceUnpaired(m.name), m.size, m.mime, m.mtime, FileState.WAITING, sourceRef = ref)
        }
        val peer = cmd.session.peer.deviceId
        val task = TransferTask(id, peer, peerName(peer, cmd.session), Direction.SEND, TaskState.OFFERING, null, null, clock.recordTime(), now, files)
        val e = Entry(task)
        e.session = cmd.session
        entries[id] = e
        cmd.created = id
        save(e, force = true)
        val offer = FileOffer(id, files.map { FileEntry(it.originalName, it.size.toULong(), it.mime, it.mtime) })
        e.offerTimer = timer(timings.senderOfferMs) { Cmd.OfferTimeout(id) }
        publish()
        if (!cmd.session.send(offer)) step(e, TransferEvent.Disconnected(InterruptReason.PEER_CLOSED))
        cmd.done.complete(id)
    }

    // ---- 收到的消息 ----

    private fun inbound(session: Session, msg: ProtocolMessage) {
        if (msg is FileOffer) {
            // S3：Session 关闭之后才分发到的 Offer 不创建任务（发送方已按“连接已断开”结束）
            if (session.isOpen) onOffer(session, msg)
            return
        }
        val id = when (msg) {
            is FileOfferReply -> msg.transferId
            is FileChunk -> msg.transferId
            is FileEnd -> msg.transferId
            is FileAck -> msg.transferId
            is FileResult -> msg.transferId
            is FileReadFailed -> msg.transferId
            is TransferCancel -> msg.transferId
            is ResumeRequest -> msg.transferId
            is ResumeState -> msg.transferId
            is ResumePlan -> msg.transferId
            else -> return
        }
        // 只有该任务的对端才能操作它
        val e = entries[id]?.takeIf { it.peer == session.peer.deviceId }
        if (e == null) {
            // R6：已移出内存（T6）或应用重启过的已结束任务，按 TaskStore 中的记录回复续传请求，与内存中已结束的任务相同
            if (msg is ResumeRequest) {
                val stored = store.get(id)?.takeIf { it.peer == session.peer.deviceId && it.state.isTerminal }
                if (stored != null) {
                    answerSettled(session, stored, msg)
                    return
                }
            }
            // E3：未知任务的 FILE_*、RESUME_* 回复 UNKNOWN_TRANSFER；TRANSFER_CANCEL、FILE_ACK、FILE_RESULT、FILE_OFFER_REPLY 忽略
            when (msg) {
                is FileChunk, is FileEnd, is FileReadFailed, is ResumeRequest, is ResumeState, is ResumePlan ->
                    session.send(TransferCancel(id, TransferCancelReason.UNKNOWN_TRANSFER))
                else -> Unit
            }
            return
        }
        if (e.task.state.isTerminal) {
            answerSettled(session, e.task, msg)
            return
        }
        when (msg) {
            is FileOfferReply -> if (e.session === session) step(e, TransferEvent.OfferReplied(msg.decision))
            is FileAck -> if (e.session === session) {
                val index = msg.fileIndex.toInt()
                e.sender?.onAck(index, msg.persisted.toLong())
                step(e, TransferEvent.AckReceived(index, msg.persisted.toLong()))
            }
            is FileResult -> if (e.session === session) step(e, TransferEvent.ResultReceived(msg.fileIndex.toInt(), msg.status, msg.detail))
            is TransferCancel -> step(e, TransferEvent.PeerCancelled(msg.reason))
            is FileChunk, is FileEnd, is FileReadFailed -> if (e.session === session) onWireFileMessage(e, session, msg)
            // 已关闭的 Session 上的续传请求不再开始交换（回复无法送达）
            is ResumeRequest -> if (session.isOpen) onResumeRequest(e, session)
            is ResumeState -> if (session.isOpen) onResumeState(e, session, msg)
            is ResumePlan -> onResumePlan(e, session, msg)
            else -> Unit
        }
    }

    /**
     * 已结束的任务 [t]（在内存中，或 R6 从 TaskStore 读出）收到的消息：迟到的消息忽略。被请求续传时：本机作为接收方已完成
     * （对方没收到最后的 FILE_RESULT）→ 回复全部已结束的 RESUME_STATE，对方据此全部 SKIP 并完成；其他情况告知对方已取消。
     */
    private fun answerSettled(session: Session, t: TransferTask, msg: ProtocolMessage) {
        if (msg is ResumeRequest && t.direction == Direction.RECEIVE && t.state == TaskState.COMPLETED) {
            session.send(ResumeState(t.transferId, t.files.map { f ->
                ResumeFileState(f.index.toUInt(), if (f.state == FileState.COMPLETED) ResumeFileStatus.COMPLETED else ResumeFileStatus.TERMINAL, 0u)
            }))
        } else if (msg is ResumeRequest || msg is ResumeState) {
            session.send(TransferCancel(t.transferId, TransferCancelReason.USER))
        }
    }

    private fun onOffer(session: Session, offer: FileOffer) {
        val peer = session.peer.deviceId
        if (offer.transferId in entries) return // 重复的 Offer
        // AU-L19：已结束的任务不一定还在内存中，transfer_id 也要和数据库中的记录比对。以前对方重用旧的 transfer_id 时，
        // 新任务会覆盖数据库中的旧记录（含已接收文件的记录）。正常的发送方每次随机生成，不会重用；与内存中的重复同样忽略
        if (store.get(offer.transferId) != null) return
        // AU-M4：同一对端未结束的接收任务数有上限；超出时直接拒绝，不建任务、不写库。
        // RV-M2：已中断的任务同样计入（以前只算等待确认、传输中和续传中，开启自动接收时，接受后断开就能让任务无限累积）
        val unfinished = entries.values.count { it.task.peer == peer && it.task.direction == Direction.RECEIVE && !it.task.state.isTerminal }
        if (unfinished >= MAX_UNFINISHED_RECEIVES_PER_PEER) {
            session.send(FileOfferReply(offer.transferId, OfferDecision.REJECT))
            return
        }
        // RV-M2：同一对端每分钟最多新建 MAX_NEW_RECEIVES_PER_WINDOW 个接收任务。只限制同时存在的任务数时，
        // 对方发完 Offer 立即取消或断开，名额马上释放，每个 Offer 仍会写库
        val createdAt = clock.monotonicMs()
        val recent = recentReceiveCreations.getOrPut(peer) { ArrayDeque() }
        while (recent.isNotEmpty() && createdAt - recent.first() >= NEW_RECEIVE_WINDOW_MS) recent.removeFirst()
        if (recent.size >= MAX_NEW_RECEIVES_PER_WINDOW) {
            session.send(FileOfferReply(offer.transferId, OfferDecision.REJECT))
            return
        }
        val dir = settings.current().receiveDirectory
        val autoAccept = trust.get(peer)?.autoAccept == true
        val decision = OfferPrecheck.decide(offer, storage.probe(dir), storage.freeSpace(dir), autoAccept)
        if (decision is PrecheckDecision.Reject && decision.reply == OfferDecision.INVALID_OFFER) {
            session.send(FileOfferReply(offer.transferId, OfferDecision.INVALID_OFFER)) // 不创建任务（E3）
            return
        }
        if (decision is PrecheckDecision.Reject) {
            // AU-M4：预检拒绝的任务会写库供界面显示；同一对端、同一原因连续发来时每个间隔内只记录 1 个，其余只回复，防止写满存储
            val now = clock.monotonicMs()
            val key = peer to decision.reply
            val last = lastPrecheckRecord[key]
            if (last != null && now - last < PRECHECK_RECORD_INTERVAL_MS) {
                session.send(FileOfferReply(offer.transferId, decision.reply))
                return
            }
            lastPrecheckRecord[key] = now
        }
        recent.addLast(createdAt)
        val files = offer.files.mapIndexed { i, f -> TransferFile(offer.transferId, i, 0, f.name, f.size.toLong(), f.mime, f.mtime, FileState.WAITING) }
        val state = when (decision) {
            is PrecheckDecision.Reject -> if (decision.reply == OfferDecision.NO_SPACE) TaskState.NO_SPACE else TaskState.CANNOT_SAVE
            else -> TaskState.AWAITING_USER
        }
        val task = TransferTask(offer.transferId, peer, peerName(peer, session), Direction.RECEIVE, state, null, null, clock.recordTime(), clock.wallMs(), files)
        val e = Entry(task)
        e.session = session
        entries[offer.transferId] = e
        if (state.isTerminal) settled += offer.transferId
        save(e, force = true)
        when (decision) {
            is PrecheckDecision.Reject -> session.send(FileOfferReply(offer.transferId, decision.reply))
            PrecheckDecision.AutoAccept -> {
                acceptNow(e)
                return
            }
            PrecheckDecision.AskUser -> {
                e.offerTimer = timer(timings.receiverOfferMs) { Cmd.OfferTimeout(offer.transferId) }
                if (lifecycle.background.value) {
                    notifier.request(NotifyKey.Transfer(offer.transferId), task.peerName, RequestKind.FILE_OFFER, files.size)
                    rememberNotified(peer, NotifyKey.Transfer(offer.transferId))
                    e.requestShown = true
                }
            }
        }
        publish()
    }

    private fun acceptNow(e: Entry) {
        val dir = settings.current().receiveDirectory
        step(e, TransferEvent.UserAccepted(dir, storage.ensureDirectory(dir)))
    }

    // ---- 接收方：数据 ----

    private fun onWireFileMessage(e: Entry, session: Session, msg: ProtocolMessage) {
        val rx = e.receiver
        if (e.task.direction != Direction.RECEIVE || e.task.state != TaskState.RUNNING || rx == null) return
        val index = when (msg) {
            is FileChunk -> msg.fileIndex.toInt()
            is FileEnd -> msg.fileIndex.toInt()
            is FileReadFailed -> msg.fileIndex.toInt()
            else -> return
        }
        val pos = e.task.files.indexOfFirst { it.index == index }
        if (pos < 0 || pos > rx.wirePos) {
            violation(session, "file index $index out of order")
            return
        }
        if (pos < rx.wirePos) return // 已结束的文件仍在途的数据（如判定校验失败之后）
        when (msg) {
            is FileChunk -> {
                val expected = rx.expected
                val n = msg.data.size.toLong()
                when (checkChunk(msg.offset.toLong(), expected, rx.queued.get(), n, timings.windowBytes, e.task.files[pos].size)) {
                    ChunkVerdict.OFFSET_MISMATCH -> {
                        violation(session, "offset ${msg.offset} != $expected")
                        return
                    }
                    ChunkVerdict.WINDOW_EXCEEDED -> {
                        violation(session, "window exceeded")
                        return
                    }
                    ChunkVerdict.BEYOND_SIZE -> {
                        // 已接收字节数超过 size 时立即判定 CHECKSUM_FAILED（17.2）：超出的数据不写盘，
                        // 按写入后的长度交给归约器，与写盘后发现超长走同一条路径（删除临时文件、回复 FILE_RESULT）
                        step(e, TransferEvent.ChunkWritten(index, expected + n, clock.localNow(), clock.wallMs()))
                        return
                    }
                    ChunkVerdict.ACCEPT -> Unit
                }
                rx.expected = expected + n
                rx.queued.addAndGet(n)
                rx.submit(WriteCmd.Chunk(index, msg.offset.toLong(), msg.data))
            }
            is FileEnd -> {
                rx.submit(WriteCmd.End(index, msg.sha256, rx.startOf[index] ?: 0L))
                advanceWire(e, rx, pos + 1)
            }
            is FileReadFailed -> {
                rx.dropped += index
                rx.submit(WriteCmd.PeerReadFailed(index))
                advanceWire(e, rx, pos + 1)
            }
            else -> Unit
        }
    }

    /** 把接收方的“线上当前文件”移到 [from] 起第一个未结束的文件。 */
    private fun advanceWire(e: Entry, rx: Receiver, from: Int) {
        var p = from
        while (p < e.task.files.size && e.task.files[p].state.isTerminal) p++
        rx.wirePos = p
        rx.expected = if (p < e.task.files.size) rx.startOf[e.task.files[p].index] ?: 0L else 0L
    }

    private fun violation(session: Session, detail: String) {
        session.connection.close(CloseReason.ProtocolError(detail))
    }

    private fun onReceiverEvent(cmd: Cmd.ReceiverEvent) {
        val e = entries[cmd.receiver.id] ?: return
        val ev = cmd.event
        if (e.task.state == TaskState.RUNNING) {
            // 传输中只接受当前写盘协程的结果（续传前已等旧的写盘协程结束，见 prepareResumeState）
            if (e.receiver === cmd.receiver) step(e, ev)
            return
        }
        // 写盘协程的提交结果晚于断开、取消或新一轮续传到达（T5）：文件已经以最终名称保存，只要它在当前任务中尚未结束，
        // 就按已完成记录（否则续传会把它再收一遍，取消后文件也会留在记录之外）
        val vd = ev as? TransferEvent.VerifyDone ?: return
        if (vd.outcome is VerifyOutcome.Committed) markCommitted(e, vd)
    }

    /** 在归约器之外把文件记为已完成（任务不在传输中时到达的提交结果，或续传时找回的文件）。 */
    private fun markCommitted(e: Entry, vd: TransferEvent.VerifyDone) {
        val committed = vd.outcome as? VerifyOutcome.Committed ?: return
        val pos = e.task.files.indexOfFirst { it.index == vd.index }
        if (pos < 0 || e.task.files[pos].state.isTerminal) return
        val before = e.task
        val f = before.files[pos]
        val done = f.copy(state = FileState.COMPLETED, persisted = f.size, finalName = committed.finalName, fullPath = committed.fullPath, storedRef = committed.storedRef)
        e.task = before.copy(files = before.files.toMutableList().also { it[pos] = done })
        e.digests.remove(vd.index)
        afterStep(e, before, vd)
    }

    /** 把写盘协程选定的最终名称写进任务记录并立即保存（AU-D17）；任务已不在或文件已结束时不再提交。 */
    private fun onPlanCommit(cmd: Cmd.PlanCommit) {
        val e = entries[cmd.id]
        val pos = e?.task?.files?.indexOfFirst { it.index == cmd.index } ?: -1
        // RV-D3：任务已结束（取消、对方取消等）时同样不再提交。取消不改变文件状态，以前只看文件状态，
        // 校验期间取消时文件仍会改名并留在接收目录中（18.3 要求删除未完成的文件）
        if (e == null || pos < 0 || e.task.state.isTerminal || e.task.files[pos].state.isTerminal) {
            cmd.ack.complete(false)
            return
        }
        val t = e.task
        e.task = t.copy(files = t.files.toMutableList().also { it[pos] = it[pos].copy(finalName = cmd.name) })
        save(e, force = true)
        cmd.ack.complete(true)
    }

    // ---- 续传 ----
    //
    // 计时（T1）：用户点击“继续”后 10 s 内必须重新建立 Session（17.10）；Session 建立之后，等待对方下一条续传消息
    // （RESUME_STATE / RESUME_PLAN）的时限为 resumeStepMs，发送方等待 RESUME_STATE 时按接收方待重算哈希的字节数延长；
    // 接收方本机重算临时文件哈希期间不计时，续传被中止时取消重算。

    private fun startResumeByUser(cmd: Cmd.Resume) {
        val e = entries[cmd.id]
        if (e == null || e.task.state != TaskState.INTERRUPTED) {
            cmd.done.complete(ResumeResult.NotResumable)
            return
        }
        e.resumeReason = e.task.interrupt?.reason
        stepWith(e, TransferEvent.ResumeRequested) { f -> if (f == TransferEffect.StartResume) openForResume(e, cmd.done) else execute(e, f) }
        if (!cmd.done.isCompleted && e.task.state != TaskState.RESUMING) cmd.done.complete(ResumeResult.NotResumable)
    }

    /** 用户点击“继续”：在 10 s 预算内重新建立 Session。连接协程不随续传中止而取消，它的结果按 attempt 丢弃。 */
    private fun openForResume(e: Entry, done: CompletableDeferred<ResumeResult>?) {
        val attempt = Any()
        val id = e.id
        val peer = e.peer
        e.resumeAttempt = attempt
        e.resumeDone = done
        armResumeTimer(e, attempt, timings.resumeMs)
        scope.launch {
            val r = try {
                sessions.open(Target.Device(peer))
            } catch (x: CancellationException) {
                throw x
            } catch (x: Exception) {
                OpenResult.Failed(OpenFailure.Unreachable)
            }
            inbox.send(Cmd.ResumeOpened(id, attempt, r, done))
        }
    }

    private fun armResumeTimer(e: Entry, attempt: Any, ms: Long) {
        e.resumeTimer?.cancel()
        val id = e.id
        e.resumeTimer = timer(ms) { Cmd.ResumeTimeout(id, attempt) }
    }

    private fun stopResumeTimer(e: Entry) {
        e.resumeTimer?.cancel()
        e.resumeTimer = null
    }

    /** 发送方等待 RESUME_STATE 的时限：接收方先要重算未完成文件的临时文件哈希（长度最多为已确认字节数加一个窗口）。 */
    private fun stateWaitMs(e: Entry): Long {
        val bytes = e.task.files.filter { !it.state.isTerminal }.sumOf { minOf(it.size, it.persisted + timings.windowBytes) }
        return timings.resumeStepMs + bytes / timings.prefixHashBytesPerSec.coerceAtLeast(1) * 1000
    }

    private fun onResumeOpened(cmd: Cmd.ResumeOpened) {
        val e = entries[cmd.id]
        if (e == null || e.resumeAttempt !== cmd.attempt || e.task.state != TaskState.RESUMING) {
            (cmd.result as? OpenResult.Pairing)?.connection?.close()
            cmd.done?.complete(ResumeResult.NotResumable)
            return
        }
        e.resumeDone = null
        when (val r = cmd.result) {
            is OpenResult.Ok -> {
                // Session 已重新建立：10 s 预算到此为止（17.10）
                stopResumeTimer(e)
                e.session = r.session
                if (e.task.direction == Direction.SEND) {
                    if (!r.session.send(ResumeRequest(e.id))) {
                        step(e, TransferEvent.Disconnected(InterruptReason.PEER_CLOSED))
                    } else {
                        armResumeTimer(e, cmd.attempt, stateWaitMs(e))
                    }
                } else {
                    prepareResumeState(e, r.session, cmd.attempt)
                }
                cmd.done?.complete(ResumeResult.Started)
            }
            is OpenResult.Failed -> {
                step(e, TransferEvent.ResumeFailed(e.resumeReason ?: InterruptReason.PEER_UNRESPONSIVE))
                cmd.done?.complete(ResumeResult.ConnectFailed(r.failure))
            }
            is OpenResult.Pairing -> {
                r.connection.close()
                step(e, TransferEvent.ResumeFailed(e.resumeReason ?: InterruptReason.PEER_UNRESPONSIVE))
                cmd.done?.complete(ResumeResult.ConnectFailed(OpenFailure.NotTrusted))
            }
        }
    }

    /**
     * 任务仍按“传输中”绑定在已关闭的旧 Session 上，而对方已在新的 Session 上发来续传消息（旧 Session 的关闭还没处理到）：
     * 先按断开处理，再按“已中断”响应。
     */
    private fun detachStale(e: Entry, session: Session) {
        if (e.task.state == TaskState.RUNNING && e.session !== session && e.session?.isOpen != true) {
            step(e, TransferEvent.Disconnected(InterruptReason.PEER_CLOSED))
        }
    }

    /** 对方发来 RESUME_REQUEST：本机是接收方，回复 RESUME_STATE（17.4，不需要再次确认）。 */
    private fun onResumeRequest(e: Entry, session: Session) {
        if (e.task.direction != Direction.RECEIVE) return
        detachStale(e, session)
        when (e.task.state) {
            TaskState.INTERRUPTED -> {
                e.resumeReason = e.task.interrupt?.reason
                val attempt = Any()
                e.resumeAttempt = attempt
                e.session = session
                stepWith(e, TransferEvent.ResumeRequested) { f -> if (f != TransferEffect.StartResume) execute(e, f) }
                prepareResumeState(e, session, attempt)
            }
            TaskState.RESUMING -> {
                // 正在为这条 Session 准备 RESUME_STATE：准备好后一并回复
                if (e.preparingOn === session) return
                // 双方同时点击“继续”，或对方重发了请求：用对方的这条 Session 回复
                val attempt = Any()
                e.resumeAttempt = attempt
                e.session = session
                e.resumeDone?.complete(ResumeResult.Started)
                e.resumeDone = null
                prepareResumeState(e, session, attempt)
            }
            else -> Unit
        }
    }

    /**
     * 接收方准备 RESUME_STATE：先等上一次的写盘协程写完已收到的数据、它的结果（如迟到的提交）回到 actor（T5），
     * 再读取文件列表并在 io 上重算临时文件哈希。本机计算期间不计时。
     */
    private fun prepareResumeState(e: Entry, session: Session, attempt: Any) {
        stopResumeTimer(e)
        e.resumeJob?.cancel()
        e.checkingPrefix = true
        e.preparingOn = session
        publish()
        val previous = e.receiver?.job
        val id = e.id
        e.resumeJob = scope.launch {
            previous?.join()
            inbox.send(Cmd.ResumeCapture(id, attempt, session))
        }
    }

    private fun onResumeCapture(cmd: Cmd.ResumeCapture) {
        val e = entries[cmd.id] ?: return
        if (e.resumeAttempt !== cmd.attempt || e.task.state != TaskState.RESUMING) return
        val files = e.task.files
        val known = HashMap(e.digests)
        val dir = e.task.receiveDir
        e.resumeJob = scope.launch(io) {
            val ready = try {
                val states = ArrayList<ResumeFileState>(files.size)
                val digests = HashMap<Int, PrefixDigest>()
                val recovered = HashMap<Int, CommitResult.Ok>()
                for (f in files) {
                    val u = f.index.toUInt()
                    if (f.state.isTerminal) {
                        states += ResumeFileState(u, if (f.state == FileState.COMPLETED) ResumeFileStatus.COMPLETED else ResumeFileStatus.TERMINAL, 0u)
                        continue
                    }
                    val claimed = dir?.let { claimCommitted(it, f) }
                    if (claimed != null) {
                        recovered[f.index] = claimed
                        states += ResumeFileState(u, ResumeFileStatus.COMPLETED, 0u)
                        continue
                    }
                    val d = f.tempRef?.let { prefixOf(it, known[f.index]) }
                    if (d == null) {
                        states += ResumeFileState(u, ResumeFileStatus.NONE, 0u)
                    } else {
                        digests[f.index] = d
                        states += ResumeFileState(u, ResumeFileStatus.PARTIAL, d.length.toULong())
                    }
                }
                Cmd.ResumeStateReady(cmd.id, cmd.attempt, cmd.session, states, digests, recovered)
            } catch (x: Exception) {
                // 本次计算已被取消时照常结束；端口抛出的异常（含 CancellationException）按本次续传失败处理，与续传超时相同（R8）
                if (x is CancellationException && !isActive) throw x
                null
            }
            inbox.send(ready ?: Cmd.ResumeTimeout(cmd.id, cmd.attempt))
        }
    }

    /**
     * 找回已改名、但还没记为完成的文件（AU-D17）：任务记录中有改名前写入的最终名称，接收目录里有这个名称、
     * 长度与文件大小相同的已提交文件，且临时文件已不在（MediaStore 的临时文件就是最终文件，引用相同时也算）。
     * 以前续传会把整个文件再收一遍，另存为 “name (1)”。查询失败时按找不到处理。
     * RV-D1：临时文件本身就是最终文件时（MediaStore），先按临时引用判断它是否已提交。按名称查到的引用写法可能与
     * 临时引用不同（external 与 external_primary 卷），MediaProvider 也可能自行改名，按名称找不到。
     */
    private fun claimCommitted(dir: DirRef, f: TransferFile): CommitResult.Ok? = try {
        val planned = f.finalName
        val temp = f.tempRef
        // 临时文件已不是待定项本身就说明提交过，不要求记录中有最终名称
        val self = temp?.let { storage.committedTemp(it) }
        if (self != null) {
            self.result.takeIf { self.length == f.size }
        } else {
            val found = planned?.let { storage.findCommitted(dir, it) }
            when {
                found == null || found.length != f.size -> null
                temp != null && temp.value != found.result.storedRef.value && storage.length(temp) != null -> null
                else -> found.result
            }
        }
    } catch (x: CancellationException) {
        throw x
    } catch (_: Exception) {
        null
    }

    /** 临时文件 [ref] 全部内容的哈希：长度与已知的哈希状态一致时直接复用，否则从头重算；读不出时为 null（E4：按 NONE 处理）。 */
    private suspend fun prefixOf(ref: TempRef, known: PrefixDigest?): PrefixDigest? {
        if (known != null && known.ref == ref) {
            val length = try {
                storage.length(ref)
            } catch (x: CancellationException) {
                throw x
            } catch (x: Exception) {
                null
            }
            if (length == known.length) return known
        }
        return hashTemp(ref, null)?.let { (n, md) -> PrefixDigest(ref, n, md) }
    }

    private fun onResumeStateReady(cmd: Cmd.ResumeStateReady) {
        val e = entries[cmd.id] ?: return
        if (e.resumeAttempt !== cmd.attempt || e.task.state != TaskState.RESUMING) return
        e.checkingPrefix = false
        e.preparingOn = null
        e.digests.clear()
        e.digests.putAll(cmd.digests)
        for ((index, r) in cmd.recovered) {
            markCommitted(e, TransferEvent.VerifyDone(index, VerifyOutcome.Committed(r.finalName, r.fullPath, r.storedRef)))
        }
        publish()
        if (!cmd.session.send(ResumeState(e.id, cmd.states))) {
            step(e, TransferEvent.Disconnected(InterruptReason.PEER_CLOSED))
        } else {
            e.resumeStateSentOn = cmd.session
            armResumeTimer(e, cmd.attempt, timings.resumeStepMs)
        }
    }

    /** 本机是发送方：收到 RESUME_STATE，由 ResumePlanner 生成计划（17.4、17.5）。 */
    private fun onResumeState(e: Entry, session: Session, msg: ResumeState) {
        if (e.task.direction != Direction.SEND) return
        detachStale(e, session)
        if (e.task.state == TaskState.INTERRUPTED) {
            // 接收方点击了“继续”（或本机等待超时之后 RESUME_STATE 才到达）
            e.resumeReason = e.task.interrupt?.reason
            stepWith(e, TransferEvent.ResumeRequested) { f -> if (f != TransferEffect.StartResume) execute(e, f) }
        }
        if (e.task.state != TaskState.RESUMING) return
        stopResumeTimer(e)
        e.resumeAttempt = null
        e.resumeDone?.complete(ResumeResult.Started)
        e.resumeDone = null
        e.session = session
        val stats = e.task.files.map { f -> f.sourceRef?.let { sources.stat(it) } }
        step(e, TransferEvent.ResumePlanned(ResumePlanner.plan(e.task, msg.files, stats)))
    }

    /** 本机是接收方：收到 RESUME_PLAN。 */
    private fun onResumePlan(e: Entry, session: Session, msg: ResumePlan) {
        if (e.task.direction != Direction.RECEIVE || e.session !== session) return
        if (e.resumeStateSentOn !== session) return // AU-L21：不是对本机 RESUME_STATE 的回复
        if (e.task.state != TaskState.RESUMING && !(e.task.state == TaskState.INTERRUPTED && session.isOpen)) return
        // start、size 在转换为 Long 之前检查范围：start ≤ size ≤ 单个文件大小上限，否则按协议错误关闭连接（不改变任务状态）
        for (p in msg.files) {
            val f = e.task.files.firstOrNull { it.index.toLong() == p.fileIndex.toLong() } ?: continue // 不属于本任务的条目由归约器忽略
            val size = p.size ?: f.size.toULong()
            if (size > ProtocolConstants.MAX_FILE_SIZE.toULong() || p.start > size) {
                violation(session, "resume plan for file ${p.fileIndex} out of range")
                return
            }
        }
        if (e.task.state == TaskState.INTERRUPTED && session.isOpen) {
            // 本机等待 RESUME_PLAN 超时之后计划才到达（对方已按计划开始发送）：接着续传
            e.resumeReason = e.task.interrupt?.reason
            stepWith(e, TransferEvent.ResumeRequested) { f -> if (f != TransferEffect.StartResume) execute(e, f) }
        }
        if (e.task.state != TaskState.RESUMING) return
        stopResumeTimer(e)
        e.resumeAttempt = null
        e.resumeJob?.cancel()
        e.resumeJob = null
        e.preparingOn = null
        e.checkingPrefix = false
        e.resumeDone?.complete(ResumeResult.Started)
        e.resumeDone = null
        e.resumeStateSentOn = null
        val plan = msg.files.map { ResumePlanEntry(it.fileIndex.toInt(), it.action, it.start.toLong(), it.size?.toLong(), it.mtime) }
        val noSpace = resumeNeedsMoreSpace(e, plan)
        step(e, TransferEvent.ResumePlanned(plan))
        if (noSpace) {
            // AU-L20：按写入失败处理（17.6），对方随即收到 FILE_RESULT(WRITE_FAILED) 并停止发送；释放空间后可再次“继续”
            e.task.files.firstOrNull { !it.state.isTerminal }?.let { step(e, TransferEvent.WriteFailed(it.index, RESUME_NO_SPACE)) }
            return
        }
        val rx = e.receiver ?: return
        for (p in plan) if (p.action == ResumeAction.CONTINUE) rx.startOf[p.index] = p.start
        advanceWire(e, rx, 0)
    }

    /**
     * 续传计划还要写入的字节数是否超过接收目录的可用空间（AU-L20）。RESTART 可以改变文件大小（17.5），最大到 1 TiB，
     * 以前接收方不重新检查空间。RESTART 会先删除原临时文件，其长度计入可用空间。无法获知可用空间时不检查（同 14.3 的预检）。
     */
    private fun resumeNeedsMoreSpace(e: Entry, plan: List<ResumePlanEntry>): Boolean {
        val dir = e.task.receiveDir ?: return false
        val free = storage.freeSpace(dir) ?: return false
        var need = 0L
        var reclaim = 0L
        for (p in plan) {
            val f = e.task.files.firstOrNull { it.index == p.index } ?: continue
            if (f.state.isTerminal) continue
            when (p.action) {
                ResumeAction.SKIP -> Unit
                ResumeAction.CONTINUE -> need += (f.size - minOf(p.start, f.size)).coerceAtLeast(0)
                ResumeAction.RESTART -> {
                    need += p.size ?: f.size
                    reclaim += f.tempRef?.let { storage.length(it) } ?: 0L
                }
            }
        }
        return need > free + reclaim
    }

    // ---- 取消与放弃 ----

    private fun localCancel(e: Entry, reason: TransferCancelReason) {
        val active = e.session?.isOpen == true && e.task.state != TaskState.INTERRUPTED
        step(e, TransferEvent.LocalCancel(active, reason))
    }

    /** 与该对端的 Session 建立后（以及写入 pending_cancel 时恰好有 Session），发出待送达的取消通知（18.9）。 */
    private fun deliverPendingCancels(session: Session) {
        if (!session.isOpen) return
        val peer = session.peer.deviceId
        for (id in store.takePendingCancels(peer)) {
            // 发不出去（连接正在关闭）时放回，下次 Session 建立后再发
            if (!session.send(TransferCancel(id, TransferCancelReason.USER))) store.addPendingCancel(peer, id)
        }
    }

    // ---- 启动恢复与清理 ----

    private fun restore() {
        for (t in store.unfinished()) {
            if (t.transferId in entries) continue
            val e = Entry(t)
            entries[t.transferId] = e
            stepWith(e, TransferEvent.Restored) { f -> execute(e, f) }
            save(e, force = true)
        }
        // 启动时删除没有被任何未结束发送任务引用的 .txt 缓存（M4）
        val referenced = entries.values.filter { it.task.direction == Direction.SEND && !it.task.state.isTerminal }
            .flatMap { it.task.files.mapNotNull { f -> f.sourceRef } }.toSet()
        for (ref in textCache.list()) if (ref !in referenced) textCache.delete(ref)
        janitor()
        if (!janitorStarted) {
            janitorStarted = true
            scope.launch {
                while (true) {
                    delay(timings.janitorIntervalMs)
                    inbox.send(Cmd.Janitor(null))
                }
            }
        }
        publish()
    }

    /** TempFileJanitor（17.7）：删除不属于进行中任务、且超过 24 h 未写入的临时文件。 */
    private fun janitor() {
        val active = entries.values.filter { it.task.state.isActive }.mapTo(HashSet()) { it.id }
        val lastWrite = HashMap<TempRef, Long>()
        for (e in entries.values) for (f in e.task.files) {
            val ref = f.tempRef ?: continue
            f.lastWriteAtUtcMs?.let { lastWrite[ref] = it }
        }
        val temps = storage.listTemps().map { t -> lastWrite[t.ref]?.let { if (it > t.lastWriteUtcMs) t.copy(lastWriteUtcMs = it) else t } ?: t }
        for (t in TempFileSelector.select(temps, active, clock.wallMs())) storage.delete(t.ref)
    }

    // ---- 归约与 effects ----

    private fun step(e: Entry, ev: TransferEvent) = stepWith(e, ev) { f -> execute(e, f) }

    private inline fun stepWith(e: Entry, ev: TransferEvent, run: (TransferEffect) -> Unit) {
        val before = e.task
        val s = TransferReducer.reduce(before, ev)
        e.task = s.state
        s.effects.forEach(run)
        afterStep(e, before, ev)
    }

    private fun execute(e: Entry, f: TransferEffect) {
        when (f) {
            is TransferEffect.Send -> {
                val s = e.session?.takeIf { it.isOpen } ?: sessions.session(e.peer)
                val ok = s?.send(f.msg) == true
                // 取消通知发不出去时改为待送达（18.9）
                if (!ok && f.msg is TransferCancel) addPendingCancel(e)
            }
            is TransferEffect.StartFile -> startFile(e, f.index, f.offset)
            TransferEffect.StopSending -> e.sender?.stop()
            is TransferEffect.Verify -> {
                val file = e.task.files.firstOrNull { it.index == f.index } ?: return
                val name = FileNameSanitizer.sanitize(file.originalName, profile, file.startedAt ?: clock.localNow())
                e.receiver?.let { it.submit(WriteCmd.Verify(f.index, f.sha256, name, file.size, it.startOf[f.index] ?: 0L)) }
            }
            is TransferEffect.DeleteTemp -> {
                val rx = e.receiver
                val ref = e.task.files.firstOrNull { it.index == f.index }?.tempRef
                e.digests.remove(f.index)
                if (rx != null && rx.isOpen) {
                    rx.dropped.add(f.index)
                    rx.submit(WriteCmd.Delete(f.index, ref))
                } else if (e.task.state == TaskState.RUNNING) {
                    // RESUMING → RUNNING（RESTART）：由即将创建的写盘协程在写入之前删除
                    if (ref != null) e.pendingDeletes += f.index to ref
                } else if (ref != null) {
                    deleteAfter(rx, listOf(f.index to ref))
                }
            }
            is TransferEffect.AddPendingCancel -> addPendingCancel(e)
            is TransferEffect.StartOfferTimer -> e.offerTimer = timer(f.ms) { Cmd.OfferTimeout(e.id) }
            TransferEffect.CancelOfferTimer -> {
                e.offerTimer?.cancel()
                e.offerTimer = null
            }
            TransferEffect.StartResume -> openForResume(e, null)
            TransferEffect.AbortResume -> {
                e.resumeAttempt = null
                e.resumeJob?.cancel()
                e.resumeJob = null
                stopResumeTimer(e)
                e.preparingOn = null
                e.checkingPrefix = false
                // 连接阶段被中止：调用方不再等待连接结果（T7）
                e.resumeDone?.complete(ResumeResult.NotResumable)
                e.resumeDone = null
            }
            TransferEffect.ProtocolViolation -> e.session?.connection?.close(CloseReason.ProtocolError("transfer ${e.id}"))
        }
    }

    /** 等 [rx] 的写盘协程结束后删除这些临时文件；它已经提交的文件不删（临时文件可能就是最终文件，T5）。删除失败由 TempFileJanitor 兜底。 */
    private fun deleteAfter(rx: Receiver?, temps: List<Pair<Int, TempRef>>) {
        scope.launch(io) {
            rx?.job?.join()
            for ((index, ref) in temps) {
                if (rx != null && index in rx.committed) continue
                runCatching { storage.delete(ref) }
            }
        }
    }

    private fun addPendingCancel(e: Entry) {
        if (store.addPendingCancel(e.peer, e.id) is StoreResult.Failed) noticeFlow.tryEmit(TransferNotice.PendingCancelNotSaved(e.id))
        sessions.session(e.peer)?.let { deliverPendingCancels(it) }
    }

    private fun startFile(e: Entry, index: Int, offset: Long) {
        val session = e.session ?: return
        val sender = e.sender?.takeIf { it.session === session } ?: run {
            e.sender?.close()
            Sender(e.id, session).also { e.sender = it }
        }
        val f = e.task.files.firstOrNull { it.index == index } ?: return
        val ref = f.sourceRef
        if (ref == null) {
            inbox.trySend(Cmd.SenderEvent(sender, TransferEvent.SourceReadFailed(index)))
            return
        }
        sender.start(index, ref, offset)
    }

    /** 每次归约之后：维护运行期状态、通知、写库与发布。 */
    private fun afterStep(e: Entry, before: TransferTask, ev: TransferEvent) {
        val t = e.task
        val now = clock.monotonicMs()
        if (before.state != t.state) {
            if (t.state == TaskState.RUNNING) {
                e.progress.reset(now, transferred(t))
                val session = e.session
                val dir = t.receiveDir
                if (t.direction == Direction.RECEIVE && session != null && dir != null) {
                    val previous = e.receiver
                    previous?.close()
                    val rx = Receiver(e.id, session, dir, HashMap(e.digests), previous?.job)
                    e.receiver = rx
                    for ((index, ref) in e.pendingDeletes) rx.submit(WriteCmd.Delete(index, ref))
                    e.pendingDeletes.clear()
                    advanceWire(e, rx, 0)
                }
            }
            if (before.state == TaskState.AWAITING_USER && e.requestShown) {
                notifier.cancel(NotifyKey.Transfer(t.transferId))
                e.requestShown = false
            }
            if (t.state.isTerminal || t.state == TaskState.INTERRUPTED) stopRuntime(e)
            if (t.state.isTerminal) settled += t.transferId
            if (t.state.isTerminal && t.direction == Direction.SEND) {
                // 发送任务结束后删除“以 .txt 文件发送”的缓存（M4）
                for (f in t.files) f.sourceRef?.let { if (textCache.owns(it)) textCache.delete(it) }
            }
        } else if (t !== before) {
            e.progress.sample(now, transferred(t))
        }
        notifyChanges(e, before)
        if (t != before) save(e, force = structural(before, t))
        if (before.state != t.state || structural(before, t)) publish() else if (t !== before) schedulePublish()
        // 进入 RUNNING 后若 ChunkWritten 让当前文件进入终态（如超过 size），线上当前文件随之前移
        val rx = e.receiver
        if (rx != null && t.state == TaskState.RUNNING && rx.wirePos < t.files.size && t.files[rx.wirePos].state.isTerminal) {
            rx.dropped += t.files[rx.wirePos].index
            advanceWire(e, rx, rx.wirePos + 1)
        }
        if (ev is TransferEvent.Disconnected) e.checkingPrefix = false
    }

    /** 状态或任何文件的状态、临时文件引用发生变化时立即写库；只有进度变化时最多每 1 s 写一次（M2）。 */
    private fun structural(a: TransferTask, b: TransferTask): Boolean =
        a.state != b.state || a.interrupt != b.interrupt || a.files.size != b.files.size ||
            a.files.indices.any { a.files[it].state != b.files[it].state || a.files[it].tempRef != b.files[it].tempRef }

    private fun stopRuntime(e: Entry) {
        e.offerTimer?.cancel()
        e.offerTimer = null
        stopResumeTimer(e)
        e.resumeJob?.cancel()
        e.resumeJob = null
        e.preparingOn = null
        e.resumeDone?.complete(ResumeResult.NotResumable)
        e.resumeDone = null
        e.sender?.close()
        e.sender = null
        e.receiver?.close()
        e.checkingPrefix = false
        if (e.task.state.isTerminal) e.digests.clear()
        if (e.progressShown) {
            notifier.cancel(NotifyKey.Transfer(e.id))
            e.progressShown = false
        }
    }

    /** 释放一个将被移出内存的任务。 */
    private fun dispose(e: Entry) {
        stopRuntime(e)
    }

    /**
     * 删除会话（D8）：取消该对端未结束的任务，把它的全部任务移出内存，删除这些任务未完成文件的临时文件和
     * 不再被其他未结束任务引用的 .txt 缓存，撤销它们的系统通知。已收到的文件保留。
     */
    private fun forgetPeerNow(peer: DeviceId) {
        lastPrecheckRecord.keys.removeAll { it.first == peer }
        recentReceiveCreations.remove(peer)
        val mine = entries.values.filter { it.peer == peer }
        mine.forEach { if (!it.task.state.isTerminal) localCancel(it, TransferCancelReason.USER) }
        for (e in mine) {
            dispose(e)
            entries.remove(e.id)
            settled.remove(e.id)
        }
        val inUse = entries.values.filter { it.task.direction == Direction.SEND && !it.task.state.isTerminal }
            .flatMapTo(HashSet()) { it.task.files.mapNotNull { f -> f.sourceRef } }
        for (e in mine) {
            val t = e.task
            if (t.direction == Direction.SEND) {
                for (f in t.files) f.sourceRef?.let { if (it !in inUse && textCache.owns(it)) textCache.delete(it) }
            } else {
                // 取消时已删除的临时文件再删一次没有副作用
                val temps = t.files.filter { it.state != FileState.COMPLETED }.mapNotNull { f -> f.tempRef?.let { f.index to it } }
                if (temps.isNotEmpty()) deleteAfter(e.receiver, temps)
            }
        }
        // 撤销通知：内存中任务记下的，加上按对端记下的（含已移出内存的任务，R7）
        val keys = notifiedKeys.remove(peer) ?: LinkedHashSet()
        for (e in mine) {
            if (e.transferNotified || e.requestShown) keys += NotifyKey.Transfer(e.id)
            for (i in e.filesNotified) keys += NotifyKey.File(e.id, i)
        }
        keys.forEach { notifier.cancel(it) }
        publish()
    }

    /** 记下发给 [peer] 的任务 / 文件通知（R7）；每个对端只保留最近 [NOTIFIED_KEYS_PER_PEER] 个。 */
    private fun rememberNotified(peer: DeviceId, key: NotifyKey) {
        val keys = notifiedKeys.getOrPut(peer) { LinkedHashSet() }
        keys.remove(key)
        keys += key
        if (keys.size > NOTIFIED_KEYS_PER_PEER) keys.remove(keys.first())
    }

    /** T6：内存中只保留全部未结束的任务和最近结束的 settledKept 个任务；更早结束的移出 [tasks]（界面从 TaskStore 读取）。 */
    private fun trimSettled() {
        if (settled.size <= timings.settledKept) return
        val it = settled.iterator()
        while (settled.size > timings.settledKept && it.hasNext()) {
            val id = it.next()
            it.remove()
            entries.remove(id)?.let { e -> dispose(e) }
        }
        publish()
    }

    private fun transferred(t: TransferTask): Long = t.files.sumOf { if (it.state.isTerminal) it.size else it.persisted }

    private fun save(e: Entry, force: Boolean) {
        val now = clock.monotonicMs()
        if (!force && now - e.lastSavedAt < timings.saveIntervalMs) return
        if (e.lastSaved == e.task) return
        val t = e.task.copy(updatedAtUtcMs = clock.wallMs())
        e.task = t
        e.lastSaved = t
        e.lastSavedAt = now
        val r = store.save(t)
        if (r is StoreResult.Failed) noticeFlow.tryEmit(TransferNotice.StoreFailed(r.detail))
    }

    // ---- 通知（21.1、21.7、21.10） ----

    private fun notifyChanges(e: Entry, before: TransferTask) {
        val t = e.task
        if (!lifecycle.background.value) return
        val name = t.peerName
        for (i in t.files.indices) {
            val f = t.files[i]
            val old = before.files.getOrNull(i)?.state
            if (old == f.state) continue
            when (f.state) {
                FileState.COMPLETED -> if (t.direction == Direction.RECEIVE) {
                    f.storedRef?.let {
                        notifier.fileCompleted(NotifyKey.File(t.transferId, f.index), name, f.finalName ?: f.originalName, it)
                        rememberNotified(t.peer, NotifyKey.File(t.transferId, f.index))
                        e.filesNotified += f.index
                    }
                }
                FileState.READ_FAILED, FileState.CHECKSUM_FAILED, FileState.WRITE_FAILED -> {
                    notifier.problem(NotifyKey.File(t.transferId, f.index), t.peer, name, f.originalName, f.state.name)
                    rememberNotified(t.peer, NotifyKey.File(t.transferId, f.index))
                    e.filesNotified += f.index
                }
                else -> Unit
            }
        }
        if (before.state != t.state && t.state == TaskState.INTERRUPTED) {
            val file = t.files.firstOrNull { !it.state.isTerminal }?.originalName
            notifier.problem(NotifyKey.Transfer(t.transferId), t.peer, name, file, "INTERRUPTED:${t.interrupt?.reason?.name}")
            rememberNotified(t.peer, NotifyKey.Transfer(t.transferId))
            e.transferNotified = true
        }
        if (t.state == TaskState.RUNNING) {
            val now = clock.monotonicMs()
            if (now - e.progressNotifiedAt >= timings.progressNotifyMs) {
                e.progressNotifiedAt = now
                e.progressShown = true
                val cur = t.files.firstOrNull { !it.state.isTerminal }
                val p = e.progress.snapshot(now, t.files.sumOf { it.size }, false)
                notifier.progress(t.transferId, name, cur?.originalName ?: "", p.percent)
            }
        }
    }

    // ---- 发布 ----

    private fun schedulePublish() {
        if (publishScheduled) return
        publishScheduled = true
        timer(timings.publishIntervalMs) { Cmd.Publish }
    }

    private fun publish() {
        val now = clock.monotonicMs()
        tasksFlow.value = entries.values.map { view(it, now) }
        unfinishedFlow.value = entries.values.count { !it.task.state.isTerminal }
    }

    private fun view(e: Entry, now: Long): TransferTaskView {
        val t = e.task
        // 已结束的任务快照不再变化：复用，发布的开销只随未结束的任务增长（T6）
        if (t.state.isTerminal) e.settledView?.takeIf { it.task === t }?.let { return it }
        val total = t.files.sumOf { it.size }
        val done = transferred(t)
        val running = t.state == TaskState.RUNNING
        val snap = e.progress.snapshot(now, total, t.state == TaskState.COMPLETED)
        val percent = if (total == 0L) (if (t.state == TaskState.COMPLETED) 100 else 0) else ((done.coerceAtMost(total) * 100) / total).toInt()
        val p = Progress(percent, done, total, if (running) snap.bytesPerSec else 0, if (running) snap.etaSec else null)
        val current = if (t.state == TaskState.RUNNING) t.files.firstOrNull { !it.state.isTerminal }?.index else null
        val files = t.files.map { f ->
            val fileDone = if (f.state == FileState.COMPLETED) f.size else f.persisted
            val filePercent = when {
                f.size == 0L -> if (f.state == FileState.COMPLETED) 100 else 0
                else -> ((fileDone.coerceAtMost(f.size) * 100) / f.size).toInt()
            }
            if (f.index == current && p.bytesPerSec > 0) {
                Progress(filePercent, fileDone, f.size, p.bytesPerSec, (f.size - fileDone).coerceAtLeast(0) / p.bytesPerSec)
            } else {
                Progress(filePercent, fileDone, f.size, 0, null)
            }
        }
        return TransferTaskView(t, p, files, e.checkingPrefix).also { if (t.state.isTerminal) e.settledView = it }
    }

    private fun timer(ms: Long, make: () -> Cmd): Job = scope.launch {
        delay(ms)
        inbox.send(make())
    }

    private fun peerName(peer: DeviceId, session: Session?): String =
        trust.get(peer)?.displayName ?: session?.peer?.displayName ?: ""

    // ---- 发送方读盘协程 ----

    /** 一个发送任务在一个 Session 上的数据源：容量为 2 的缓冲 + 读盘协程（C4.5 FileSender）。 */
    private inner class Sender(val id: TransferId, val session: Session) : ChunkSource {
        private val buffer = ArrayDeque<ProtocolMessage>()
        private val wake = Channel<Unit>(Channel.CONFLATED)
        private val handle = session.attachChunkSource(this)
        private var job: Job? = null

        /** 每次 start / stop 加 1；被取消的读盘协程不能再往缓冲里放数据（在 buffer 锁内检查）。 */
        private var gen = 0

        @Volatile
        private var index = -1

        @Volatile
        private var acked = 0L

        override fun poll(): ProtocolMessage? {
            val m = synchronized(buffer) { buffer.removeFirstOrNull() }
            if (m != null) wake.trySend(Unit)
            return m
        }

        fun onAck(index: Int, persisted: Long) {
            if (index == this.index && persisted > acked) {
                acked = persisted
                wake.trySend(Unit)
            }
        }

        fun start(index: Int, ref: SourceRef, offset: Long) {
            stop()
            this.index = index
            acked = offset
            val g = synchronized(buffer) { gen }
            job = scope.launch(io) {
                try {
                    run(g, index, ref, offset)
                } catch (x: CancellationException) {
                    throw x
                } catch (x: Exception) {
                    // 源文件端口抛出异常：按读取失败处理（14.7），不让异常结束进程
                    if (synchronized(buffer) { gen == g }) post(TransferEvent.SourceReadFailed(index))
                }
            }
        }

        fun stop() {
            job?.cancel()
            job = null
            synchronized(buffer) {
                gen++
                buffer.clear()
            }
        }

        fun close() {
            stop()
            handle.detach()
        }

        /** 放入缓冲；本协程已被 stop 取代时返回 false。 */
        private suspend fun push(g: Int, m: ProtocolMessage): Boolean {
            while (true) {
                val r = synchronized(buffer) {
                    when {
                        gen != g -> 0
                        buffer.size < BUFFER_CAPACITY -> {
                            buffer.addLast(m)
                            1
                        }
                        else -> 2
                    }
                }
                when (r) {
                    0 -> return false
                    1 -> {
                        handle.signal()
                        return true
                    }
                }
                wake.receive()
            }
        }

        private suspend fun post(ev: TransferEvent) = inbox.send(Cmd.SenderEvent(this, ev))

        private suspend fun run(g: Int, index: Int, ref: SourceRef, offset: Long) {
            val reader = when (val r = sources.open(ref, 0)) {
                is ReadResult.Ok -> r.value
                is ReadResult.Failed -> {
                    post(TransferEvent.SourceReadFailed(index))
                    return
                }
            }
            try {
                val md = MessageDigest.getInstance("SHA-256")
                val buf = ByteArray(timings.chunkBytes)
                var pos = 0L
                if (offset > 0) {
                    // 续传：先从磁盘重新计算 [0, offset) 的哈希
                    inbox.send(Cmd.SenderChecking(this, true))
                    while (pos < offset) {
                        val want = minOf(buf.size.toLong(), offset - pos).toInt()
                        val n = readSome(reader, buf, want) ?: return post(TransferEvent.SourceReadFailed(index))
                        if (n < 0) return post(TransferEvent.SourceReadFailed(index))
                        md.update(buf, 0, n)
                        pos += n
                    }
                    inbox.send(Cmd.SenderChecking(this, false))
                }
                while (true) {
                    // 未确认数据 ≤ 4 MiB（C1.13）
                    while (pos + buf.size - acked > timings.windowBytes) wake.receive()
                    val n = readSome(reader, buf, buf.size) ?: return post(TransferEvent.SourceReadFailed(index))
                    if (n < 0) break
                    md.update(buf, 0, n)
                    if (!push(g, FileChunk(id, index.toUInt(), pos.toULong(), Bytes.of(buf, 0, n)))) return
                    pos += n
                }
                val sha = Bytes.of(md.digest())
                if (!push(g, FileEnd(id, index.toUInt(), sha))) return
                post(TransferEvent.FileEndSent(index, sha))
            } finally {
                runCatching { reader.close() }
            }
        }

        /** 读取最多 [len] 字节；失败返回 null，EOF 返回 -1。 */
        private fun readSome(reader: ChunkReader, buf: ByteArray, len: Int): Int? = when (val r = reader.read(buf, 0, len)) {
            is ReadResult.Ok -> r.value
            is ReadResult.Failed -> null
        }
    }

    // ---- 接收方写盘协程 ----

    private sealed interface WriteCmd {
        class Chunk(val index: Int, val offset: Long, val data: Bytes) : WriteCmd

        /** [start] 为该文件本次的起点（没有收到数据块时，从这里打开临时文件）。 */
        class End(val index: Int, val sha256: Bytes, val start: Long) : WriteCmd

        class PeerReadFailed(val index: Int) : WriteCmd

        class Verify(val index: Int, val sha256: Bytes, val name: String, val size: Long, val start: Long) : WriteCmd

        class Delete(val index: Int, val ref: TempRef?) : WriteCmd
    }

    /** 一个接收任务在一个 Session 上的写盘协程（C4.5 FileReceiver）。 */
    private inner class Receiver(
        val id: TransferId,
        val session: Session,
        private val dir: com.lantransfer.domain.DirRef,
        /** 续传前得到的临时文件哈希状态（index → 状态），长度与续传起点一致时接着计算。 */
        private val prefix: Map<Int, PrefixDigest>,
        /** 上一次的写盘协程（续传时先等它写完）。 */
        private val previous: Job?,
    ) {
        private val queue = Channel<WriteCmd>(Channel.UNLIMITED)

        /** 已入队、尚未写盘的数据字节数（窗口检查用）。 */
        val queued = AtomicLong(0)

        /** 已判定结束的文件：队列中它的数据直接丢弃。 */
        val dropped: MutableSet<Int> = ConcurrentHashMap.newKeySet()

        /** 已提交为最终文件的文件：之后的删除命令不再删除它的临时文件引用（可能就是最终文件，T5）。 */
        val committed: MutableSet<Int> = ConcurrentHashMap.newKeySet()

        // ---- 以下三项只在 actor 中访问 ----

        /** 线上当前文件在 files 中的位置；之前的文件不再接受数据。 */
        var wirePos = 0

        /** 当前文件期望的下一个 offset。 */
        var expected = 0L

        /** 续传计划中 CONTINUE 的起点。 */
        val startOf = HashMap<Int, Long>()

        @Volatile
        var isOpen = true
            private set

        fun submit(c: WriteCmd) {
            if (!queue.trySend(c).isSuccess && c is WriteCmd.Chunk) queued.addAndGet(-c.data.size.toLong())
        }

        /** 不再接收新数据；已入队的命令处理完后结束。 */
        fun close() {
            isOpen = false
            queue.close()
        }

        // ---- 写盘协程内部状态 ----
        private var cur = -1
        private var writer: TempWriter? = null
        private var temp: TempRef? = null
        private var md: MessageDigest? = null
        private var persisted = 0L
        private var ackedBytes = 0L
        private var ackedAt = 0L
        private var failed = false

        /** 放在全部字段之后启动：协程可能立即在另一个线程上运行。 */
        val job: Job = scope.launch(io) { loop() }

        private suspend fun post(ev: TransferEvent) = inbox.send(Cmd.ReceiverEvent(this, ev))

        @OptIn(ExperimentalCoroutinesApi::class)
        private suspend fun loop() {
            previous?.join()
            try {
                while (true) {
                    // 等待新命令最多到下一次定时 ACK：用 select 而不是 withTimeoutOrNull，超时不会丢掉刚取出的命令（T3）
                    val c: ChannelResult<WriteCmd>? = if (writer != null && persisted > ackedBytes) {
                        val wait = (ackedAt + timings.ackIntervalMs - clock.monotonicMs()).coerceAtLeast(1)
                        select {
                            queue.onReceiveCatching { it }
                            onTimeout(wait) { null }
                        }
                    } else {
                        queue.receiveCatching()
                    }
                    if (c == null) {
                        sendAck() // 200 ms 内没有新数据：确认已写入的部分
                        continue
                    }
                    val cmd = c.getOrNull() ?: break
                    try {
                        process(cmd)
                    } catch (x: CancellationException) {
                        throw x
                    } catch (x: Exception) {
                        fail(cmd, x)
                    }
                }
            } finally {
                keepDigest()
                runCatching { closeWriter() }
            }
        }

        /**
         * 处理一条命令时存储端口抛出异常（T2）：数据、结束与校验命令按该文件写入失败上报（任务进入“已中断”，保留临时文件），
         * 其余命令忽略（删除失败由 TempFileJanitor 兜底）。
         */
        private suspend fun fail(c: WriteCmd, x: Exception) {
            val index = when (c) {
                is WriteCmd.Chunk -> c.index
                is WriteCmd.End -> c.index
                is WriteCmd.Verify -> c.index
                else -> return
            }
            if (failed) return
            failed = true
            runCatching { closeWriter() }
            post(TransferEvent.WriteFailed(index, x.message ?: x.javaClass.simpleName))
        }

        /** 结束时把当前文件的哈希状态交回 actor：临时文件长度不变时，下次续传不必从头重算（T1）。 */
        private fun keepDigest() {
            val w = writer
            val m = md
            val t = temp
            if (w == null || m == null || t == null || cur < 0) return
            val copy = runCatching { m.clone() as MessageDigest }.getOrNull() ?: return
            inbox.trySend(Cmd.DigestKept(this, cur, PrefixDigest(t, persisted, copy)))
        }

        private suspend fun process(c: WriteCmd) {
            when (c) {
                is WriteCmd.Chunk -> {
                    queued.addAndGet(-c.data.size.toLong())
                    if (failed || c.index in dropped) return
                    if (!ensureOpen(c.index, c.offset)) return
                    val w = writer ?: return
                    val bytes = c.data.toByteArray()
                    when (val r = w.write(bytes)) {
                        IoResult.Ok -> Unit
                        is IoResult.Failed -> {
                            failed = true
                            post(TransferEvent.WriteFailed(c.index, r.detail))
                            return
                        }
                    }
                    md?.update(bytes)
                    persisted = c.offset + c.data.size
                    post(TransferEvent.ChunkWritten(c.index, persisted, clock.localNow(), clock.wallMs()))
                    val now = clock.monotonicMs()
                    if (persisted - ackedBytes >= timings.ackBytes || now - ackedAt >= timings.ackIntervalMs) sendAck()
                }
                is WriteCmd.End -> {
                    if (failed || c.index in dropped) return
                    if (!ensureOpen(c.index, c.start)) return
                    sendAck(force = true) // 文件结束时也确认一次
                    post(TransferEvent.EndReceived(c.index, c.sha256, clock.localNow()))
                }
                is WriteCmd.PeerReadFailed -> {
                    if (cur == c.index) closeWriter()
                    post(TransferEvent.PeerReadFailed(c.index))
                }
                is WriteCmd.Verify -> verify(c)
                is WriteCmd.Delete -> {
                    if (c.index in committed) return
                    val ref = c.ref ?: temp.takeIf { cur == c.index }
                    if (cur == c.index) closeWriter()
                    ref?.let { storage.delete(it) }
                }
            }
        }

        /** 打开第 [index] 个文件的临时文件，从 [offset] 处追加；续传时接着之前的哈希状态。 */
        private suspend fun ensureOpen(index: Int, offset: Long): Boolean {
            if (cur == index && writer != null) return true
            closeWriter()
            val ref = storage.createTemp(dir, id, index)
            inbox.send(Cmd.TempReady(this, index, ref))
            val known = prefix[index]?.takeIf { it.ref == ref && it.length == offset }
            val digest = when {
                offset == 0L -> MessageDigest.getInstance("SHA-256")
                known != null -> known.md.clone() as MessageDigest
                else -> hashTemp(ref, offset)?.second
            }
            if (digest == null) {
                failed = true
                post(TransferEvent.WriteFailed(index, "无法读取临时文件"))
                return false
            }
            val w = when (val r = storage.openAppend(ref, offset)) {
                is WriteResult.Ok -> r.value
                is WriteResult.Failed -> {
                    failed = true
                    post(TransferEvent.WriteFailed(index, r.detail))
                    return false
                }
            }
            cur = index
            temp = ref
            writer = w
            md = digest
            persisted = offset
            ackedBytes = offset
            ackedAt = clock.monotonicMs()
            return true
        }

        private fun sendAck(force: Boolean = false) {
            if (cur < 0 || (!force && persisted <= ackedBytes)) return
            session.send(FileAck(id, cur.toUInt(), persisted.toULong()))
            ackedBytes = persisted
            ackedAt = clock.monotonicMs()
        }

        private suspend fun verify(c: WriteCmd.Verify) {
            if (failed || c.index in dropped) return
            if (cur != c.index || writer == null) {
                if (!ensureOpen(c.index, c.start)) return
            }
            val w = writer!!
            when (val r = w.flushSync()) {
                IoResult.Ok -> Unit
                is IoResult.Failed -> {
                    failed = true
                    post(TransferEvent.WriteFailed(c.index, r.detail))
                    return
                }
            }
            val ok = persisted == c.size && Bytes.of(md!!.digest()) == c.sha256
            val ref = temp!!
            closeWriter()
            val outcome = if (!ok) VerifyOutcome.ChecksumMismatch else commitPlanned(c, ref)
            post(TransferEvent.VerifyDone(c.index, outcome))
        }

        /**
         * 改名之前先选定最终名称、写进任务记录（经 actor 保存到数据库），再按这个名称不覆盖地改名（AU-D17）。
         * 进程在改名之后、“已完成”写库之前被结束时，续传按记录的名称找回文件（claimCommitted），不再整个重收。
         * 名称在改名前被占用时换下一个序号。
         */
        private suspend fun commitPlanned(c: WriteCmd.Verify, ref: TempRef): VerifyOutcome {
            // RV-D4：改名时被占用的名称记下来，之后按已占用处理，序号仍取最小可用的（16.11）。以前改为从下一个序号开始，
            // 基础名被占用时会跳过 “(1)”；名称查询与改名结果不一致时，每次都选回同一个名称，重试满 256 次才失败
            val taken = HashSet<String>()
            repeat(MAX_COMMIT_ATTEMPTS) {
                val name = NameCollisionResolver.resolve(c.name, profile, exists = { n -> taken.any { it.equals(n, ignoreCase = profile == FsProfile.WINDOWS) } || storage.exists(dir, n) })
                val ack = CompletableDeferred<Boolean>()
                inbox.send(Cmd.PlanCommit(id, c.index, name, ack))
                if (!ack.await()) return VerifyOutcome.CommitFailed("任务已结束")
                when (val r = storage.commitAs(ref, name)) {
                    is CommitResult.Ok -> {
                        committed += c.index
                        return VerifyOutcome.Committed(r.finalName, r.fullPath, r.storedRef)
                    }
                    CommitResult.NameTaken -> taken += name
                    is CommitResult.Failed -> return VerifyOutcome.CommitFailed(r.detail)
                }
            }
            return VerifyOutcome.CommitFailed("重名冲突次数过多")
        }

        private fun closeWriter() {
            writer?.close()
            writer = null
            cur = -1
            md = null
        }
    }

    /**
     * 读出临时文件 [0, upTo)（null 表示全部）的哈希；读不出、端口抛出异常或长度不足时返回 null（E4：按 NONE 处理）。
     * 每读一块检查一次取消：续传被中止时尽快停止（T1）。
     */
    private suspend fun hashTemp(ref: TempRef, upTo: Long?): Pair<Long, MessageDigest>? {
        val reader = try {
            when (val r = storage.openRead(ref)) {
                is ReadResult.Ok -> r.value
                is ReadResult.Failed -> return null
            }
        } catch (x: CancellationException) {
            throw x
        } catch (x: Exception) {
            return null
        }
        try {
            val md = MessageDigest.getInstance("SHA-256")
            val buf = ByteArray(timings.chunkBytes)
            var total = 0L
            while (upTo == null || total < upTo) {
                currentCoroutineContext().ensureActive()
                val want = if (upTo == null) buf.size else minOf(buf.size.toLong(), upTo - total).toInt()
                val n = when (val r = reader.read(buf, 0, want)) {
                    is ReadResult.Ok -> r.value
                    is ReadResult.Failed -> return null
                }
                if (n < 0) break
                md.update(buf, 0, n)
                total += n
            }
            if (upTo != null && total < upTo) return null
            return total to md
        } catch (x: CancellationException) {
            throw x
        } catch (x: Exception) {
            return null
        } finally {
            runCatching { reader.close() }
        }
    }

    internal companion object {
        /** FileSender 的缓冲容量（C4.5）。 */
        const val BUFFER_CAPACITY = 2

        /** 每个对端记下的通知键数上限（R7）。 */
        const val NOTIFIED_KEYS_PER_PEER = 500

        /** 同一对端未结束（等待确认、传输中、已中断、续传中）的接收任务数上限（AU-M4、RV-M2）。 */
        const val MAX_UNFINISHED_RECEIVES_PER_PEER = 16

        /** 同一对端在 [NEW_RECEIVE_WINDOW_MS] 内最多新建的接收任务数（RV-M2）。 */
        const val MAX_NEW_RECEIVES_PER_WINDOW = 30

        /** 新建接收任务的计数窗口（RV-M2）。 */
        const val NEW_RECEIVE_WINDOW_MS = 60_000L

        /** 同一对端、同一拒绝原因两次记录“预检拒绝”任务之间的最短间隔（AU-M4）。 */
        const val PRECHECK_RECORD_INTERVAL_MS = 60_000L

        /** 提交时换名称重试的次数上限（AU-D17），与平台实现的不覆盖改名一致。 */
        const val MAX_COMMIT_ATTEMPTS = 256

        /** 续传时空间不足的写入失败说明（AU-L20），显示为“写入失败：存储空间不足”。 */
        const val RESUME_NO_SPACE = "存储空间不足"
    }
}

/** 收到 FILE_CHUNK 时的检查结果（RC-18）。 */
internal enum class ChunkVerdict { ACCEPT, OFFSET_MISMATCH, WINDOW_EXCEEDED, BEYOND_SIZE }

/**
 * FILE_CHUNK 的检查顺序与 C# 侧 `CheckChunk` 相同（RC-18）：offset 不连续、超出流控窗口都是协议错误，先于“超过 size”判断。
 */
internal fun checkChunk(offset: Long, expected: Long, queued: Long, n: Long, window: Long, size: Long): ChunkVerdict = when {
    offset != expected -> ChunkVerdict.OFFSET_MISMATCH
    queued + n > window -> ChunkVerdict.WINDOW_EXCEEDED
    expected + n > size -> ChunkVerdict.BEYOND_SIZE
    else -> ChunkVerdict.ACCEPT
}
