package com.lantransfer.app.platform

import android.Manifest
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.ActivityNotFoundException
import android.content.ClipData
import android.content.ClipboardManager
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.net.Uri
import android.os.Build
import android.os.Environment
import android.os.PersistableBundle
import android.provider.DocumentsContract
import android.provider.OpenableColumns
import android.webkit.MimeTypeMap
import androidx.core.app.NotificationCompat
import androidx.core.app.NotificationManagerCompat
import androidx.core.content.ContextCompat
import androidx.core.content.FileProvider
import androidx.lifecycle.DefaultLifecycleObserver
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.LifecycleOwner
import androidx.lifecycle.ProcessLifecycleOwner
import com.lantransfer.app.CopyActivity
import com.lantransfer.app.MainActivity
import com.lantransfer.app.R
import com.lantransfer.app.ui.text.UiText
import com.lantransfer.domain.DirRef
import com.lantransfer.domain.FileNameSanitizer
import com.lantransfer.domain.Rng
import com.lantransfer.domain.StoredFileRef
import com.lantransfer.engine.ports.AppLifecycle
import com.lantransfer.engine.ports.ClipRead
import com.lantransfer.engine.ports.ClipWrite
import com.lantransfer.engine.ports.Clipboard
import com.lantransfer.engine.ports.FileLocator
import com.lantransfer.engine.ports.LocateResult
import com.lantransfer.engine.ports.Notifier
import com.lantransfer.engine.ports.NotifyKey
import com.lantransfer.engine.ports.RequestKind
import com.lantransfer.protocol.DeviceId
import com.lantransfer.protocol.TransferId
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.withContext
import java.io.File
import java.security.SecureRandom

object SecureRandomRng : Rng {
    private val random = SecureRandom()

    override fun nextBytes(n: Int): ByteArray = ByteArray(n).also { random.nextBytes(it) }
}

/** Android 前后台状态监测（ProcessLifecycleOwner，设计 C6.1）。 */
class ProcessLifecycleAppLifecycle : AppLifecycle {
    private val backgroundFlow = MutableStateFlow(false)
    override val background: StateFlow<Boolean> = backgroundFlow.asStateFlow()

    fun attach() {
        ProcessLifecycleOwner.get().lifecycle.addObserver(
            object : DefaultLifecycleObserver {
                override fun onStart(owner: LifecycleOwner) {
                    backgroundFlow.value = false
                }

                override fun onStop(owner: LifecycleOwner) {
                    backgroundFlow.value = true
                }
            },
        )
    }

    fun setBackgroundForTesting(bg: Boolean) {
        backgroundFlow.value = bg
    }
}

/**
 * 异常通知的状态代码转为界面文字（AU-D15）。代码由引擎给出：文件状态（READ_FAILED 等）或 "INTERRUPTED:<原因>"。
 * 未知代码显示为“已中断”。
 */
internal fun problemStatusText(ctx: Context, status: String): String = when (status) {
    "READ_FAILED" -> UiText.statusFileReadFailed(ctx)
    "CHECKSUM_FAILED" -> UiText.statusFileChecksumFailed(ctx)
    "WRITE_FAILED" -> UiText.statusFileWriteFailed(ctx)
    "INTERRUPTED:PEER_UNRESPONSIVE" -> UiText.statusInterruptPeerUnresponsive(ctx)
    "INTERRUPTED:PEER_CLOSED" -> UiText.statusInterruptPeerClosed(ctx)
    "INTERRUPTED:LOCAL_NETWORK_LOST" -> UiText.statusInterruptLocalNetworkLost(ctx)
    "INTERRUPTED:INTEGRITY_FAILED" -> UiText.statusInterruptIntegrityFailed(ctx)
    "INTERRUPTED:PROTOCOL_ERROR" -> UiText.statusInterruptProtocolError(ctx)
    "INTERRUPTED:WRITE_FAILED" -> UiText.statusFileWriteFailed(ctx)
    "INTERRUPTED:APP_EXIT" -> UiText.statusInterruptAppExit(ctx)
    "INTERRUPTED:APP_KILLED" -> UiText.statusInterruptAppKilled(ctx)
    else -> UiText.statusTaskInterrupted(ctx)
}

/** [dir] 在主外部存储 [externalRoot] 之内时，返回外部存储提供方中对应目录的文档 URI，否则返回 null（AU-D14）。 */
internal fun externalStorageDocumentUri(dir: File, externalRoot: File): Uri? {
    val rel = runCatching { dir.canonicalFile.relativeToOrNull(externalRoot.canonicalFile) }.getOrNull() ?: return null
    if (rel.path.startsWith("..")) return null
    val docId = "primary:" + rel.path.replace(File.separatorChar, '/')
    return DocumentsContract.buildDocumentUri(EXTERNAL_STORAGE_AUTHORITY, docId)
}

private const val EXTERNAL_STORAGE_AUTHORITY = "com.android.externalstorage.documents"

/** 打开文件时使用的类型：按 [name] 的扩展名查系统的扩展名表，查不到时为任意类型，由用户选择应用（AU-L12）。 */
internal fun mimeForOpening(name: String?): String =
    name?.substringAfterLast('.', "")?.takeIf { it.isNotEmpty() }
        ?.let { MimeTypeMap.getSingleton().getMimeTypeFromExtension(it.lowercase()) }
        ?.takeIf { it.isNotBlank() }
        ?: "*/*"

/**
 * Android 剪贴板适配（需求 13.1–13.10）：前台写入后立即读回逐码点校验。
 * Android 10 起后台应用读不到剪贴板，后台自动复制（13.8）只写入、不读回（设计 C5.4，AU-D13）。
 * 写入的内容标记为敏感（AU-L15）：系统的剪贴板预览和输入法的剪贴板建议不显示原文，
 * 传来的文字常是密码、验证码。
 */
class AndroidClipboard(
    private val context: Context,
    private val isForeground: () -> Boolean = ::processStarted,
    private val readBack: (ClipboardManager) -> String? = { m ->
        m.primaryClip?.takeIf { it.itemCount > 0 }?.getItemAt(0)?.text?.toString()
    },
) : Clipboard {
    private val cm by lazy {
        context.applicationContext.getSystemService(Context.CLIPBOARD_SERVICE) as ClipboardManager
    }

    override suspend fun readText(): ClipRead = withContext(Dispatchers.Main) {
        try {
            val clip = cm.primaryClip ?: return@withContext ClipRead.NoText
            if (clip.itemCount == 0) return@withContext ClipRead.NoText
            val text = clip.getItemAt(0).coerceToText(context)?.toString()
            if (text.isNullOrEmpty()) ClipRead.NoText else ClipRead.Text(text)
        } catch (_: Throwable) {
            ClipRead.Failed
        }
    }

    override suspend fun writeText(s: String): ClipWrite = withContext(Dispatchers.Main) {
        try {
            val clip = ClipData.newPlainText("LanTransfer", s)
            clip.description.extras = PersistableBundle().apply { putBoolean(EXTRA_IS_SENSITIVE, true) }
            cm.setPrimaryClip(clip)
            if (!isForeground()) return@withContext ClipWrite.Ok
            if (readBack(cm) == s) ClipWrite.Ok else ClipWrite.Failed
        } catch (_: Throwable) {
            ClipWrite.Failed
        }
    }

    companion object {
        /** 即 API 33 的 `ClipDescription.EXTRA_IS_SENSITIVE`；更早的系统上部分输入法也识别这个键。 */
        const val EXTRA_IS_SENSITIVE = "android.content.extra.IS_SENSITIVE"

        private fun processStarted(): Boolean =
            ProcessLifecycleOwner.get().lifecycle.currentState.isAtLeast(Lifecycle.State.STARTED)
    }
}

/** Android 文件打开与定位（需求 19.1–19.11）。 */
class AndroidFileLocator(private val context: Context) : FileLocator {
    /**
     * [mime] 是对端在 FILE_OFFER 中提供的类型，不用来选择打开方式（AU-L12）：对端可以把任意文件标成另一种类型，
     * 让它交给与扩展名不符的应用处理。改为按本机保存的文件名的扩展名推断，推断不出时让用户选择应用。
     */
    override fun openFile(f: StoredFileRef, mime: String): LocateResult {
        val uri = toContentUri(f) ?: return LocateResult.NOT_FOUND
        val intent = Intent(Intent.ACTION_VIEW).apply {
            setDataAndType(uri, mimeForOpening(storedName(f, uri)))
            addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_ACTIVITY_NEW_TASK)
        }
        return try {
            context.startActivity(intent)
            LocateResult.OK
        } catch (_: ActivityNotFoundException) {
            LocateResult.NO_HANDLER
        } catch (_: SecurityException) {
            LocateResult.NO_ACCESS
        } catch (_: Throwable) {
            LocateResult.NO_HANDLER
        }
    }

    override fun revealInFolder(f: StoredFileRef): LocateResult {
        val exists = checkExists(f)
        if (!exists) return LocateResult.NOT_FOUND
        val dirUri = if (f.value.startsWith("content://")) {
            Uri.parse(f.value)
        } else {
            val parent = File(f.value).parentFile ?: return LocateResult.NO_ACCESS
            directoryUri(parent)
        }
        return openDirectoryUri(dirUri)
    }

    override fun openDirectory(dir: DirRef): LocateResult = when (dir) {
        DirRef.Default -> {
            val uri = Uri.parse("content://com.android.externalstorage.documents/document/primary%3ADownload%2FLanTransfer")
            openDirectoryUri(uri)
        }
        is DirRef.Tree -> openDirectoryUri(Uri.parse(dir.uri))
        is DirRef.Path -> {
            val f = File(dir.path)
            if (!f.exists()) LocateResult.NO_ACCESS else openDirectoryUri(directoryUri(f))
        }
    }

    /**
     * 直接路径的目录交给文件管理器时用的 URI（AU-D14）：Android 7 起把 file:// URI 放进 Intent 会抛出
     * FileUriExposedException，Android 8/9 默认接收目录（直接路径）的“打开所在位置”因此总是失败。
     * 改用外部存储提供方的文档 URI；目录不在主外部存储中时用 file:// 并由下面的回退处理。
     */
    @Suppress("DEPRECATION")
    private fun directoryUri(dir: File): Uri =
        externalStorageDocumentUri(dir, Environment.getExternalStorageDirectory()) ?: Uri.fromFile(dir)

    private fun openDirectoryUri(uri: Uri): LocateResult {
        val intent = Intent(Intent.ACTION_VIEW).apply {
            setDataAndType(uri, DocumentsContract.Document.MIME_TYPE_DIR)
            addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_ACTIVITY_NEW_TASK)
        }
        return try {
            context.startActivity(intent)
            LocateResult.OK
        } catch (_: ActivityNotFoundException) {
            // 尝试系统下载应用
            val fallback = Intent(android.app.DownloadManager.ACTION_VIEW_DOWNLOADS).apply {
                addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
            }
            try {
                context.startActivity(fallback)
                LocateResult.OK
            } catch (_: Throwable) {
                LocateResult.NO_FILE_MANAGER
            }
        } catch (_: Throwable) {
            LocateResult.NO_FILE_MANAGER
        }
    }

    /** 本机保存的文件名：content:// 取 DISPLAY_NAME，直接路径取文件名。 */
    private fun storedName(f: StoredFileRef, uri: Uri): String? =
        if (f.value.startsWith("content://")) {
            runCatching {
                context.contentResolver.query(uri, arrayOf(OpenableColumns.DISPLAY_NAME), null, null, null)?.use { c ->
                    if (c.moveToFirst()) c.getString(0) else null
                }
            }.getOrNull()
        } else {
            File(f.value).name
        }

    private fun toContentUri(f: StoredFileRef): Uri? {
        if (f.value.startsWith("content://")) {
            val uri = Uri.parse(f.value)
            val ok = runCatching { context.contentResolver.openAssetFileDescriptor(uri, "r")?.close(); true }.getOrDefault(false)
            return if (ok) uri else null
        }
        val file = File(f.value)
        if (!file.exists()) return null
        return runCatching {
            FileProvider.getUriForFile(context, "${context.packageName}.fileprovider", file)
        }.getOrNull()
    }

    private fun checkExists(f: StoredFileRef): Boolean =
        if (f.value.startsWith("content://")) {
            runCatching { context.contentResolver.openAssetFileDescriptor(Uri.parse(f.value), "r")?.close(); true }.getOrDefault(false)
        } else {
            File(f.value).exists()
        }

    fun defaultDownloadsPath(): String =
        File(Environment.getExternalStoragePublicDirectory(Environment.DIRECTORY_DOWNLOADS), AndroidReceiveStorage.DEFAULT_SUBDIR).absolutePath
}

/**
 * Android 系统通知适配（设计 C6.4、需求 21.1、21.6–21.11）：
 * 3 个通知渠道：progress（静默）、content（重要）、background（静默）。
 */
class AndroidNotifier(private val context: Context) : Notifier {
    private val appCtx = context.applicationContext
    private val nm = NotificationManagerCompat.from(appCtx)
    private val enabledFlow = MutableStateFlow(true)
    private var lastProgressCallback: ((TransferId, String, String, Int) -> Unit)? = null

    override val enabled: StateFlow<Boolean> = enabledFlow.asStateFlow()

    init {
        ensureChannels()
        refreshEnabled()
    }

    fun setProgressListener(listener: ((TransferId, String, String, Int) -> Unit)?) {
        lastProgressCallback = listener
    }

    fun refreshEnabled() {
        enabledFlow.value = runCatching { nm.areNotificationsEnabled() }.getOrDefault(true)
    }

    override fun text(key: NotifyKey, peerName: String, preview: String) {
        if (!enabledFlow.value) return
        val tk = key as? NotifyKey.Text ?: return
        val openIntent = Intent(appCtx, MainActivity::class.java).apply {
            action = ACTION_OPEN_PEER
            putExtra(EXTRA_PEER_HEX, tk.peer.value.toHex())
            flags = Intent.FLAG_ACTIVITY_SINGLE_TOP or Intent.FLAG_ACTIVITY_CLEAR_TOP
        }
        val openPi = PendingIntent.getActivity(appCtx, key.hashCode(), openIntent, PI_FLAGS)

        val copyIntent = Intent(appCtx, CopyActivity::class.java).apply {
            putExtra(EXTRA_PEER_HEX, tk.peer.value.toHex())
            putExtra(EXTRA_MSG_HEX, tk.messageId.value.toHex())
        }
        val copyPi = PendingIntent.getActivity(appCtx, key.hashCode() xor 0x5A5A, copyIntent, PI_FLAGS)

        val notification = NotificationCompat.Builder(appCtx, CHANNEL_CONTENT)
            .setSmallIcon(R.drawable.ic_launcher_foreground)
            .setContentTitle(UiText.notifyTextTitle(appCtx, peerName))
            .setContentText(preview)
            .setStyle(NotificationCompat.BigTextStyle().bigText(preview))
            .setAutoCancel(true)
            .setContentIntent(openPi)
            .addAction(0, UiText.btnCopy(appCtx), copyPi)
            .build()
        notifySafe(key, notification)
    }

    override fun fileCompleted(key: NotifyKey, peerName: String, fileName: String, file: StoredFileRef) {
        if (!enabledFlow.value) return
        val openIntent = Intent(appCtx, MainActivity::class.java).apply {
            action = ACTION_OPEN_HISTORY
            flags = Intent.FLAG_ACTIVITY_SINGLE_TOP or Intent.FLAG_ACTIVITY_CLEAR_TOP
        }
        val openPi = PendingIntent.getActivity(appCtx, key.hashCode(), openIntent, PI_FLAGS)
        val builder = NotificationCompat.Builder(appCtx, CHANNEL_CONTENT)
            .setSmallIcon(R.drawable.ic_launcher_foreground)
            .setContentTitle(UiText.notifyFileDoneTitle(appCtx, peerName))
            .setContentText(FileNameSanitizer.displayName(fileName))
            .setAutoCancel(true)
            .setContentIntent(openPi)
        // “打开文件”“打开所在位置”（21.7，AU-D15）：只带任务 ID 与文件序号，由应用从自己的记录中取出文件，
        // 不把文件引用放进 Intent（MainActivity 是导出的，其他应用也能发来这个动作）
        (key as? NotifyKey.File)?.let { fk ->
            builder.addAction(0, UiText.btnOpenFile(appCtx), fileActionPi(ACTION_OPEN_FILE, fk, 0x0F11))
            builder.addAction(0, UiText.btnRevealInFolder(appCtx), fileActionPi(ACTION_REVEAL_FILE, fk, 0x0F12))
        }
        notifySafe(key, builder.build())
    }

    private fun fileActionPi(action: String, key: NotifyKey.File, salt: Int): PendingIntent {
        val intent = Intent(appCtx, MainActivity::class.java).apply {
            this.action = action
            putExtra(EXTRA_TID_HEX, key.transferId.value.toHex())
            putExtra(EXTRA_FILE_INDEX, key.index)
            flags = Intent.FLAG_ACTIVITY_SINGLE_TOP or Intent.FLAG_ACTIVITY_CLEAR_TOP
        }
        return PendingIntent.getActivity(appCtx, key.hashCode() xor salt, intent, PI_FLAGS)
    }

    override fun request(key: NotifyKey, peerName: String, kind: RequestKind, fileCount: Int?) {
        if (!enabledFlow.value) return
        val title = if (kind == RequestKind.PAIRING) UiText.notifyPairReqTitle(appCtx) else UiText.notifyFileReqTitle(appCtx)
        val body = if (kind == RequestKind.PAIRING) {
            UiText.notifyPairReqBody(appCtx, peerName)
        } else {
            UiText.notifyFileReqBody(appCtx, peerName, fileCount ?: 1)
        }
        val intent = Intent(appCtx, MainActivity::class.java).apply {
            action = ACTION_OPEN_MAIN
            flags = Intent.FLAG_ACTIVITY_SINGLE_TOP or Intent.FLAG_ACTIVITY_CLEAR_TOP
        }
        val pi = PendingIntent.getActivity(appCtx, key.hashCode(), intent, PI_FLAGS)
        val notification = NotificationCompat.Builder(appCtx, CHANNEL_CONTENT)
            .setSmallIcon(R.drawable.ic_launcher_foreground)
            .setContentTitle(title)
            .setContentText(body)
            .setPriority(NotificationCompat.PRIORITY_HIGH)
            .setAutoCancel(true)
            .setContentIntent(pi)
            .build()
        notifySafe(key, notification)
    }

    override fun problem(key: NotifyKey, peer: DeviceId, peerName: String, fileName: String?, status: String) {
        if (!enabledFlow.value) return
        // 正文显示状态的中文说明，不显示引擎的内部代码（AU-D15）
        val text = problemStatusText(appCtx, status)
        val body = if (fileName.isNullOrBlank()) text else "${FileNameSanitizer.displayName(fileName)}：$text"
        // 点击后打开与对方的会话（21.10）
        val intent = Intent(appCtx, MainActivity::class.java).apply {
            action = ACTION_OPEN_PEER
            putExtra(EXTRA_PEER_HEX, peer.value.toHex())
            flags = Intent.FLAG_ACTIVITY_SINGLE_TOP or Intent.FLAG_ACTIVITY_CLEAR_TOP
        }
        val pi = PendingIntent.getActivity(appCtx, key.hashCode(), intent, PI_FLAGS)
        val notification = NotificationCompat.Builder(appCtx, CHANNEL_CONTENT)
            .setSmallIcon(R.drawable.ic_launcher_foreground)
            .setContentTitle(UiText.notifyProblemTitle(appCtx, peerName))
            .setContentText(body)
            .setAutoCancel(true)
            .setContentIntent(pi)
            .build()
        notifySafe(key, notification)
    }

    /** 系统不允许启动前台服务时提示用户回到应用（A11）；通知权限关闭时无法提示。 */
    fun backgroundBlocked() {
        val intent = Intent(appCtx, MainActivity::class.java).apply {
            action = ACTION_OPEN_MAIN
            flags = Intent.FLAG_ACTIVITY_SINGLE_TOP or Intent.FLAG_ACTIVITY_CLEAR_TOP
        }
        val pi = PendingIntent.getActivity(appCtx, BLOCKED_NOTIFICATION_ID, intent, PI_FLAGS)
        val notification = NotificationCompat.Builder(appCtx, CHANNEL_CONTENT)
            .setSmallIcon(R.drawable.ic_launcher_foreground)
            .setContentTitle(UiText.notifyBgBlockedTitle(appCtx))
            .setContentText(UiText.notifyBgBlockedBody(appCtx))
            .setStyle(NotificationCompat.BigTextStyle().bigText(UiText.notifyBgBlockedBody(appCtx)))
            .setOnlyAlertOnce(true)
            .setAutoCancel(true)
            .setContentIntent(pi)
            .build()
        notifyRaw(BLOCKED_TAG, BLOCKED_NOTIFICATION_ID, notification)
    }

    fun clearBackgroundBlocked() {
        runCatching { nm.cancel(BLOCKED_TAG, BLOCKED_NOTIFICATION_ID) }
    }

    override fun progress(task: TransferId, peerName: String, fileName: String, percent: Int) {
        lastProgressCallback?.invoke(task, peerName, FileNameSanitizer.displayName(fileName), percent)
    }

    override fun cancel(key: NotifyKey) {
        val (tag, id) = tagAndId(key)
        runCatching { nm.cancel(tag, id) }
    }

    private fun ensureChannels() {
        val sysNm = appCtx.getSystemService(Context.NOTIFICATION_SERVICE) as? NotificationManager ?: return
        sysNm.createNotificationChannels(
            listOf(
                NotificationChannel(CHANNEL_PROGRESS, UiText.notifyChannelProgress(appCtx), NotificationManager.IMPORTANCE_LOW),
                NotificationChannel(CHANNEL_CONTENT, UiText.notifyChannelContent(appCtx), NotificationManager.IMPORTANCE_HIGH),
                NotificationChannel(CHANNEL_BACKGROUND, UiText.notifyChannelBackground(appCtx), NotificationManager.IMPORTANCE_LOW),
            ),
        )
    }

    private fun notifySafe(key: NotifyKey, notification: android.app.Notification) {
        val (tag, id) = tagAndId(key)
        notifyRaw(tag, id, notification)
    }

    private fun notifyRaw(tag: String, id: Int, notification: android.app.Notification) {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU &&
            ContextCompat.checkSelfPermission(appCtx, Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED
        ) {
            return
        }
        try {
            nm.notify(tag, id, notification)
        } catch (_: SecurityException) {
            // 用户随时可能撤销通知权限
        }
    }

    private fun tagAndId(key: NotifyKey): Pair<String, Int> = when (key) {
        is NotifyKey.Text -> "text:${key.peer.value.toHex()}" to key.messageId.value.hashCode()
        is NotifyKey.PairingRequest -> "pair" to key.peer.value.hashCode()
        is NotifyKey.Transfer -> "xfer" to key.transferId.value.hashCode()
        is NotifyKey.File -> "file:${key.transferId.value.toHex()}" to key.index
    }

    companion object {
        const val CHANNEL_PROGRESS = "lan_transfer_progress"
        const val CHANNEL_CONTENT = "lan_transfer_content"
        const val CHANNEL_BACKGROUND = "lan_transfer_background"
        const val ACTION_OPEN_MAIN = "com.lantransfer.app.OPEN_MAIN"
        const val ACTION_OPEN_PEER = "com.lantransfer.app.OPEN_PEER"
        const val ACTION_OPEN_HISTORY = "com.lantransfer.app.OPEN_HISTORY"
        const val ACTION_OPEN_FILE = "com.lantransfer.app.OPEN_FILE"
        const val ACTION_REVEAL_FILE = "com.lantransfer.app.REVEAL_FILE"
        const val EXTRA_TID_HEX = "tid_hex"
        const val EXTRA_FILE_INDEX = "file_index"
        const val EXTRA_PEER_HEX = "peer_hex"
        const val EXTRA_MSG_HEX = "msg_hex"
        private const val PI_FLAGS = PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
        private const val BLOCKED_TAG = "bg-blocked"
        private const val BLOCKED_NOTIFICATION_ID = 42581
    }
}
