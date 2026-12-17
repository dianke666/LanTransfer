@file:OptIn(ExperimentalCoroutinesApi::class)

package com.lantransfer.engine

import com.lantransfer.domain.DirRef
import com.lantransfer.domain.FsProfile
import com.lantransfer.domain.SourceRef
import com.lantransfer.domain.TaskState
import com.lantransfer.domain.TempRef
import com.lantransfer.domain.TransferTask
import com.lantransfer.engine.ports.ChunkReader
import com.lantransfer.engine.ports.CommitResult
import com.lantransfer.engine.ports.ReadResult
import com.lantransfer.engine.ports.ReceiveStorage
import com.lantransfer.engine.ports.StoreResult
import com.lantransfer.engine.ports.TaskStore
import com.lantransfer.engine.testing.FakeAppLifecycle
import com.lantransfer.engine.testing.FakeClock
import com.lantransfer.engine.testing.InMemoryDatabase
import com.lantransfer.engine.testing.InMemoryHistoryStore
import com.lantransfer.engine.testing.InMemoryNetwork
import com.lantransfer.engine.testing.InMemoryOutgoingTextCache
import com.lantransfer.engine.testing.InMemoryReceiveStorage
import com.lantransfer.engine.testing.InMemorySettingsStore
import com.lantransfer.engine.testing.InMemorySourceFiles
import com.lantransfer.engine.testing.InMemoryTaskStore
import com.lantransfer.engine.testing.RecordingNotifier
import com.lantransfer.engine.testing.SeededRng
import com.lantransfer.protocol.Bytes
import com.lantransfer.protocol.DeviceId
import com.lantransfer.protocol.ProtocolMessage
import com.lantransfer.protocol.TransferId
import kotlinx.coroutines.CancellableContinuation
import kotlinx.coroutines.CoroutineDispatcher
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.Delay
import kotlinx.coroutines.DisposableHandle
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.InternalCoroutinesApi
import kotlinx.coroutines.Runnable
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.launch
import kotlinx.coroutines.test.TestDispatcher
import kotlinx.coroutines.test.TestScope
import kotlin.coroutines.CoroutineContext
import kotlin.coroutines.EmptyCoroutineContext
import kotlin.random.Random

// 文件传输测试的公共装置。

/** 包装内存接收存储：可注入异常、统计临时文件读取次数，并在提交之前回调（在内存存储的锁之外）。 */
class HookedReceiveStorage(private val inner: ReceiveStorage) : ReceiveStorage by inner {
    /** 返回非 null 时 createTemp 抛出该异常（模拟存储端口出错，T2）。 */
    @Volatile
    var createTempError: ((Int) -> Exception?)? = null

    /** 提交之前调用（参数为临时文件引用）。 */
    @Volatile
    var beforeCommit: ((TempRef) -> Unit)? = null

    /** openRead 的调用次数（重算临时文件哈希的次数）。 */
    @Volatile
    var openReads = 0

    /** 查询名称是否被占用之前调用（写盘协程选定最终名称时，RV-D3）。 */
    @Volatile
    var beforeExists: ((String) -> Unit)? = null

    /** 非 null 时替代 exists 的结果（RV-D4）。 */
    @Volatile
    var existsOverride: ((String) -> Boolean)? = null

    /** 非 null 时 commitAs 先调用它：返回非 null 时直接作为结果，返回 null 时照常提交（RV-D4）。 */
    @Volatile
    var commitAsOverride: ((String) -> CommitResult?)? = null

    override fun exists(dir: DirRef, name: String): Boolean {
        beforeExists?.invoke(name)
        return existsOverride?.invoke(name) ?: inner.exists(dir, name)
    }

    override fun createTemp(dir: DirRef, task: TransferId, index: Int): TempRef {
        createTempError?.invoke(index)?.let { throw it }
        return inner.createTemp(dir, task, index)
    }

    override fun openRead(temp: TempRef): ReadResult<ChunkReader> {
        openReads++
        return inner.openRead(temp)
    }

    override fun commit(temp: TempRef, sanitizedName: String): CommitResult {
        beforeCommit?.invoke(temp)
        return inner.commit(temp, sanitizedName)
    }

    override fun commitAs(temp: TempRef, finalName: String): CommitResult {
        beforeCommit?.invoke(temp)
        commitAsOverride?.invoke(finalName)?.let { return it }
        return inner.commitAs(temp, finalName)
    }
}

/** 包装任务存储：可让 unfinished / addPendingCancel 抛出异常（T8）。 */
class FaultyTaskStore(private val inner: TaskStore) : TaskStore by inner {
    @Volatile
    var unfinishedError: Exception? = null

    @Volatile
    var pendingCancelError: Exception? = null

    override fun unfinished(): List<TransferTask> {
        unfinishedError?.let { throw it }
        return inner.unfinished()
    }

    override fun addPendingCancel(peer: DeviceId, id: TransferId): StoreResult {
        pendingCancelError?.let { throw it }
        return inner.addPendingCancel(peer, id)
    }
}

/**
 * 读写盘协程用的调度器：在 [base] 上运行，但可以把调度推迟若干虚拟毫秒，模拟很慢的磁盘（例如重算大文件的哈希、提交时被阻塞）。
 * 计时（delay、select 的 onTimeout）交给 [base]，仍走虚拟时间。
 */
@OptIn(InternalCoroutinesApi::class)
class LaggingDispatcher(private val base: TestDispatcher) : CoroutineDispatcher(), Delay {
    /** 之后每次调度都推迟这么多虚拟毫秒（0 表示不推迟）。 */
    @Volatile
    var lagMs = 0L

    @Volatile
    private var once = 0L

    /** 只推迟下一次调度。 */
    fun lagNext(ms: Long) {
        once = ms
    }

    override fun dispatch(context: CoroutineContext, block: Runnable) {
        val next = once
        once = 0
        val lag = if (next > 0) next else lagMs
        if (lag > 0) base.invokeOnTimeout(lag, block, context) else base.dispatch(context, block)
    }

    override fun scheduleResumeAfterDelay(timeMillis: Long, continuation: CancellableContinuation<Unit>) =
        base.scheduleResumeAfterDelay(timeMillis, continuation)

    override fun invokeOnTimeout(timeMillis: Long, block: Runnable, context: CoroutineContext): DisposableHandle =
        base.invokeOnTimeout(timeMillis, block, context)
}

/**
 * 一台带 FileTransferEngine 的测试设备；[dispatch] 为 false 时不处理收到的应用消息。
 * 分发与 EngineHost 一致：每个 Session 一个消息泵，消息全部分发之后才把该 Session 的关闭交给引擎（S3）。
 */
class XferDevice(
    val d: TestDevice,
    val clock: FakeClock,
    scope: CoroutineScope,
    seed: Long,
    profile: FsProfile = FsProfile.ANDROID,
    timings: TransferTimings = TransferTimings(),
    dispatch: Boolean = true,
    io: CoroutineContext = EmptyCoroutineContext,
) {
    val db = InMemoryDatabase { clock.wallMs() }
    val store = InMemoryTaskStore(db)
    val history = InMemoryHistoryStore(db)
    val storage = InMemoryReceiveStorage(profile, clock)
    val sources = InMemorySourceFiles()
    val cache = InMemoryOutgoingTextCache(sources)
    val notifier = RecordingNotifier()
    val settings = InMemorySettingsStore()
    val lifecycle = FakeAppLifecycle()

    /** 引擎实际使用的存储与任务存储（可注入故障）；断言仍直接读 [storage]、[store]。 */
    val hooks = HookedReceiveStorage(storage)
    val faults = FaultyTaskStore(store)
    val engine = FileTransferEngine(
        d.manager, hooks, sources, faults, d.trust, notifier, settings, lifecycle, cache, clock, SeededRng(seed), scope, profile, io = io,
        timings = timings, dispatcherReportsClose = dispatch,
    )
    val notices = ArrayList<TransferNotice>()

    /** 调试：收到的每条非数据块消息。 */
    var trace: ((String) -> Unit)? = null

    /** 分发每条消息之前调用（可挂起，模拟分发器处理得慢）。 */
    var beforeDispatch: (suspend (ProtocolMessage) -> Unit)? = null

    init {
        if (dispatch) {
            scope.launch(start = CoroutineStart.UNDISPATCHED) {
                d.manager.events.collect { e ->
                    if (e is SessionEvent.Opened) {
                        scope.launch {
                            try {
                                for (m in e.session.incoming) {
                                    beforeDispatch?.invoke(m)
                                    if (m !is com.lantransfer.protocol.FileChunk) trace?.invoke("${d.name} <- $m via ${System.identityHashCode(e.session)}")
                                    engine.onMessage(e.session, m)
                                }
                            } finally {
                                engine.onSessionClosed(e.session)
                            }
                        }
                    }
                }
            }
        }
    }

    fun view(id: TransferId): TransferTaskView? = engine.tasks.value.firstOrNull { it.id == id }

    fun task(id: TransferId): TransferTask = view(id)!!.task

    fun state(id: TransferId): TaskState? = view(id)?.task?.state

    /** 放入一个源文件，内容为种子化的随机字节。 */
    fun file(name: String, size: Int, seed: Long = name.hashCode().toLong()): SourceRef {
        val ref = SourceRef("src:${d.name}/$name")
        sources.put(ref, name, Bytes.of(Random(seed).nextBytes(size)))
        return ref
    }

    fun content(ref: SourceRef): Bytes = sources.entry(ref)!!.data

    /** 默认接收目录中已提交的文件。 */
    fun received(): Map<String, Bytes> = storage.filesIn(DirRef.Default)

    suspend fun awaitState(id: TransferId, s: TaskState) = engine.tasks.first { list -> list.any { it.id == id && it.task.state == s } }
}

/** A（发送方）与 B（接收方，监听）互相信任。[bIo] 为 B 的读写盘协程上下文。 */
class XferWorld(
    scope: TestScope,
    timings: TransferTimings = TransferTimings(),
    bDispatch: Boolean = true,
    bIo: CoroutineContext = EmptyCoroutineContext,
) {
    val clock = FakeClock(scope.testScheduler)
    val net = InMemoryNetwork()
    val a = XferDevice(TestDevice("A", 1, iface("wlan0", 192, 168, 1, 2), net, clock, scope.backgroundScope), clock, scope.backgroundScope, 1, timings = timings)
    val b = XferDevice(
        TestDevice("B", 2, iface("wlan0", 192, 168, 1, 3), net, clock, scope.backgroundScope).also { it.listen() },
        clock, scope.backgroundScope, 2, timings = timings, dispatch = bDispatch, io = bIo,
    )

    init {
        a.d.trusts(b.d)
        b.d.trusts(a.d)
    }

    /** B 对 A 开启“自动接收文件”。 */
    fun autoAccept() {
        b.d.trust.setAutoAccept(a.d.id, true)
    }

    /** 断开 A、B 之间当前的连接（RST）。 */
    fun cut() = net.connections.forEach { it.reset() }
}

fun TestScope.moveTimeTo(t: Long) {
    val dt = t - testScheduler.currentTime
    if (dt > 0) testScheduler.advanceTimeBy(dt)
    testScheduler.runCurrent()
}

fun TestScope.moveTimeBy(dt: Long) = moveTimeTo(testScheduler.currentTime + dt)
