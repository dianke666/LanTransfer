package com.lantransfer.peercli

import com.lantransfer.domain.Rng
import com.lantransfer.domain.StoredFileRef
import com.lantransfer.engine.ports.AppLifecycle
import com.lantransfer.engine.ports.ClipRead
import com.lantransfer.engine.ports.ClipWrite
import com.lantransfer.engine.ports.Clipboard
import com.lantransfer.engine.ports.Notifier
import com.lantransfer.engine.ports.NotifyKey
import com.lantransfer.engine.ports.RequestKind
import com.lantransfer.protocol.DeviceId
import com.lantransfer.protocol.TransferId
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import java.security.SecureRandom

// 系统服务端口的命令行实现：剪贴板只在内存中，通知只写日志，应用始终在前台。

internal object SecureRng : Rng {
    private val random = SecureRandom()

    override fun nextBytes(n: Int): ByteArray = ByteArray(n).also { synchronized(random) { random.nextBytes(it) } }
}

internal class MemoryClipboard : Clipboard {
    @Volatile
    private var content: String? = null

    override suspend fun readText(): ClipRead = content?.let { ClipRead.Text(it) } ?: ClipRead.NoText

    override suspend fun writeText(s: String): ClipWrite {
        content = s
        return ClipWrite.Ok
    }
}

internal class LoggingNotifier(private val log: (String) -> Unit) : Notifier {
    private val enabledFlow = MutableStateFlow(true)

    override val enabled: StateFlow<Boolean> get() = enabledFlow

    override fun text(key: NotifyKey, peerName: String, preview: String) = log("notify text $key")

    override fun fileCompleted(key: NotifyKey, peerName: String, fileName: String, file: StoredFileRef) = log("notify file completed $key")

    override fun request(key: NotifyKey, peerName: String, kind: RequestKind, fileCount: Int?) = log("notify request $kind $key")

    override fun problem(key: NotifyKey, peer: DeviceId, peerName: String, fileName: String?, status: String) = log("notify problem $key status=$status")

    override fun progress(task: TransferId, peerName: String, fileName: String, percent: Int) = Unit

    override fun cancel(key: NotifyKey) = Unit
}

internal object ForegroundLifecycle : AppLifecycle {
    private val flow = MutableStateFlow(false)

    override val background: StateFlow<Boolean> get() = flow
}
