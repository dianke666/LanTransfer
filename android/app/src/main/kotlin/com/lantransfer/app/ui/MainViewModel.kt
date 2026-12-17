package com.lantransfer.app.ui

import android.app.Application
import android.content.ContentResolver
import android.net.Uri
import android.provider.DocumentsContract
import androidx.lifecycle.AndroidViewModel
import androidx.lifecycle.SavedStateHandle
import androidx.lifecycle.viewModelScope
import com.lantransfer.app.LanTransferApp
import com.lantransfer.app.platform.ThemeMode
import com.lantransfer.app.ui.screens.Routes
import com.lantransfer.app.ui.text.UiText
import com.lantransfer.app.ui.text.UiTextMapper
import com.lantransfer.domain.DirRef
import com.lantransfer.domain.Direction
import com.lantransfer.domain.DisplayNameRules
import com.lantransfer.domain.FileNameSanitizer
import com.lantransfer.domain.FileState
import com.lantransfer.domain.InterruptInfo
import com.lantransfer.domain.NameCheck
import com.lantransfer.domain.PairingResult
import com.lantransfer.domain.SizeFormatter
import com.lantransfer.domain.SourceRef
import com.lantransfer.domain.StoredFileRef
import com.lantransfer.domain.TaskState
import com.lantransfer.domain.TextKey
import com.lantransfer.domain.TextRules
import com.lantransfer.domain.TrustedDevice
import com.lantransfer.engine.DiscoveryStatus
import com.lantransfer.engine.OpenFailure
import com.lantransfer.engine.PairingNotice
import com.lantransfer.engine.PairingOutcome
import com.lantransfer.engine.PairingUiState
import com.lantransfer.engine.ResumeResult
import com.lantransfer.engine.SendCheck
import com.lantransfer.engine.SendOfferResult
import com.lantransfer.engine.StartResult
import com.lantransfer.engine.Target
import com.lantransfer.engine.TextItem
import com.lantransfer.engine.TextNotice
import com.lantransfer.engine.TransferNotice
import com.lantransfer.engine.TransferTaskView
import com.lantransfer.engine.ports.ClipRead
import com.lantransfer.engine.ports.ClipWrite
import com.lantransfer.engine.ports.HistoryRecord
import com.lantransfer.engine.ports.IdentityLoad
import com.lantransfer.engine.ports.ListResult
import com.lantransfer.engine.ports.LocateResult
import com.lantransfer.engine.ports.RecordId
import com.lantransfer.engine.ports.StoreResult
import com.lantransfer.engine.ports.WriteResult
import com.lantransfer.protocol.Bytes16
import com.lantransfer.protocol.DeviceId
import com.lantransfer.protocol.DeviceType
import com.lantransfer.protocol.TransferId
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.delay
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.MutableSharedFlow
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.SharedFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asSharedFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.collectLatest
import kotlinx.coroutines.flow.combine
import kotlinx.coroutines.flow.distinctUntilChanged
import kotlinx.coroutines.flow.map
import kotlinx.coroutines.flow.receiveAsFlow
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import java.io.File
import java.util.concurrent.atomic.AtomicInteger

data class DeviceUiItem(
    val deviceId: DeviceId,
    val displayName: String,
    val deviceType: DeviceType,
    val addressText: String,
    val isTrusted: Boolean,
    val isConnected: Boolean,
    val isOnline: Boolean,
)

/** 通过系统分享传入、待填入会话输入框的文字（需求 14.3：只填入，不自动发送）。 */
data class ShareDraft(val peerId: DeviceId, val text: String)

data class PendingFileUi(
    val ref: SourceRef,
    val name: String,
    val sizeText: String,
)

enum class HistoryFilter { ALL, TEXT, FILE }

data class HistoryUiItem(
    val isText: Boolean,
    val seq: Long,
    val textRecordId: RecordId?,
    val textKey: TextKey?,
    val transferId: TransferId?,
    val fileIndex: Int,
    val timeText: String,
    val peerName: String,
    val direction: Direction,
    val statusText: String,
    val titleText: String,
    val fullText: String?,
    val fullPath: String?,
    val storedRef: StoredFileRef?,
    val mime: String,
    val isCompletedReceived: Boolean,
    val isInterrupted: Boolean,
    val isUnfinished: Boolean,
    /** 任务处于等待接收方响应、传输中或正在续传时不显示删除（20.9，AU-D22）；文字记录总可删除。 */
    val canDelete: Boolean = true,
    /** 文字较长、[fullText] 只是正文前缀时为完整正文的字节数（RV-M4）：复制时再读出完整原文，搜索时再查完整正文。 */
    val textTruncatedFrom: Long? = null,
) {
    val textTruncated: Boolean get() = textTruncatedFrom != null
}

/**
 * 文件记录能否删除（20.9，AU-D22）：所属任务等待接收方响应、传输中或正在续传时不能删除，用户须先取消或拒绝；
 * 离开这些状态后，传输记录随任务状态变化重新加载，删除按钮在 1 s 内出现。与 Windows 的 HistoryViewModel 一致。
 */
internal fun canDeleteFileRecord(state: TaskState): Boolean =
    state != TaskState.OFFERING && state != TaskState.AWAITING_USER && state != TaskState.RUNNING && state != TaskState.RESUMING

sealed interface AppAlert {
    data class Security(val title: String, val message: String) : AppAlert

    data class VersionIncompatible(val local: String, val remote: String) : AppAlert

    data class PeerUnpaired(val peerId: DeviceId?) : AppAlert

    data class SendTextAsFile(val peerId: DeviceId, val text: String) : AppAlert

    data class ReplaceSurrogate(val peerId: DeviceId, val text: String) : AppAlert

    data class ConfirmDeleteFile(val item: HistoryUiItem) : AppAlert

    data class ConfirmClearHistory(val unfinishedCount: Int) : AppAlert

    data class ConfirmUnpair(val device: TrustedDevice) : AppAlert

    data class ConfirmDeleteConversation(val peerId: DeviceId, val peerName: String) : AppAlert

    data class LocateFallback(val result: LocateResult, val file: StoredFileRef?, val dir: DirRef?, val pathHint: String) : AppAlert

    data object BackgroundGuide : AppAlert
}

data class MainUiState(
    val localDeviceName: String = "",
    val localEndpoints: List<String> = emptyList(),
    val listenPort: Int? = null,
    val hasNetwork: Boolean = true,
    val discoveryUnavailable: Boolean = false,
    val listenFailed: Boolean = false,
    val identityReset: Boolean = false,
    val identitySaveFailed: Boolean = false,
    val notificationsOff: Boolean = false,
    val historyStoreFailed: Boolean = false,
    val devices: List<DeviceUiItem> = emptyList(),
    val trustedDevices: List<TrustedDevice> = emptyList(),
    val unfinishedCount: Int = 0,
    val pairingUi: PairingUiState = PairingUiState.Idle,
    val incomingOffers: List<TransferTaskView> = emptyList(),
    val themeMode: ThemeMode = ThemeMode.SYSTEM,
    val autoCopy: Boolean = false,
    val backgroundReceive: Boolean = false,
    val receiveDirDisplay: String = "",
    val historyItems: List<HistoryUiItem> = emptyList(),
    val historyFilter: HistoryFilter = HistoryFilter.ALL,
    val historyQuery: String = "",
    val activePeerId: DeviceId? = null,
    val activePeerName: String = "",
    val activePeerType: DeviceType = DeviceType.ANDROID,
    val activePeerAddress: String = "",
    val activePeerConnected: Boolean = false,
    val activeMessages: List<TextItem> = emptyList(),
    val activeTasks: List<TransferTaskView> = emptyList(),
    val pendingFiles: List<PendingFileUi> = emptyList(),
    val shareDraft: ShareDraft? = null,
    val activeAlert: AppAlert? = null,
)

/** 历史记录缓存项：检索用的小写文本在载入时计算一次，筛选时不再逐项转换。 */
private class HistoryEntry(val item: HistoryUiItem) {
    val searchKeys: List<String> =
        listOfNotNull(item.peerName, item.titleText, item.fullText, item.fullPath).map { it.lowercase() }
}

/** 影响传输记录显示的任务结构（任务增删、任务状态与中断原因、各文件状态）；仅进度变化时保持不变。 */
private data class TaskStructureKey(
    val id: TransferId,
    val state: TaskState,
    val interrupt: InterruptInfo?,
    val fileStates: List<FileState>,
)

class MainViewModel(
    application: Application,
    private val savedState: SavedStateHandle,
) : AndroidViewModel(application) {
    val app: LanTransferApp = application as LanTransferApp
    private val ctx get() = app.applicationContext

    private val _state = MutableStateFlow(
        MainUiState(
            localDeviceName = app.identityStore.displayName(),
            themeMode = app.settingsStore.theme.value,
            autoCopy = app.settingsStore.current().autoCopy,
            backgroundReceive = app.settingsStore.current().backgroundReceive,
            receiveDirDisplay = app.receiveStorage.formatDirDisplay(app.settingsStore.current().receiveDirectory),
        ),
    )
    val state: StateFlow<MainUiState> = _state.asStateFlow()

    private val _toasts = MutableSharedFlow<String>(extraBufferCapacity = 32)
    val toasts: SharedFlow<String> = _toasts.asSharedFlow()

    // 导航事件用 Channel：界面尚未开始收集时（例如 onCreate 中处理通知 Intent）事件也不会丢失（A13）
    private val _openConversationEvents = Channel<DeviceId>(Channel.BUFFERED)
    val openConversationEvents: Flow<DeviceId> = _openConversationEvents.receiveAsFlow()

    private val _tabEvents = Channel<String>(Channel.BUFFERED)

    /** 切换到底部导航的某个标签页（取值为 Routes.HISTORY 等）。 */
    val tabEvents: Flow<String> = _tabEvents.receiveAsFlow()

    private val _storagePermissionRequests = Channel<Unit>(Channel.CONFLATED)

    /** 需要请求 WRITE_EXTERNAL_STORAGE（API 26–28 接收到默认下载目录，A2）。 */
    val storagePermissionRequests: Flow<Unit> = _storagePermissionRequests.receiveAsFlow()

    /** 等待存储权限结果后再接受的文件请求。 */
    @Volatile
    private var acceptAfterPermission: TransferId? = null

    private var activeMessagesJob: Job? = null

    /** 传输记录重新读取请求：未处理的请求合并（A7）；载入结果缓存在 [historyCache]，由 observeHistory 在后台筛选。 */
    private val historyReloads = Channel<Unit>(Channel.CONFLATED)
    private val historyCache = MutableStateFlow<List<HistoryEntry>>(emptyList())

    // 设置写入串行执行在 IO 线程：DataStore edit 为阻塞调用，且按调用顺序逐个执行，后一次修改不会被前一次覆盖
    private val settingsIo = Dispatchers.IO.limitedParallelism(1)

    /** 当前会话对端的已保存任务重新读取请求（D6：引擎移出任务后防抖重读）。 */
    private val storedTaskReloads = Channel<DeviceId>(Channel.CONFLATED)
    private val storedTasksGeneration = AtomicInteger(0)

    /** 上一次任务快照中当前会话对端的任务 ID（只在主线程的任务收集协程中读写）。 */
    private var lastLivePeer: DeviceId? = null
    private var lastLiveIds: Set<TransferId> = emptySet()

    /** 当前会话对端在 TaskStore 中的任务（含上次运行已结束的），与引擎内存中的任务合并后显示。 */
    private class StoredTasks(val peer: DeviceId, val views: List<TransferTaskView>)

    @Volatile
    private var storedTasks: StoredTasks? = null

    init {
        app.ensureNetworkingStarted()
        observeHistory()
        viewModelScope.launch {
            for (peer in storedTaskReloads) {
                delay(STORED_RELOAD_DEBOUNCE_MS) // 期间的重复请求被合并
                loadStoredTasks(peer)
            }
        }
        observeBaseStreams()
        observeEngineServices()
        reloadHistory()
        // 进程被回收后恢复：导航栈仍停在会话页，重新打开上次的会话（A14）
        savedState.get<String>(KEY_ACTIVE_PEER)?.let { hex ->
            runCatching { DeviceId(Bytes16.ofHex(hex)) }.getOrNull()?.let { openConversation(it, navigate = false) }
        }
        viewModelScope.launch {
            app.settingsStore.awaitLoaded()
            if (app.receiveStorage.needsLegacyWritePermission(app.settingsStore.current().receiveDirectory)) {
                _storagePermissionRequests.trySend(Unit)
            }
        }
    }

    fun showToast(msg: String) {
        if (msg.isNotEmpty()) _toasts.tryEmit(msg)
    }

    fun dismissAlert() {
        _state.update { it.copy(activeAlert = null) }
    }

    fun showBackgroundGuide() {
        _state.update { it.copy(activeAlert = AppAlert.BackgroundGuide) }
    }

    fun retryNetworking() {
        // 启动网络涉及 Keystore、文件读写、端口绑定与 Room 查询，不能在主线程执行
        viewModelScope.launch(Dispatchers.IO) {
            app.retryNetworking()
        }
    }

    fun selectDevice(item: DeviceUiItem) {
        if (item.isTrusted) {
            openConversation(item.deviceId)
            return
        }
        val svc = app.services ?: run {
            showToast(UiText.bannerListenFailed(ctx))
            return
        }
        viewModelScope.launch {
            when (val outcome = svc.pairing.pair(Target.Device(item.deviceId))) {
                is PairingOutcome.AlreadyTrusted -> openConversation(outcome.session.peer.deviceId)
                is PairingOutcome.Done -> {
                    val f = outcome.failure
                    if (outcome.result == PairingResult.SUCCESS) {
                        openConversation(item.deviceId)
                    } else if (outcome.result == PairingResult.CONNECT_FAILED && f != null) {
                        handleOpenFailure(f, item.deviceId)
                    }
                }
                PairingOutcome.Busy -> showToast(UiText.toastPairBusy(ctx))
                is PairingOutcome.InvalidQr -> showToast(UiText.errorQrUnrecognized(ctx))
            }
        }
    }

    /**
     * 打开与 [peerId] 的会话。可信设备信息从 Room 读取，在 IO 线程完成后补全（A5）；
     * 服务尚未就绪时（冷启动、进程恢复）在服务就绪后再订阅会话消息。
     */
    fun openConversation(peerId: DeviceId, navigate: Boolean = true) {
        val disc = app.services?.discovery?.devices?.value?.firstOrNull { it.deviceId == peerId }
        val discAddr = disc?.let { "${it.ip}:${it.announcement.port}" }
        val connected = app.services?.sessions?.sessions?.value?.containsKey(peerId) == true
        savedState[KEY_ACTIVE_PEER] = peerId.value.toHex()
        // 先用内存中的可信设备列表立即显示会话标题，随后在 IO 线程查询 Room 补全
        val cachedTrusted = _state.value.trustedDevices.firstOrNull { it.deviceId == peerId }
        val cachedAddr = cachedTrusted?.lastAddress?.let { ip -> cachedTrusted.lastPort?.let { "$ip:$it" } ?: ip.toString() }

        _state.update {
            val same = it.activePeerId == peerId
            it.copy(
                activePeerId = peerId,
                activePeerName = cachedTrusted?.displayName ?: disc?.announcement?.displayName ?: it.activePeerName.takeIf { same }
                    ?: peerId.value.toHex().take(8),
                activePeerType = cachedTrusted?.deviceType ?: disc?.announcement?.deviceType ?: it.activePeerType.takeIf { same }
                    ?: DeviceType.ANDROID,
                activePeerAddress = discAddr ?: cachedAddr ?: it.activePeerAddress.takeIf { same } ?: "",
                activePeerConnected = connected,
                activeMessages = if (same) it.activeMessages else emptyList(),
                activeTasks = peerTasks(peerId, app.services?.files?.tasks?.value.orEmpty()),
            )
        }
        viewModelScope.launch(Dispatchers.IO) {
            val trusted = app.trustStore.get(peerId) ?: return@launch
            val trustedAddr = trusted.lastAddress?.let { ip -> trusted.lastPort?.let { "$ip:$it" } ?: ip.toString() }
            _state.update { st ->
                if (st.activePeerId != peerId) {
                    st
                } else {
                    st.copy(
                        activePeerName = trusted.displayName,
                        activePeerType = trusted.deviceType,
                        activePeerAddress = discAddr ?: trustedAddr ?: st.activePeerAddress,
                    )
                }
            }
        }
        refreshPendingFiles(peerId)
        requestStoredTasks(peerId)

        activeMessagesJob?.cancel()
        activeMessagesJob = viewModelScope.launch {
            app.engineHost.services.collectLatest { svc ->
                if (svc == null) {
                    _state.update { st -> if (st.activePeerId == peerId) st.copy(activeMessages = emptyList()) else st }
                    return@collectLatest
                }
                svc.text.conversation(peerId).collect { items ->
                    _state.update { st ->
                        if (st.activePeerId == peerId) st.copy(activeMessages = items) else st
                    }
                }
            }
        }
        if (navigate) _openConversationEvents.trySend(peerId)
    }

    /** 系统分享的文字填入 [peerId] 会话的输入框（不发送，需求 14.3、A4）。 */
    fun setShareDraft(peerId: DeviceId, text: String) {
        _state.update { it.copy(shareDraft = ShareDraft(peerId, text)) }
    }

    fun consumeShareDraft() {
        _state.update { it.copy(shareDraft = null) }
    }

    /** 通知栏“查看记录”等入口：切换到传输记录页。 */
    fun openHistoryTab() {
        reloadHistory()
        _tabEvents.trySend(Routes.HISTORY)
    }

    fun sendText(peerId: DeviceId, text: String, onCleared: () -> Unit) {
        val svc = app.services ?: return
        viewModelScope.launch {
            when (guarded { svc.text.send(peerId, text) }) {
                is SendCheck.Sent -> onCleared()
                SendCheck.Empty, null -> Unit
                SendCheck.HasUnpairedSurrogate -> _state.update { it.copy(activeAlert = AppAlert.ReplaceSurrogate(peerId, text)) }
                is SendCheck.TooLong -> _state.update { it.copy(activeAlert = AppAlert.SendTextAsFile(peerId, text)) }
            }
        }
    }

    /**
     * 执行一次引擎调用；遇到意外异常（取消除外）时不让应用崩溃，提示通用错误并返回 null。
     * 引擎的服务协程处理命令出错时会把异常抛给调用方，而不是让调用方一直等待。
     */
    private suspend fun <T> guarded(block: suspend () -> T): T? = try {
        block()
    } catch (e: CancellationException) {
        throw e
    } catch (_: Exception) {
        showToast(UiText.toastSendUnexpectedError(ctx))
        null
    }

    fun confirmReplaceSurrogateAndSend(peerId: DeviceId, text: String) {
        dismissAlert()
        val replaced = TextRules.replaceUnpaired(text)
        sendText(peerId, replaced) {}
    }

    fun confirmSendTextAsFile(peerId: DeviceId, text: String) {
        dismissAlert()
        val svc = app.services ?: return
        viewModelScope.launch(Dispatchers.IO) {
            when (val wr = guarded { svc.text.writeTextFile(text) }) {
                is WriteResult.Ok -> {
                    when (val sr = guarded { svc.files.send(peerId, listOf(wr.value)) }) {
                        is SendOfferResult.ConnectFailed -> handleOpenFailure(sr.failure, peerId, forSendFile = true)
                        is SendOfferResult.Unreadable -> showToast(UiText.errorFileSizeUnknown(ctx))
                        else -> Unit
                    }
                }
                is WriteResult.Failed -> showToast(wr.detail)
                null -> Unit
            }
        }
    }

    fun retryText(peerId: DeviceId, item: TextItem) {
        if (peerId == item.key.peer) {
            app.services?.text?.retry(item.key.messageId)
        }
    }

    /** 复制传输记录中的文字（13.1）：记录页只读了正文前缀时（RV-M4），先从存储读出完整原文。 */
    fun copyHistoryText(item: HistoryUiItem) {
        val text = item.fullText ?: return
        if (!item.textTruncated) {
            copyText(text)
            return
        }
        viewModelScope.launch {
            val full = withContext(Dispatchers.IO) {
                (app.historyStore.loadTexts(listOf(item.seq)) as? ListResult.Ok)?.items?.firstOrNull()?.textUtf8?.toByteArray()?.decodeToString()
            }
            if (full == null) {
                _state.update { it.copy(historyStoreFailed = true) }
                showToast(UiText.toastClipboardFailed(ctx))
            } else {
                copyText(full)
            }
        }
    }

    fun copyText(text: String) {
        viewModelScope.launch {
            val res = app.clipboard.writeText(text)
            val msg = when {
                res is ClipWrite.Ok && text.contains('\u0000') -> UiText.toastCopiedWithNul(ctx)
                res is ClipWrite.Ok -> UiText.toastCopied(ctx)
                else -> UiText.toastClipboardFailed(ctx)
            }
            showToast(msg)
        }
    }

    fun readClipboard(onText: (String) -> Unit) {
        viewModelScope.launch {
            when (val r = app.clipboard.readText()) {
                is ClipRead.Text -> onText(r.text)
                ClipRead.NoText -> showToast(UiText.toastClipboardEmpty(ctx))
                ClipRead.Failed -> showToast(UiText.toastClipboardFailed(ctx))
            }
        }
    }

    fun sendClipboardNow(peerId: DeviceId) {
        viewModelScope.launch {
            when (val r = app.clipboard.readText()) {
                is ClipRead.Text -> sendText(peerId, r.text) {}
                ClipRead.NoText -> showToast(UiText.toastClipboardEmpty(ctx))
                ClipRead.Failed -> showToast(UiText.toastClipboardFailed(ctx))
            }
        }
    }

    /** 外部选取或系统分享得到的 URI 入口（文件选择器、ShareActivity）。 */
    fun addPickedUris(peerId: DeviceId, uris: List<Uri>) {
        if (uris.isEmpty()) return
        viewModelScope.launch(Dispatchers.IO) {
            // getType 是跨进程调用，数百个 URI 时会卡住主线程：在 IO 线程解析
            val accepted = uris.filter { isExternalSourceUri(it) }
            if (accepted.isEmpty()) return@launch
            val files = accepted.filter { uri ->
                runCatching { ctx.contentResolver.getType(uri) }.getOrNull() != DocumentsContract.Document.MIME_TYPE_DIR
            }
            if (files.size != accepted.size) showToast(UiText.errorFoldersNotSupported(ctx))
            // 能持久化授权的直接引用；系统分享传入的临时授权在限额内复制为私有副本，离开应用后仍可发送和续传（A8）
            val res = app.addPendingSources(peerId, files)
            if (res.tooMany) {
                showToast(UiText.errorTooManyFiles(ctx))
                return@launch
            }
            if (res.temporaryCount > 0) showToast(UiText.toastShareTemporaryAccess(ctx, res.temporaryCount))
            refreshPendingFiles(peerId)
        }
    }

    /**
     * 只接受其他应用提供的 content:// URI。file:// 与本应用 FileProvider 的 URI 会以本应用权限读取，
     * 恶意应用可借此让用户把本应用私有数据（数据库等）发给对端，因此丢弃。
     * 比较 host 而非 authority，避免 `content://0@<本应用 authority>/…` 这类带用户前缀的写法绕过。
     */
    private fun isExternalSourceUri(uri: Uri): Boolean =
        uri.scheme == ContentResolver.SCHEME_CONTENT &&
            !uri.host.equals("${ctx.packageName}.fileprovider", ignoreCase = true)

    fun removePendingFile(peerId: DeviceId, ref: SourceRef) {
        val next = app.getPendingFiles(peerId).filterNot { it == ref }
        app.setPendingFiles(peerId, next)
        refreshPendingFiles(peerId)
        releaseUnusedSharedCopies()
    }

    fun clearPendingFiles(peerId: DeviceId) {
        app.setPendingFiles(peerId, emptyList())
        refreshPendingFiles(peerId)
        releaseUnusedSharedCopies()
    }

    /** 移出待发送列表的分享文件副本不再需要：在后台删除（可能要等正在进行的复制结束）。 */
    private fun releaseUnusedSharedCopies() {
        viewModelScope.launch(Dispatchers.IO) { app.releaseUnusedSharedCopies() }
    }

    fun sendPendingFiles(peerId: DeviceId) {
        val files = app.getPendingFiles(peerId)
        val svc = app.services ?: return
        if (files.isEmpty()) return
        // 同一对端已有一次发送在进行（正在建立连接）时忽略再次点击，避免同一批文件发出两次（AU-D10）
        if (!app.beginSend(peerId, files)) return
        viewModelScope.launch(Dispatchers.IO) {
            var sent = false
            val res = try {
                guarded { svc.files.send(peerId, files) }.also { sent = it is SendOfferResult.Sent }
            } finally {
                // 只移除这次发出的文件；发送期间新加入的保留
                app.finishSend(peerId, sent)
            }
            when (res) {
                is SendOfferResult.Sent -> refreshPendingFiles(peerId)
                is SendOfferResult.Unreadable -> showToast(UiText.errorFileSizeUnknown(ctx))
                SendOfferResult.TooMany -> showToast(UiText.errorTooManyFiles(ctx))
                is SendOfferResult.ConnectFailed -> handleOpenFailure(res.failure, peerId, forSendFile = true)
                SendOfferResult.Empty, null -> Unit
            }
        }
    }

    fun acceptOffer(id: TransferId) {
        if (app.receiveStorage.needsLegacyWritePermission(app.settingsStore.current().receiveDirectory)) {
            acceptAfterPermission = id
            _storagePermissionRequests.trySend(Unit)
            return
        }
        app.services?.files?.accept(id)
    }

    /** 存储权限请求的结果（A2）：同意后接受排队的文件请求；拒绝时提示接收目录不可用。 */
    fun onStoragePermissionResult(granted: Boolean) {
        val pending = acceptAfterPermission
        acceptAfterPermission = null
        if (granted) {
            pending?.let { app.services?.files?.accept(it) }
        } else {
            showToast(UiText.errorReceiveDirInaccessible(ctx))
        }
    }

    fun rejectOffer(id: TransferId) {
        app.services?.files?.reject(id)
    }

    fun cancelTransfer(id: TransferId) {
        app.services?.files?.cancel(id)
    }

    fun resumeTransfer(id: TransferId, peerId: DeviceId) {
        val svc = app.services ?: return
        viewModelScope.launch(Dispatchers.IO) {
            when (val r = guarded { svc.files.resume(id) }) {
                is ResumeResult.ConnectFailed -> handleOpenFailure(r.failure, peerId, forResume = true)
                else -> Unit
            }
        }
    }

    fun pairByManual(ipInput: String, portInput: String, onResult: (String?) -> Unit) {
        val ip = com.lantransfer.domain.AddressRules.parseIpv4(ipInput)
        if (ip == null) {
            onResult(UiText.errorIpInvalid(ctx))
            return
        }
        val port = when (val pp = com.lantransfer.domain.AddressRules.parsePort(portInput)) {
            is com.lantransfer.domain.PortParse.Default -> pp.port
            is com.lantransfer.domain.PortParse.Ok -> pp.port
            com.lantransfer.domain.PortParse.Invalid -> {
                onResult(UiText.errorPortInvalid(ctx))
                return
            }
        }
        val svc = app.services ?: run {
            onResult(UiText.bannerListenFailed(ctx))
            return
        }
        viewModelScope.launch {
            when (val outcome = svc.pairing.pair(Target.Address(ip, port))) {
                is PairingOutcome.AlreadyTrusted -> {
                    onResult(null)
                    openConversation(outcome.session.peer.deviceId)
                }
                is PairingOutcome.Done -> {
                    val f = outcome.failure
                    if (outcome.result == PairingResult.SUCCESS) {
                        onResult(null)
                    } else if (outcome.result == PairingResult.CONNECT_FAILED && f != null) {
                        if (f is OpenFailure.KeyMismatch || f is OpenFailure.PeerKeyMismatch || f is OpenFailure.HandshakeAuthFailed || f is OpenFailure.VersionIncompatible) {
                            handleOpenFailure(f, null)
                            onResult(null)
                        } else {
                            onResult(UiTextMapper.openFailureMessage(ctx, f))
                        }
                    } else {
                        onResult(UiTextMapper.pairingResultMessage(ctx, outcome.result, null, f))
                    }
                }
                PairingOutcome.Busy -> onResult(UiText.toastPairBusy(ctx))
                is PairingOutcome.InvalidQr -> onResult(UiText.errorQrUnrecognized(ctx))
            }
        }
    }

    fun pairByQrText(qrText: String, onDone: (Boolean, String?) -> Unit) {
        val svc = app.services ?: run {
            onDone(false, UiText.bannerListenFailed(ctx))
            return
        }
        viewModelScope.launch {
            when (val outcome = svc.pairing.pairByQr(qrText)) {
                is PairingOutcome.AlreadyTrusted -> {
                    onDone(true, null)
                    openConversation(outcome.session.peer.deviceId)
                }
                is PairingOutcome.Done -> {
                    val f = outcome.failure
                    if (outcome.result == PairingResult.SUCCESS) {
                        onDone(true, null)
                    } else {
                        if (f != null) handleOpenFailure(f, null)
                        onDone(false, UiTextMapper.pairingResultMessage(ctx, outcome.result, null, f))
                    }
                }
                PairingOutcome.Busy -> onDone(false, UiText.toastPairBusy(ctx))
                is PairingOutcome.InvalidQr -> onDone(false, UiText.errorQrUnrecognized(ctx))
            }
        }
    }

    fun respondPairing(id: com.lantransfer.engine.RequestId, accept: Boolean) {
        app.services?.pairing?.respond(id, accept)
    }

    fun cancelPairing() {
        app.services?.pairing?.cancel()
    }

    fun setThemeMode(mode: ThemeMode) {
        _state.update { it.copy(themeMode = mode) }
        viewModelScope.launch(settingsIo) {
            if (app.settingsStore.setTheme(mode) is StoreResult.Failed) {
                _state.update { it.copy(themeMode = app.settingsStore.theme.value) }
                showToast(UiText.toastSettingsSaveFailed(ctx))
            }
        }
    }

    fun toggleQuickTheme() {
        val next = if (_state.value.themeMode == ThemeMode.DARK) ThemeMode.LIGHT else ThemeMode.DARK
        setThemeMode(next)
    }

    fun setAutoCopy(on: Boolean) {
        updateSettings { it.copy(autoCopy = on) }
    }

    fun setBackgroundReceive(on: Boolean) {
        updateSettings { it.copy(backgroundReceive = on) }
        if (on && !app.settingsStore.backgroundGuideShown.value) {
            app.settingsStore.markBackgroundGuideShown()
            showBackgroundGuide()
        }
    }

    /** 在 IO 线程按调用顺序写入设置（DataStore 写入会阻塞调用线程，A16）；失败时提示，开关状态由 settingsStore.changes 回传。 */
    private fun updateSettings(transform: (com.lantransfer.domain.Settings) -> com.lantransfer.domain.Settings) {
        viewModelScope.launch(settingsIo) {
            if (app.settingsStore.update(transform) is StoreResult.Failed) {
                showToast(UiText.toastSettingsSaveFailed(ctx))
            }
        }
    }

    /** 校验名称并在后台保存；返回校验错误（同步），保存结果通过提示告知。 */
    fun saveDeviceName(input: String): String? = when (val check = DisplayNameRules.validateUserInput(input)) {
        is NameCheck.Ok -> {
            viewModelScope.launch(settingsIo) {
                if (app.identityStore.setDisplayName(check.cleaned) is StoreResult.Ok) {
                    _state.update { it.copy(localDeviceName = check.cleaned) }
                    showToast(if (check.removedAny) UiText.toastNameCharsRemoved(ctx) else UiText.toastNameSaved(ctx))
                } else {
                    showToast(UiText.toastSettingsSaveFailed(ctx))
                }
            }
            null
        }
        else -> UiText.errorNameInvalid(ctx)
    }

    /**
     * 选择 SAF 目录作为接收目录：持久化读写授权并探写（跨进程调用，在 IO 线程执行，A16），
     * [onResult] 在主线程收到错误文字（成功时为 null）。
     */
    fun setReceiveTreeUri(uri: Uri, onResult: (String?) -> Unit) {
        viewModelScope.launch {
            val error = withContext(settingsIo) {
                runCatching {
                    val flags = android.content.Intent.FLAG_GRANT_READ_URI_PERMISSION or android.content.Intent.FLAG_GRANT_WRITE_URI_PERMISSION
                    ctx.contentResolver.takePersistableUriPermission(uri, flags)
                }
                val candidate = DirRef.Tree(uri.toString())
                when {
                    !app.receiveStorage.isWritable(candidate) -> UiText.errorDirNotWritable(ctx)
                    app.settingsStore.update { it.copy(receiveDirectory = candidate) } is StoreResult.Failed -> UiText.toastSettingsSaveFailed(ctx)
                    else -> {
                        _state.update { it.copy(receiveDirDisplay = app.receiveStorage.formatDirDisplay(candidate)) }
                        null
                    }
                }
            }
            onResult(error)
        }
    }

    // 打开文件/目录前要跨进程检查文件是否存在（openAssetFileDescriptor），放到 IO 线程（A16）
    fun openReceiveDirectory() {
        val dir = app.settingsStore.current().receiveDirectory
        viewModelScope.launch(Dispatchers.IO) {
            val res = app.fileLocator.openDirectory(dir)
            handleLocateResult(res, null, dir, app.receiveStorage.formatDirDisplay(dir))
        }
    }

    fun openStoredFile(file: StoredFileRef, mime: String, pathHint: String) {
        viewModelScope.launch(Dispatchers.IO) {
            val res = app.fileLocator.openFile(file, mime)
            handleLocateResult(res, file, null, pathHint)
        }
    }

    /**
     * 文件完成通知上的“打开文件”“打开所在位置”（21.7，AU-D15）：从本机记录中按任务 ID 与文件序号取出文件；
     * 记录已删除或文件不在时转到传输记录页。
     */
    fun openNotifiedFile(tid: TransferId, index: Int, reveal: Boolean) {
        viewModelScope.launch(Dispatchers.IO) {
            val f = app.taskStore.get(tid)?.files?.firstOrNull { it.index == index }
            val ref = f?.storedRef
            if (f == null || ref == null) {
                withContext(Dispatchers.Main) { openHistoryTab() }
                return@launch
            }
            val hint = f.fullPath ?: f.finalName ?: f.originalName
            val res = if (reveal) app.fileLocator.revealInFolder(ref) else app.fileLocator.openFile(ref, f.mime)
            handleLocateResult(res, ref, null, hint)
        }
    }

    fun revealStoredFile(file: StoredFileRef, pathHint: String) {
        viewModelScope.launch(Dispatchers.IO) {
            val res = app.fileLocator.revealInFolder(file)
            handleLocateResult(res, file, null, pathHint)
        }
    }

    fun setAutoAccept(peerId: DeviceId, on: Boolean) {
        viewModelScope.launch(Dispatchers.IO) {
            app.trustStore.setAutoAccept(peerId, on)
        }
    }

    fun requestUnpair(device: TrustedDevice) {
        _state.update { it.copy(activeAlert = AppAlert.ConfirmUnpair(device)) }
    }

    fun confirmUnpair(device: TrustedDevice) {
        dismissAlert()
        viewModelScope.launch(Dispatchers.IO) {
            val svc = app.services
            val r = if (svc != null) guarded { svc.pairing.unpair(device.deviceId) } else app.trustStore.delete(device.deviceId)
            // 信任记录未能删除（写库失败）：显示存储失败横幅（R3）；guarded 已对异常提示
            if (r is StoreResult.Failed) _state.update { it.copy(historyStoreFailed = true) }
        }
    }

    // 筛选由 observeHistory 根据状态变化在后台线程重新计算
    fun setHistoryFilter(filter: HistoryFilter) {
        _state.update { it.copy(historyFilter = filter) }
    }

    fun setHistoryQuery(query: String) {
        _state.update { it.copy(historyQuery = query) }
    }

    /** 请求重新读取传输记录；连续的请求合并，同一时间至多一次读取（A7）。 */
    fun reloadHistory() {
        historyReloads.trySend(Unit)
    }

    private fun observeHistory() {
        // 单一协程处理重载请求：新请求到来时取消尚未完成的旧读取（collectLatest 会等旧读取结束），旧结果不会覆盖新结果
        viewModelScope.launch(Dispatchers.IO) {
            historyReloads.receiveAsFlow().collectLatest { loadHistory() }
        }
        // 筛选在后台线程执行；只有搜索词变化时延迟 250 ms（输入防抖），切换类型或记录更新立即生效
        viewModelScope.launch(Dispatchers.Default) {
            var appliedQuery: String? = null
            val criteria = _state.map { it.historyFilter to it.historyQuery }.distinctUntilChanged()
            combine(historyCache, criteria) { entries, c -> entries to c }.collectLatest { (entries, c) ->
                val (filter, query) = c
                if (appliedQuery != null && query != appliedQuery) delay(HISTORY_QUERY_DEBOUNCE_MS)
                appliedQuery = query
                val filtered = filterHistory(entries, filter, query)
                _state.update { it.copy(historyItems = filtered) }
            }
        }
    }

    private suspend fun loadHistory() {
        val loadContext = currentCoroutineContext()
        val liveStates = app.services?.files?.tasks?.value?.associate { it.id to it.task.state }.orEmpty()
        // RV-M4：只读每条文字的正文前缀（标题与搜索用），以前一次读入并解码全部正文，大量长文字时会内存溢出
        val res = when (val r = app.historyStore.list(textPrefixBytes = HISTORY_TEXT_PREFIX_BYTES)) {
            is ListResult.Failed -> {
                _state.update { it.copy(historyStoreFailed = true) }
                return
            }
            is ListResult.Ok -> r
        }
        val mapped = res.items.asReversed().map { rec ->
            // 新的重载请求到来时尽早放弃本次结果
            loadContext.ensureActive()
            val item = when (rec) {
                is HistoryRecord.Text -> {
                    val r = rec.record
                    val bytes = r.textUtf8.toByteArray()
                    // 前缀可能截断在多字节字符中间：去掉末尾不完整的字符再解码
                    val full = (if (rec.truncatedFrom != null) bytes.copyOf(TextRules.utf8CompletePrefix(bytes)) else bytes).decodeToString()
                    HistoryUiItem(
                        isText = true,
                        seq = r.seq,
                        textRecordId = RecordId(r.seq),
                        textKey = TextKey(r.peer, r.messageId),
                        transferId = null,
                        fileIndex = 0,
                        timeText = UiTextMapper.formatRecordTime(r.recordedAt),
                        peerName = r.peerName,
                        direction = r.direction,
                        statusText = UiTextMapper.textStatusLabel(ctx, r.status),
                        titleText = TextRules.notificationPreview(full),
                        fullText = full,
                        fullPath = null,
                        storedRef = null,
                        mime = "text/plain",
                        isCompletedReceived = false,
                        isInterrupted = false,
                        isUnfinished = false,
                        textTruncatedFrom = rec.truncatedFrom,
                    )
                }
                is HistoryRecord.File -> {
                    val fr = rec.record
                    val f = fr.file
                    val live = liveStates[f.transferId] ?: fr.taskState
                    HistoryUiItem(
                        isText = false,
                        seq = f.seq,
                        textRecordId = null,
                        textKey = null,
                        transferId = f.transferId,
                        fileIndex = f.index,
                        timeText = UiTextMapper.formatRecordTime(fr.recordedAt),
                        peerName = fr.peerName,
                        direction = fr.direction,
                        statusText = UiTextMapper.fileDisplayStatus(ctx, f.state, live, fr.direction, fr.interrupt),
                        titleText = "${FileNameSanitizer.displayName(f.finalName ?: f.originalName)}  (${SizeFormatter.format(f.size)})",
                        fullText = null,
                        fullPath = f.fullPath,
                        storedRef = f.storedRef,
                        mime = f.mime,
                        isCompletedReceived = fr.direction == Direction.RECEIVE && f.state == FileState.COMPLETED && f.storedRef != null,
                        isInterrupted = live == TaskState.INTERRUPTED,
                        isUnfinished = !live.isTerminal,
                        canDelete = canDeleteFileRecord(live),
                    )
                }
            }
            HistoryEntry(item)
        }
        loadContext.ensureActive()
        historyCache.value = mapped
    }

    fun requestDeleteHistoryItem(item: HistoryUiItem) {
        if (!item.canDelete) return
        if (item.isText) {
            val rid = item.textRecordId ?: return
            viewModelScope.launch(Dispatchers.IO) {
                if (app.historyStore.delete(rid) is StoreResult.Failed) {
                    _state.update { it.copy(historyStoreFailed = true) }
                }
                // 20.4：会话中不再显示已删除的消息
                item.textKey?.let { key -> app.services?.text?.let { t -> guarded { t.forget(setOf(key)) } } }
                reloadHistory()
            }
            return
        }
        if (item.isCompletedReceived || item.isInterrupted) {
            _state.update { it.copy(activeAlert = AppAlert.ConfirmDeleteFile(item)) }
        } else {
            deleteFileRecord(item, deleteLocalFile = false)
        }
    }

    fun deleteFileRecord(item: HistoryUiItem, deleteLocalFile: Boolean) {
        dismissAlert()
        val tid = item.transferId ?: return
        viewModelScope.launch(Dispatchers.IO) {
            if (deleteLocalFile && item.storedRef != null) {
                val ok = runCatching {
                    val v = item.storedRef.value
                    if (v.startsWith("content://")) {
                        val uri = Uri.parse(v)
                        runCatching { DocumentsContract.deleteDocument(ctx.contentResolver, uri) }.getOrElse {
                            ctx.contentResolver.delete(uri, null, null) > 0
                        }
                    } else {
                        File(v).delete()
                    }
                }.getOrDefault(false)
                if (!ok) showToast(UiText.toastDeleteLocalFailed(ctx))
            }
            if (item.isInterrupted) {
                app.services?.files?.cancel(tid)
            }
            if (app.historyStore.deleteFileRecord(tid, item.fileIndex) is StoreResult.Failed) {
                _state.update { it.copy(historyStoreFailed = true) }
            }
            reloadHistory()
            reloadActiveStoredTasks()
        }
    }

    fun requestClearHistory() {
        _state.update { it.copy(activeAlert = AppAlert.ConfirmClearHistory(it.unfinishedCount)) }
    }

    fun confirmClearHistory() {
        dismissAlert()
        viewModelScope.launch(Dispatchers.IO) {
            app.services?.files?.let { f -> guarded { f.abandonAll() } }
            if (app.historyStore.clearAll() is StoreResult.Failed) {
                _state.update { it.copy(historyStoreFailed = true) }
            }
            // 20.5：清空记录后会话中也不再显示这些文字
            app.services?.text?.let { t -> guarded { t.forgetAll() } }
            reloadHistory()
            reloadActiveStoredTasks()
        }
    }

    fun requestDeleteConversation(item: DeviceUiItem) {
        if (!item.isTrusted) return
        _state.update { it.copy(activeAlert = AppAlert.ConfirmDeleteConversation(item.deviceId, item.displayName)) }
    }

    /**
     * 删除会话：解除配对（取消进行中的传输并关闭 Session），把该对端的任务移出引擎，删除与其的全部文字和文件记录，
     * 并清空待发送列表。已接收的文件保留在磁盘上。
     */
    fun confirmDeleteConversation(peerId: DeviceId) {
        dismissAlert()
        viewModelScope.launch(Dispatchers.IO) {
            val svc = app.services
            // 顺序见 D8：解除配对 -> 移出引擎任务 -> 清除文字状态 -> 删除记录 -> 清空待发送列表与安全警告去抖
            var stepFailed = false
            if (svc != null) {
                // 解除配对或移出引擎任务失败时不再继续：信任或任务可能仍在，引擎之后还会把任务写回存储。
                // guarded 已提示错误，用户可以重试
                val unpaired = guarded { svc.pairing.unpair(peerId) } ?: return@launch
                // 信任记录未能删除（写库失败）时对方仍可自动重连：显示存储失败横幅，不删除记录，不提示“已删除”（R3）
                if (unpaired is StoreResult.Failed) {
                    _state.update { it.copy(historyStoreFailed = true) }
                    return@launch
                }
                if (guarded { svc.files.forgetPeer(peerId) } == null) return@launch
                if (guarded { svc.text.forgetPeer(peerId) } == null) stepFailed = true
            } else if (app.trustStore.delete(peerId) is StoreResult.Failed) {
                _state.update { it.copy(historyStoreFailed = true) }
                return@launch
            }
            val failed = app.historyStore.deletePeerRecords(peerId) is StoreResult.Failed
            app.setPendingFiles(peerId, emptyList())
            releaseUnusedSharedCopies()
            app.clearSecurityWarnings(peerId)
            storedTasksGeneration.incrementAndGet() // 作废进行中的读取
            if (storedTasks?.peer == peerId) storedTasks = null
            _state.update { st ->
                val base = if (failed) st.copy(historyStoreFailed = true) else st
                if (st.activePeerId == peerId) {
                    base.copy(activeMessages = emptyList(), activeTasks = emptyList(), pendingFiles = emptyList())
                } else {
                    base
                }
            }
            reloadHistory()
            if (!failed && !stepFailed) showToast(UiText.toastConversationDeleted(ctx))
        }
    }

    fun handleLocateResult(result: LocateResult, file: StoredFileRef?, dir: DirRef?, pathHint: String) {
        if (result == LocateResult.OK) return
        _state.update { it.copy(activeAlert = AppAlert.LocateFallback(result, file, dir, pathHint)) }
    }

    fun handleOpenFailure(failure: OpenFailure, peer: DeviceId?, forSendFile: Boolean = false, forResume: Boolean = false) {
        when (failure) {
            is OpenFailure.KeyMismatch -> {
                if (app.shouldShowSecurityWarning("km:${failure.name}:${peer?.value?.toHex()}")) {
                    _state.update {
                        it.copy(activeAlert = AppAlert.Security(UiText.securityTitle(ctx), UiText.securityKeyMismatch(ctx, failure.name)))
                    }
                }
            }
            is OpenFailure.PeerKeyMismatch -> {
                if (app.shouldShowSecurityWarning("pkm:${failure.name}:${peer?.value?.toHex()}")) {
                    _state.update {
                        it.copy(activeAlert = AppAlert.Security(UiText.securityTitle(ctx), UiText.securityKeyMismatch(ctx, failure.name)))
                    }
                }
            }
            OpenFailure.HandshakeAuthFailed -> {
                if (app.shouldShowSecurityWarning("auth")) {
                    _state.update {
                        it.copy(activeAlert = AppAlert.Security(UiText.securityTitle(ctx), UiText.securityAuthFailed(ctx)))
                    }
                }
            }
            is OpenFailure.VersionIncompatible -> {
                _state.update {
                    it.copy(activeAlert = AppAlert.VersionIncompatible(failure.local.toString(), failure.remote.toString()))
                }
            }
            OpenFailure.NotTrusted -> {
                _state.update { it.copy(activeAlert = AppAlert.PeerUnpaired(peer)) }
            }
            else -> showToast(UiTextMapper.openFailureMessage(ctx, failure, forSendFile, forResume))
        }
    }

    /** 引擎内存中与 [peer] 的任务，加上 TaskStore 中引擎已不再持有的任务，按记录时间排序。 */
    private fun peerTasks(peer: DeviceId, live: List<TransferTaskView>): List<TransferTaskView> {
        val mine = live.filter { it.task.peer == peer }
        val stored = storedTasks?.takeIf { it.peer == peer }?.views.orEmpty()
        if (stored.isEmpty()) return mine
        val liveIds = mine.mapTo(HashSet()) { it.id }
        return (stored.filter { it.id !in liveIds } + mine).sortedBy { it.task.recordedAt.utcMs }
    }

    /** 立即在后台读取 [peer] 的已保存任务。 */
    private fun requestStoredTasks(peer: DeviceId) {
        viewModelScope.launch { loadStoredTasks(peer) }
    }

    private suspend fun loadStoredTasks(peer: DeviceId) {
        val gen = storedTasksGeneration.incrementAndGet()
        val views = withContext(Dispatchers.IO) {
            app.taskStore.recentForPeer(peer, STORED_TASKS_LIMIT).map { TransferTaskView.settled(it) }
        }
        // 快速切换会话或连续重读时，较早发起的读取可能后完成：只保留最后一次、且仍是当前会话对端的结果
        if (gen != storedTasksGeneration.get() || _state.value.activePeerId != peer) return
        storedTasks = StoredTasks(peer, views)
        val live = app.services?.files?.tasks?.value.orEmpty()
        _state.update { st -> if (st.activePeerId == peer) st.copy(activeTasks = peerTasks(peer, live)) else st }
    }

    private fun reloadActiveStoredTasks() {
        _state.value.activePeerId?.let { requestStoredTasks(it) }
    }

    /**
     * D6：引擎会移出已结束的任务，会话中原来显示的任务从实时列表中消失时，防抖后从 TaskStore 重新读取，
     * 已完成的卡片不会消失。只在主线程的任务收集协程中调用。
     */
    private fun trackLiveTasks(tasks: List<TransferTaskView>) {
        val peer = _state.value.activePeerId
        val ids = if (peer == null) emptySet() else tasks.filter { it.task.peer == peer }.mapTo(HashSet()) { it.id }
        if (peer != null && peer == lastLivePeer && !ids.containsAll(lastLiveIds)) {
            storedTaskReloads.trySend(peer)
        }
        lastLivePeer = peer
        lastLiveIds = ids
    }

    private fun refreshPendingFiles(peerId: DeviceId) {
        viewModelScope.launch(Dispatchers.IO) {
            val refs = app.getPendingFiles(peerId)
            val mapped = refs.map { ref ->
                val meta = app.sourceFiles.describe(ref)
                PendingFileUi(
                    ref = ref,
                    name = meta?.name ?: Uri.parse(ref.value).lastPathSegment ?: ref.value,
                    sizeText = meta?.let { SizeFormatter.format(it.size) } ?: "",
                )
            }
            _state.update { st -> if (st.activePeerId == peerId) st.copy(pendingFiles = mapped) else st }
        }
    }

    private suspend fun filterHistory(entries: List<HistoryEntry>, filter: HistoryFilter, query: String): List<HistoryUiItem> {
        val filterContext = currentCoroutineContext()
        val q = query.trim().lowercase()
        val kept = ArrayList<HistoryUiItem>()
        // 正文前缀里没有搜索词的长文字：再查完整正文（RV-M4），保持“搜索文字内容”覆盖全文
        val unresolved = ArrayList<HistoryUiItem>()
        for (entry in entries) {
            filterContext.ensureActive()
            val item = entry.item
            val kindOk = when (filter) {
                HistoryFilter.ALL -> true
                HistoryFilter.TEXT -> item.isText
                HistoryFilter.FILE -> !item.isText
            }
            when {
                !kindOk -> Unit
                q.isEmpty() || entry.searchKeys.any { it.contains(q) } -> kept += item
                item.isText && item.textTruncated -> {
                    kept += item
                    unresolved += item
                }
            }
        }
        if (unresolved.isEmpty()) return kept
        val pending = unresolved.mapTo(HashSet()) { it.seq }
        val found = searchFullTexts(unresolved, q)
        return kept.filter { !(it.isText && it.seq in pending) || it.seq in found }
    }

    /**
     * 在完整正文中查找搜索词（RV-M4）：按记录分批读取，逐条解码、查找后即丢弃，不在内存中同时保留全部长文字。
     * 读取失败的批次按不匹配处理。
     */
    private suspend fun searchFullTexts(items: List<HistoryUiItem>, q: String): Set<Long> {
        val job = currentCoroutineContext()
        val found = HashSet<Long>()
        var next = 0
        while (next < items.size) {
            val batch = ArrayList<Long>()
            var bytes = 0L
            while (next < items.size && batch.size < HISTORY_SEARCH_BATCH_ITEMS &&
                (batch.isEmpty() || bytes + (items[next].textTruncatedFrom ?: 0L) <= HISTORY_SEARCH_BATCH_BYTES)
            ) {
                bytes += items[next].textTruncatedFrom ?: 0L
                batch += items[next++].seq
            }
            job.ensureActive()
            val loaded = withContext(Dispatchers.IO) { app.historyStore.loadTexts(batch) } as? ListResult.Ok ?: continue
            for (r in loaded.items) {
                job.ensureActive()
                if (r.textUtf8.toByteArray().decodeToString().lowercase().contains(q)) found += r.seq
            }
        }
        return found
    }

    private fun rebuildDevices() {
        viewModelScope.launch(Dispatchers.IO) {
            val discovered = app.services?.discovery?.devices?.value.orEmpty()
            val trusted = app.trustStore.all()
            val sessions = app.services?.sessions?.sessions?.value.orEmpty()
            val list = mutableListOf<DeviceUiItem>()
            val seen = HashSet<DeviceId>()

            for (d in discovered) {
                seen += d.deviceId
                list += DeviceUiItem(
                    deviceId = d.deviceId,
                    displayName = d.announcement.displayName,
                    deviceType = d.announcement.deviceType,
                    addressText = "${d.ip}:${d.announcement.port}",
                    isTrusted = d.trusted,
                    isConnected = sessions.containsKey(d.deviceId),
                    isOnline = true,
                )
            }
            for (t in trusted) {
                if (t.deviceId in seen) continue
                val addr = t.lastAddress?.let { ip -> t.lastPort?.let { "$ip:$it" } ?: ip.toString() }
                    ?: UiText.labelTrustedBadge(ctx)
                list += DeviceUiItem(
                    deviceId = t.deviceId,
                    displayName = t.displayName,
                    deviceType = t.deviceType,
                    addressText = addr,
                    isTrusted = true,
                    isConnected = sessions.containsKey(t.deviceId),
                    isOnline = false,
                )
            }
            _state.update { st ->
                val activeConn = st.activePeerId?.let { sessions.containsKey(it) } ?: false
                st.copy(
                    devices = list,
                    trustedDevices = trusted,
                    activePeerConnected = activeConn,
                )
            }
        }
    }

    private fun observeBaseStreams() {
        viewModelScope.launch {
            app.networkMonitor.interfaces.collectLatest { ifaces ->
                val port = app.engineHost.listenPort
                val eps = ifaces.map { i -> if (port != null) "${i.address}:$port" else i.address.toString() }
                _state.update { it.copy(hasNetwork = ifaces.isNotEmpty(), localEndpoints = eps, listenPort = port) }
            }
        }
        viewModelScope.launch {
            app.engineHost.networking.collectLatest { net ->
                val port = (net as? StartResult.Running)?.port
                val ifaces = app.networkMonitor.interfaces.value
                val eps = ifaces.map { i -> if (port != null) "${i.address}:$port" else i.address.toString() }
                _state.update {
                    it.copy(
                        listenPort = port,
                        localEndpoints = eps,
                        listenFailed = net is StartResult.ListenFailed,
                        identitySaveFailed = net is StartResult.IdentityNotSaved,
                    )
                }
            }
        }
        viewModelScope.launch {
            app.engineHost.identity.collectLatest { id ->
                _state.update {
                    it.copy(
                        identityReset = id is IdentityLoad.ResetCorrupted,
                        identitySaveFailed = id is IdentityLoad.SaveFailed,
                        localDeviceName = app.identityStore.displayName(),
                    )
                }
            }
        }
        viewModelScope.launch {
            app.notifier.enabled.collectLatest { on ->
                _state.update { it.copy(notificationsOff = !on) }
            }
        }
        viewModelScope.launch {
            app.settingsStore.changes.collectLatest { s ->
                _state.update {
                    it.copy(
                        autoCopy = s.autoCopy,
                        backgroundReceive = s.backgroundReceive,
                        receiveDirDisplay = app.receiveStorage.formatDirDisplay(s.receiveDirectory),
                        localDeviceName = app.identityStore.displayName(),
                    )
                }
            }
        }
        viewModelScope.launch {
            app.settingsStore.theme.collectLatest { m ->
                _state.update { it.copy(themeMode = m) }
            }
        }
        viewModelScope.launch {
            app.trustStore.changes.collectLatest { rebuildDevices() }
        }
    }

    private fun observeEngineServices() {
        viewModelScope.launch {
            app.engineHost.services.collectLatest { svc ->
                if (svc == null) return@collectLatest
                rebuildDevices()

                launch { svc.discovery.devices.collectLatest { rebuildDevices() } }
                launch {
                    svc.discovery.status.collectLatest { st ->
                        _state.update { it.copy(discoveryUnavailable = st is DiscoveryStatus.Unavailable) }
                    }
                }
                launch { svc.sessions.sessions.collectLatest { rebuildDevices() } }
                launch {
                    svc.sessions.inboundFailures.collect { f ->
                        handleOpenFailure(f.failure, f.peer)
                    }
                }
                launch {
                    svc.pairing.state.collectLatest { p ->
                        _state.update { it.copy(pairingUi = p) }
                    }
                }
                launch {
                    svc.pairing.notices.collect { n ->
                        if (n is PairingNotice.Finished) {
                            val name = withContext(Dispatchers.IO) { app.trustStore.get(n.done.peer)?.displayName }
                                ?: svc.discovery.devices.value.firstOrNull { it.deviceId == n.done.peer }?.announcement?.displayName
                            showToast(UiTextMapper.pairingResultMessage(ctx, n.done.result, name, n.failure))
                        }
                    }
                }
                launch {
                    svc.text.notices.collect { n ->
                        when (n) {
                            is TextNotice.ConnectFailed -> handleOpenFailure(n.failure, n.peer)
                            is TextNotice.StoreFailed -> _state.update { it.copy(historyStoreFailed = true) }
                            TextNotice.AutoCopyFailed -> showToast(UiText.toastClipboardFailed(ctx))
                        }
                    }
                }
                launch {
                    svc.files.unfinishedCount().collectLatest { c ->
                        _state.update { it.copy(unfinishedCount = c) }
                    }
                }
                launch {
                    svc.files.tasks.collectLatest { tasks ->
                        val offers = tasks.filter { it.task.direction == Direction.RECEIVE && it.task.state == TaskState.AWAITING_USER }
                        _state.update { st ->
                            val active = st.activePeerId?.let { pid -> peerTasks(pid, tasks) }.orEmpty()
                            st.copy(incomingOffers = offers, activeTasks = active)
                        }
                        trackLiveTasks(tasks)
                    }
                }
                launch {
                    // 只在任务集合、任务状态与中断原因或文件状态变化时重读传输记录，进度刷新（每 250 ms）不触发（A7）。
                    // 引擎在发布结构变化之前已同步写库，因此此时读到的是最新记录
                    svc.files.tasks
                        .map { tasks -> tasks.map { TaskStructureKey(it.id, it.task.state, it.task.interrupt, it.task.files.map { f -> f.state }) } }
                        .distinctUntilChanged()
                        .collect { reloadHistory() }
                }
                launch {
                    svc.files.notices.collect { n ->
                        when (n) {
                            is TransferNotice.StoreFailed -> _state.update { it.copy(historyStoreFailed = true) }
                            is TransferNotice.PendingCancelNotSaved -> showToast(UiText.toastPendingCancelFailed(ctx))
                        }
                    }
                }
            }
        }
    }

    private companion object {
        /** 会话界面最多显示的历史文件任务数（每个对端）。 */
        const val STORED_TASKS_LIMIT = 500

        /** 实时列表中的任务消失后重读已保存任务前的等待时间。 */
        const val STORED_RELOAD_DEBOUNCE_MS = 300L

        /** SavedStateHandle 中保存当前会话对端 ID（十六进制）的键。 */
        const val KEY_ACTIVE_PEER = "active_peer_hex"

        /** 传输记录搜索词的输入防抖时间。 */
        const val HISTORY_QUERY_DEBOUNCE_MS = 250L

        /** 传输记录页读取的文字正文前缀字节数（RV-M4）；标题只用前 100 个码点，这里足够。 */
        const val HISTORY_TEXT_PREFIX_BYTES = 1024

        /** 搜索完整正文时每次读取的记录数与字节数上限（RV-M4）。 */
        const val HISTORY_SEARCH_BATCH_ITEMS = 200
        const val HISTORY_SEARCH_BATCH_BYTES = 2L * 1024 * 1024
    }
}
