package com.lantransfer.app

import android.app.Application
import android.content.Context
import android.content.Intent
import android.net.Uri
import android.os.Build
import com.lantransfer.app.platform.AndroidClipboard
import com.lantransfer.app.platform.AndroidFileLocator
import com.lantransfer.app.platform.AndroidNetworkMonitor
import com.lantransfer.app.platform.AndroidNotifier
import com.lantransfer.app.platform.AndroidOutgoingTextCache
import com.lantransfer.app.platform.AndroidReceiveStorage
import com.lantransfer.app.platform.AndroidTransport
import com.lantransfer.app.platform.ContentResolverSourceFiles
import com.lantransfer.app.platform.DataStoreSettingsStore
import com.lantransfer.app.platform.KeystoreIdentityStore
import com.lantransfer.app.platform.ProcessLifecycleAppLifecycle
import com.lantransfer.app.platform.SecureRandomRng
import com.lantransfer.app.storage.LanTransferDatabase
import com.lantransfer.app.storage.RoomHistoryStore
import com.lantransfer.app.storage.RoomTaskStore
import com.lantransfer.app.storage.RoomTrustStore
import com.lantransfer.domain.DirRef
import com.lantransfer.domain.FsProfile
import com.lantransfer.domain.SourceRef
import com.lantransfer.domain.TaskState
import com.lantransfer.engine.EngineHost
import com.lantransfer.engine.EnginePorts
import com.lantransfer.engine.EngineServices
import com.lantransfer.engine.StartResult
import com.lantransfer.engine.TransferTaskView
import com.lantransfer.engine.ports.SystemClock
import com.lantransfer.protocol.Bytes16
import com.lantransfer.protocol.DeviceId
import com.lantransfer.protocol.DeviceType
import com.lantransfer.protocol.SessionCloseReason
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.collectLatest
import kotlinx.coroutines.flow.distinctUntilChanged
import kotlinx.coroutines.flow.map
import kotlinx.coroutines.launch
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.atomic.AtomicReference

/**
 * Android 应用级服务容器（设计 C6.1、C4.1）：
 * 持有单一 EngineHost、Room 数据库、全部平台适配器、内存待发送文件队列，
 * 并协调前后台切换时的前台服务启停与 30 s 自动关闭网络策略（需求 21.1–21.4、21.9）。
 */
class LanTransferApp : Application() {
    val appScope = CoroutineScope(SupervisorJob() + Dispatchers.Default)

    lateinit var database: LanTransferDatabase
        private set
    lateinit var settingsStore: DataStoreSettingsStore
        private set
    lateinit var identityStore: KeystoreIdentityStore
        private set
    lateinit var trustStore: RoomTrustStore
        private set
    lateinit var historyStore: RoomHistoryStore
        private set
    lateinit var taskStore: RoomTaskStore
        private set
    lateinit var networkMonitor: AndroidNetworkMonitor
        private set
    lateinit var transport: AndroidTransport
        private set
    lateinit var receiveStorage: AndroidReceiveStorage
        private set
    lateinit var sourceFiles: ContentResolverSourceFiles
        private set
    lateinit var textCache: AndroidOutgoingTextCache
        private set
    lateinit var clipboard: AndroidClipboard
        private set
    lateinit var fileLocator: AndroidFileLocator
        private set
    lateinit var notifier: AndroidNotifier
        private set
    lateinit var lifecyclePort: ProcessLifecycleAppLifecycle
        private set
    lateinit var engineHost: EngineHost
        private set

    private val pendingFiles = ConcurrentHashMap<DeviceId, List<SourceRef>>()
    private val securityDebounce = HashMap<String, Long>()
    private val pendingShare = AtomicReference<SharedContent?>(null)

    /** 保护 [backgroundShutdownJob] 与 [serviceKey]。 */
    private val serviceLock = Any()
    private val sourceGrantLock = Any()
    private var backgroundShutdownJob: Job? = null

    /** 最近一次请求的前台服务状态（keepAlive, 有活跃传输）；null 表示未知，下次同步时一定重新请求。 */
    private var serviceKey: Pair<Boolean, Boolean>? = null

    val services: EngineServices? get() = engineHost.services.value

    override fun attachBaseContext(base: Context) {
        super.attachBaseContext(LocaleHelper.wrap(base))
    }

    override fun onCreate() {
        super.onCreate()
        database = LanTransferDatabase.create(this)
        settingsStore = DataStoreSettingsStore(this, appScope)
        identityStore = KeystoreIdentityStore(this, settingsStore, SecureRandomRng)
        trustStore = RoomTrustStore(database)
        historyStore = RoomHistoryStore(database)
        taskStore = RoomTaskStore(database, SystemClock)
        networkMonitor = AndroidNetworkMonitor(this, appScope)
        transport = AndroidTransport(this, networkMonitor)
        receiveStorage = AndroidReceiveStorage(
            context = this,
            knownDirs = { collectKnownReceiveDirs() },
            storedTemp = { tid, index -> taskStore.storedTempRef(tid, index) },
        )
        textCache = AndroidOutgoingTextCache(this)
        sourceFiles = ContentResolverSourceFiles(this, textCache)
        clipboard = AndroidClipboard(this)
        fileLocator = AndroidFileLocator(this)
        notifier = AndroidNotifier(this)
        lifecyclePort = ProcessLifecycleAppLifecycle().also { it.attach() }

        val ports = EnginePorts(
            transport = transport,
            network = networkMonitor,
            identity = identityStore,
            trust = trustStore,
            history = historyStore,
            tasks = taskStore,
            settings = settingsStore,
            storage = receiveStorage,
            sources = sourceFiles,
            textCache = textCache,
            clipboard = clipboard,
            notifier = notifier,
            lifecycle = lifecyclePort,
            clock = SystemClock,
            rng = SecureRandomRng,
        )

        engineHost = EngineHost(
            ports = ports,
            deviceType = DeviceType.ANDROID,
            profile = FsProfile.ANDROID,
            scope = appScope,
            io = Dispatchers.IO,
        )

        observeLifecycleAndService()
    }

    fun ensureNetworkingStarted() {
        appScope.launch {
            startNetworkingSafely()
            syncForegroundServiceState()
        }
    }

    suspend fun retryNetworking(): StartResult = startNetworkingSafely().also {
        syncForegroundServiceState()
    }

    /**
     * 等设置读出后启动网络。引擎处理命令出错时会把异常抛给调用方：这里不让它使应用崩溃，
     * 按“传输服务启动失败”处理（主界面显示的状态仍以 EngineHost.networking 为准，用户可重试）。
     */
    private suspend fun startNetworkingSafely(): StartResult {
        settingsStore.awaitLoaded()
        return try {
            engineHost.startNetworking()
        } catch (e: CancellationException) {
            throw e
        } catch (_: Exception) {
            StartResult.ListenFailed
        }
    }

    /** ShareActivity 交给 MainActivity 的分享内容（A4）。 */
    class SharedContent(val token: String, val peer: DeviceId, val text: String?, val uris: List<Uri>)

    /**
     * 登记一次系统分享，返回一次性令牌。令牌只通过本进程内启动 MainActivity 的 Intent 传递，
     * 其他应用直接向导出的 MainActivity 发送伪造的分享 Intent 时拿不到匹配的令牌。
     */
    fun offerShare(peer: DeviceId, text: String?, uris: List<Uri>): String {
        val token = Bytes16.of(SecureRandomRng.nextBytes(16)).toHex()
        pendingShare.set(SharedContent(token, peer, text, uris))
        return token
    }

    /** 令牌匹配时取出（并清除）登记的分享内容。 */
    fun takeShare(token: String?): SharedContent? {
        if (token == null) return null
        val cur = pendingShare.get() ?: return null
        if (cur.token != token || !pendingShare.compareAndSet(cur, null)) return null
        return cur
    }

    fun getPendingFiles(peer: DeviceId): List<SourceRef> = pendingFiles[peer].orEmpty()

    fun setPendingFiles(peer: DeviceId, files: List<SourceRef>) {
        if (files.isEmpty()) pendingFiles.remove(peer) else pendingFiles[peer] = files
    }

    fun hasActiveTransfers(): Boolean = hasActiveTransfers(services?.files?.tasks?.value.orEmpty())

    private fun hasActiveTransfers(tasks: List<TransferTaskView>): Boolean =
        tasks.any {
            it.task.state == TaskState.RUNNING ||
                it.task.state == TaskState.RESUMING ||
                it.task.state == TaskState.OFFERING ||
                it.task.state == TaskState.AWAITING_USER
        }

    fun shouldShowSecurityWarning(key: String): Boolean {
        val now = SystemClock.monotonicMs()
        synchronized(securityDebounce) {
            val prev = securityDebounce[key]
            if (prev != null && now - prev < 60_000L) return false
            securityDebounce[key] = now
            return true
        }
    }

    /** 删除会话时清除与 [peer] 有关的安全警告去抖记录（D8；键以“:<对端十六进制 ID>”结尾）。 */
    fun clearSecurityWarnings(peer: DeviceId) {
        val suffix = ":${peer.value.toHex()}"
        synchronized(securityDebounce) {
            securityDebounce.keys.removeAll { it.endsWith(suffix) }
        }
    }

    /**
     * 按“后台接收”开关与是否有活跃传输启停前台服务（A6）：
     * 只在 (keepAlive, 有活跃传输) 变化时请求，避免每次进度刷新都调用 startForegroundService。
     */
    fun syncForegroundServiceState() {
        val active = hasActiveTransfers()
        val keepAlive = settingsStore.current().backgroundReceive || active
        val key = keepAlive to active
        var blocked = false
        // 比较、记录与启停在同一把锁内完成：多个协程并发调用时，最后记录的状态就是最后执行的启停（A6）
        synchronized(serviceLock) {
            if (serviceKey == key) return
            serviceKey = key
            if (keepAlive) {
                blocked = !TransferForegroundService.start(this)
            } else {
                TransferForegroundService.stop(this)
            }
        }
        if (blocked) onForegroundServiceBlocked()
    }

    /**
     * 系统不允许启动前台服务（Android 12+ 的后台启动限制等，A11）：发通知请用户回到应用，
     * 并清除记录的状态，回到前台或状态再次变化时重新尝试。
     */
    fun onForegroundServiceBlocked() {
        synchronized(serviceLock) { serviceKey = null }
        notifier.backgroundBlocked()
    }

    /** 前台服务已成功进入前台。 */
    fun onForegroundServiceStarted() {
        notifier.clearBackgroundBlocked()
    }

    private fun observeLifecycleAndService() {
        appScope.launch {
            lifecyclePort.background.collectLatest { isBg ->
                if (!isBg) {
                    synchronized(serviceLock) {
                        backgroundShutdownJob?.cancel()
                        backgroundShutdownJob = null
                        serviceKey = null // 回到前台时重新同步一次（包括此前被系统拒绝的启动）
                    }
                    notifier.refreshEnabled()
                    startNetworkingSafely()
                    syncForegroundServiceState()
                } else {
                    syncForegroundServiceState()
                    scheduleBackgroundShutdownIfIdle()
                }
            }
        }

        appScope.launch {
            settingsStore.changes.collectLatest {
                syncForegroundServiceState()
                scheduleBackgroundShutdownIfIdle()
            }
        }

        appScope.launch {
            engineHost.services.collectLatest { svc ->
                if (svc == null) return@collectLatest
                launch(Dispatchers.IO) { releaseUnusedSourceGrants() }
                svc.files.tasks
                    .map { hasActiveTransfers(it) }
                    .distinctUntilChanged()
                    .collect { active ->
                        syncForegroundServiceState()
                        if (!active) {
                            // 在后台时最后一个传输结束，同样在 30 s 后关闭网络（A10）
                            scheduleBackgroundShutdownIfIdle()
                            launch(Dispatchers.IO) { releaseUnusedSourceGrants() }
                        }
                    }
            }
        }
    }

    /** 处于后台、未开启“后台接收”且没有活跃传输时，30 s 后关闭网络（需求 21.4、21.9）；已安排时不重复安排。 */
    private fun scheduleBackgroundShutdownIfIdle() {
        if (!isIdleInBackground()) return
        synchronized(serviceLock) {
            if (backgroundShutdownJob?.isActive == true) return
            backgroundShutdownJob = appScope.launch {
                delay(BACKGROUND_SHUTDOWN_DELAY_MS)
                if (isIdleInBackground()) {
                    engineHost.shutdownNetworking(SessionCloseReason.BACKGROUND)
                    synchronized(serviceLock) { serviceKey = false to false }
                    TransferForegroundService.stop(this@LanTransferApp)
                }
            }
        }
    }

    /**
     * 为选中的发送源持久化读权限（只有文件选择器返回的文档允许持久化；系统分享传入的临时授权会失败并被忽略，
     * 这类文件在本应用的界面关闭后可能无法再读取，续传会报告源文件不可读）。调用前须先把它们放入待发送列表。
     */
    fun persistSourceGrants(uris: List<Uri>) = synchronized(sourceGrantLock) {
        // 系统对每个应用的持久化授权数有上限（Android 11 起 512，之前 128），超出时淘汰最早的授权，
        // 其中可能有接收目录的授权：先释放不再需要的，再只在预算内持久化；超出预算的文件仍可凭临时授权立即发送
        releaseUnusedSourceGrants()
        var count = runCatching { contentResolver.persistedUriPermissions.size }.getOrDefault(Int.MAX_VALUE)
        val budget = (if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) 512 else 128) - GRANT_HEADROOM
        for (uri in uris) {
            if (count >= budget) break
            if (runCatching { contentResolver.takePersistableUriPermission(uri, Intent.FLAG_GRANT_READ_URI_PERMISSION) }.isSuccess) count++
        }
    }

    private fun isIdleInBackground(): Boolean =
        lifecyclePort.background.value && !settingsStore.current().backgroundReceive && !hasActiveTransfers()

    /**
     * 释放不再需要的持久化读权限（A8）：文件选择器选中的文件会持久化读权限以便之后续传；
     * 系统对每个应用的持久化授权数有上限，超出时淘汰最早的授权（可能是接收目录的授权），
     * 因此只保留未结束任务与待发送列表引用的只读授权；带写权限的授权（接收目录）不动。
     */
    private fun releaseUnusedSourceGrants() = synchronized(sourceGrantLock) {
        runCatching {
            // 读取未结束任务失败时不释放任何授权：宁可多留，也不能放掉仍要续传的文件的授权
            val stored = taskStore.unfinishedOrNull() ?: return@runCatching
            val keep = HashSet<String>()
            stored.forEach { t -> t.files.forEach { f -> f.sourceRef?.let { keep += it.value } } }
            services?.files?.tasks?.value.orEmpty()
                .filter { !it.task.state.isTerminal }
                .forEach { v -> v.task.files.forEach { f -> f.sourceRef?.let { keep += it.value } } }
            pendingFiles.values.forEach { list -> list.forEach { keep += it.value } }
            for (p in contentResolver.persistedUriPermissions) {
                if (p.isReadPermission && !p.isWritePermission && p.uri.toString() !in keep) {
                    runCatching { contentResolver.releasePersistableUriPermission(p.uri, Intent.FLAG_GRANT_READ_URI_PERMISSION) }
                }
            }
        }
    }

    private fun collectKnownReceiveDirs(): List<DirRef> {
        val dirs = mutableListOf(DirRef.Default, settingsStore.current().receiveDirectory)
        for (t in taskStore.unfinished()) {
            t.receiveDir?.let { dirs += it }
        }
        return dirs
    }

    private companion object {
        /** 持久化授权预算留出的余量（接收目录等其他授权）。 */
        const val GRANT_HEADROOM = 32

        const val BACKGROUND_SHUTDOWN_DELAY_MS = 30_000L
    }
}
