package com.lantransfer.app

import android.Manifest
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.os.Build
import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.activity.result.contract.ActivityResultContracts
import androidx.activity.viewModels
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import androidx.core.content.ContextCompat
import com.lantransfer.app.platform.AndroidNotifier
import com.lantransfer.app.ui.MainViewModel
import com.lantransfer.app.ui.screens.MainShell
import com.lantransfer.app.ui.screens.Routes
import com.lantransfer.protocol.Bytes16
import com.lantransfer.protocol.DeviceId

/** Android 主入口 Activity（设计 C6.4、任务 27.1）。 */
class MainActivity : ComponentActivity() {
    private val viewModel: MainViewModel by viewModels()

    // 可观察状态：应用已打开时 onNewIntent 修改它也会触发 MainShell 跳转
    private var pendingTabRoute: String? by mutableStateOf(null)

    private val notifPermLauncher = registerForActivityResult(ActivityResultContracts.RequestPermission()) {
        (application as LanTransferApp).notifier.refreshEnabled()
    }

    override fun attachBaseContext(newBase: Context) {
        super.attachBaseContext(LocaleHelper.wrap(newBase))
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        enableEdgeToEdge()
        requestNotificationPermissionIfNeeded()
        // 旋转、深色模式切换与进程恢复时重建的 Activity 不再处理启动 Intent，避免重复发送分享内容
        if (savedInstanceState == null) {
            handleIncomingIntent(intent)
            setIntent(Intent(this, MainActivity::class.java))
        }

        setContent {
            MainShell(
                viewModel = viewModel,
                initialTabRoute = pendingTabRoute,
                onTabRouteHandled = { pendingTabRoute = null },
            )
        }
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        setIntent(intent)
        handleIncomingIntent(intent)
    }

    override fun onResume() {
        super.onResume()
        (application as LanTransferApp).notifier.refreshEnabled()
    }

    private fun requestNotificationPermissionIfNeeded() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            if (ContextCompat.checkSelfPermission(this, Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED) {
                notifPermLauncher.launch(Manifest.permission.POST_NOTIFICATIONS)
            }
        }
    }

    private fun handleIncomingIntent(intent: Intent?) {
        if (intent == null) return
        when (intent.action) {
            AndroidNotifier.ACTION_OPEN_PEER -> {
                val peerId = parseDeviceId(intent.getStringExtra(AndroidNotifier.EXTRA_PEER_HEX))
                if (peerId != null) viewModel.openConversation(peerId)
            }
            AndroidNotifier.ACTION_OPEN_HISTORY -> {
                pendingTabRoute = Routes.HISTORY
            }
            ShareActivity.ACTION_HANDLE_SHARE -> {
                // 只接受 ShareActivity 在进程内登记的一次性令牌；其他应用直接构造的 Intent 取不到载荷，一律忽略。
                // URI 以载荷为准，Intent 中的 ClipData 只承载读权限授予。
                val token = intent.getStringExtra(ShareActivity.EXTRA_SHARE_TOKEN)
                val share = (application as LanTransferApp).takeSharePayload(token) ?: return
                viewModel.openConversation(share.peer)
                if (!share.text.isNullOrEmpty()) {
                    viewModel.sendText(share.peer, share.text) {}
                }
                if (share.uris.isNotEmpty()) {
                    viewModel.addPickedUris(share.peer, share.uris)
                }
            }
        }
    }

    private fun parseDeviceId(hex: String?): DeviceId? {
        if (hex == null || hex.length != 32) return null
        return runCatching {
            DeviceId(Bytes16.of(ByteArray(16) { i -> hex.substring(i * 2, i * 2 + 2).toInt(16).toByte() }))
        }.getOrNull()
    }
}
