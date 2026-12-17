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
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.core.content.ContextCompat
import com.lantransfer.app.platform.AndroidNotifier
import com.lantransfer.app.ui.MainViewModel
import com.lantransfer.app.ui.screens.MainShell
import com.lantransfer.protocol.Bytes16
import com.lantransfer.protocol.DeviceId
import com.lantransfer.protocol.TransferId

/** Android 主入口 Activity（设计 C6.4、任务 27.1）。 */
class MainActivity : ComponentActivity() {
    private val viewModel: MainViewModel by viewModels()

    private val notifPermLauncher = registerForActivityResult(ActivityResultContracts.RequestPermission()) {
        (application as LanTransferApp).notifier.refreshEnabled()
    }

    /** API 26–28 接收到公共下载目录需要的存储权限（A2）。 */
    private val storagePermLauncher = registerForActivityResult(ActivityResultContracts.RequestPermission()) { granted ->
        viewModel.onStoragePermissionResult(granted)
    }

    override fun attachBaseContext(newBase: Context) {
        super.attachBaseContext(LocaleHelper.wrap(newBase))
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        enableEdgeToEdge()
        requestNotificationPermissionIfNeeded()
        // 只处理新启动时的 Intent：配置变更或进程恢复重建时 getIntent() 仍是原来的 Intent，再处理会重复执行（A3）
        if (savedInstanceState == null) handleIncomingIntent(intent)

        val app = application as LanTransferApp
        setContent {
            // 设置读出之前不绘制界面，避免先按默认主题显示一帧
            val settingsLoaded by app.settingsStore.loaded.collectAsState()
            LaunchedEffect(Unit) {
                viewModel.storagePermissionRequests.collect {
                    storagePermLauncher.launch(Manifest.permission.WRITE_EXTERNAL_STORAGE)
                }
            }
            if (settingsLoaded) {
                MainShell(viewModel = viewModel)
            }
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
            AndroidNotifier.ACTION_OPEN_HISTORY -> viewModel.openHistoryTab()
            AndroidNotifier.ACTION_OPEN_FILE, AndroidNotifier.ACTION_REVEAL_FILE -> {
                val tid = intent.getStringExtra(AndroidNotifier.EXTRA_TID_HEX)
                    ?.takeIf { it.length == 32 }
                    ?.let { runCatching { TransferId(Bytes16.ofHex(it)) }.getOrNull() }
                val index = intent.getIntExtra(AndroidNotifier.EXTRA_FILE_INDEX, -1)
                if (tid != null && index >= 0) {
                    viewModel.openNotifiedFile(tid, index, reveal = intent.action == AndroidNotifier.ACTION_REVEAL_FILE)
                }
            }
            ShareActivity.ACTION_HANDLE_SHARE -> {
                // MainActivity 是导出的：只接受 ShareActivity 在本进程内登记、令牌匹配的分享（A4）
                val share = (application as LanTransferApp).takeShare(intent.getStringExtra(ShareActivity.EXTRA_SHARE_TOKEN))
                if (share != null) {
                    viewModel.openConversation(share.peer)
                    // 文字只填入输入框，文件只加入待发送列表，都由用户确认后发送（需求 14.3）
                    share.text?.takeIf { it.isNotEmpty() }?.let { viewModel.setShareDraft(share.peer, it) }
                    if (share.uris.isNotEmpty()) viewModel.addPickedUris(share.peer, share.uris)
                }
            }
            else -> return
        }
        // 处理过的动作不再保留在 Intent 上
        intent.action = null
        intent.replaceExtras(Bundle())
    }

    private fun parseDeviceId(hex: String?): DeviceId? {
        if (hex == null || hex.length != 32) return null
        return runCatching { DeviceId(Bytes16.ofHex(hex)) }.getOrNull()
    }
}
