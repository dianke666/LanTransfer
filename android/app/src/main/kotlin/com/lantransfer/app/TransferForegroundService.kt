package com.lantransfer.app

import android.Manifest
import android.app.Notification
import android.app.PendingIntent
import android.app.Service
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.content.pm.ServiceInfo
import android.net.wifi.WifiManager
import android.os.Build
import android.os.Handler
import android.os.IBinder
import android.os.Looper
import android.os.PowerManager
import androidx.core.app.NotificationCompat
import androidx.core.app.NotificationManagerCompat
import androidx.core.app.ServiceCompat
import androidx.core.content.ContextCompat
import com.lantransfer.app.platform.AndroidNotifier
import com.lantransfer.app.ui.text.UiText

/**
 * Android 前台服务（设计 C6.1、需求 21.1–21.2）：
 * - foregroundServiceType = connectedDevice；
 * - 有活跃文件传输时持有 PARTIAL_WAKE_LOCK 与 Wi-Fi 低延迟/高性能锁并每秒更新进度通知；
 * - 开启“后台接收”时常驻静默通知保持局域网监听。
 */
class TransferForegroundService : Service() {
    private var wakeLock: PowerManager.WakeLock? = null
    private var wifiLock: WifiManager.WifiLock? = null
    private var lastUpdateMs: Long = 0L
    private val handler = Handler(Looper.getMainLooper())

    /** 唤醒锁的获取与续期（AU-D12、RV-D8），见 [WakeLockRenewal]。 */
    private val wakeRenewal = WakeLockRenewal(
        acquire = { timeout -> wakeLock?.let { lock -> runCatching { lock.acquire(timeout) } } },
        schedule = { r, delay -> handler.postDelayed(r, delay) },
        cancel = { r -> handler.removeCallbacks(r) },
        stillNeeded = { (application as LanTransferApp).hasActiveTransfers() },
    )

    /** 最近一次的进度通知；有活跃传输时重新进入前台沿用它，避免用常驻通知覆盖进度（A6）。 */
    @Volatile
    private var lastProgress: Notification? = null

    override fun attachBaseContext(newBase: Context) {
        super.attachBaseContext(LocaleHelper.wrap(newBase))
    }

    override fun onCreate() {
        super.onCreate()
        val app = application as LanTransferApp
        app.notifier.setProgressListener { _, peerName, fileName, percent ->
            val now = System.currentTimeMillis()
            if (percent >= 100 || now - lastUpdateMs >= 900L) {
                lastUpdateMs = now
                val n = buildProgressNotification(peerName, fileName, percent)
                lastProgress = n
                updateNotification(n)
            }
        }
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        val app = application as LanTransferApp
        val active = app.hasActiveTransfers()
        if (!active) lastProgress = null
        val notification = lastProgress?.takeIf { active } ?: buildIdleBackgroundNotification()
        val fgsType = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            ServiceInfo.FOREGROUND_SERVICE_TYPE_CONNECTED_DEVICE
        } else {
            0
        }
        try {
            ServiceCompat.startForeground(this, NOTIFICATION_ID, notification, fgsType)
        } catch (_: Exception) {
            // Android 12+ 不允许从后台进入前台（ForegroundServiceStartNotAllowedException）、缺少前台服务权限等：
            // 不能静默继续（系统随后会因未调用 startForeground 而终止应用），停止服务并提示用户（A11）
            releaseLocks()
            stopSelf()
            app.onForegroundServiceStartHandled()
            app.onForegroundServiceBlocked()
            return START_NOT_STICKY
        }
        app.onForegroundServiceStarted()
        // RC-4：启动请求发出后、进入前台之前收到的停止被推迟到这里；还有更新的启动请求时 stopSelf(startId) 不会停止
        if (!app.onForegroundServiceStartHandled()) {
            releaseLocks()
            stopSelf(startId)
            return START_NOT_STICKY
        }
        if (active) {
            acquireLocks()
        } else {
            releaseLocks()
        }
        return START_NOT_STICKY
    }

    override fun onDestroy() {
        (application as? LanTransferApp)?.notifier?.setProgressListener(null)
        releaseLocks()
        super.onDestroy()
    }

    override fun onBind(intent: Intent?): IBinder? = null

    private fun acquireLocks() {
        if (wakeLock == null) {
            val pm = getSystemService(Context.POWER_SERVICE) as? PowerManager
            wakeLock = pm?.newWakeLock(PowerManager.PARTIAL_WAKE_LOCK, "LanTransfer:Transfer")?.apply { setReferenceCounted(false) }
        }
        wakeRenewal.hold()
        if (wifiLock?.isHeld != true) {
            val wm = applicationContext.getSystemService(Context.WIFI_SERVICE) as? WifiManager
            val mode = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                WifiManager.WIFI_MODE_FULL_LOW_LATENCY
            } else {
                @Suppress("DEPRECATION")
                WifiManager.WIFI_MODE_FULL_HIGH_PERF
            }
            wifiLock = wm?.createWifiLock(mode, "LanTransfer:WifiTransfer")?.apply {
                setReferenceCounted(false)
                runCatching { acquire() }
            }
        }
    }

    private fun releaseLocks() {
        wakeRenewal.stop()
        runCatching {
            if (wakeLock?.isHeld == true) wakeLock?.release()
        }
        wakeLock = null
        runCatching {
            if (wifiLock?.isHeld == true) wifiLock?.release()
        }
        wifiLock = null
    }

    private fun buildIdleBackgroundNotification(): Notification {
        val openPi = PendingIntent.getActivity(
            this,
            100,
            Intent(this, MainActivity::class.java).apply {
                flags = Intent.FLAG_ACTIVITY_SINGLE_TOP or Intent.FLAG_ACTIVITY_CLEAR_TOP
            },
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE,
        )
        return NotificationCompat.Builder(this, AndroidNotifier.CHANNEL_BACKGROUND)
            .setSmallIcon(R.drawable.ic_launcher_foreground)
            .setContentTitle(UiText.notifyBgRunningTitle(this))
            .setContentText(UiText.notifyBgRunningBody(this))
            .setOngoing(true)
            .setSilent(true)
            .setContentIntent(openPi)
            .build()
    }

    private fun buildProgressNotification(peerName: String, fileName: String, percent: Int): Notification {
        val clamped = percent.coerceIn(0, 100)
        val openPi = PendingIntent.getActivity(
            this,
            101,
            Intent(this, MainActivity::class.java).apply {
                flags = Intent.FLAG_ACTIVITY_SINGLE_TOP or Intent.FLAG_ACTIVITY_CLEAR_TOP
            },
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE,
        )
        return NotificationCompat.Builder(this, AndroidNotifier.CHANNEL_PROGRESS)
            .setSmallIcon(R.drawable.ic_launcher_foreground)
            .setContentTitle(UiText.notifyProgressTitle(this, peerName, clamped))
            .setContentText(fileName)
            .setProgress(100, clamped, false)
            .setOngoing(true)
            .setOnlyAlertOnce(true)
            .setSilent(true)
            .setContentIntent(openPi)
            .build()
    }

    private fun updateNotification(notification: Notification) {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU &&
            ContextCompat.checkSelfPermission(this, Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED
        ) {
            return
        }
        try {
            NotificationManagerCompat.from(this).notify(NOTIFICATION_ID, notification)
        } catch (_: SecurityException) {
            // 权限在运行中被收回时忽略
        }
    }

    companion object {
        private const val NOTIFICATION_ID = 42580

        /** 请求启动（或刷新）前台服务；系统不允许从后台启动前台服务时返回 false（A11）。 */
        fun start(context: Context): Boolean {
            val intent = Intent(context, TransferForegroundService::class.java)
            return try {
                ContextCompat.startForegroundService(context, intent)
                true
            } catch (_: IllegalStateException) {
                // ForegroundServiceStartNotAllowedException（API 31+）与更早版本的后台启动限制都是 IllegalStateException
                false
            } catch (_: SecurityException) {
                false
            }
        }

        fun stop(context: Context) {
            runCatching { context.stopService(Intent(context, TransferForegroundService::class.java)) }
        }
    }
}

/**
 * 传输进行中的唤醒锁续期（AU-D12、RV-D8）。唤醒锁带 [TIMEOUT_MS] 超时，防止异常时一直不释放；每 [RENEW_MS] 再次获取一次，
 * 非引用计数的锁再次 acquire 会重新开始计时。[hold] 每次都重新获取并重新安排续期，两者一起重新计时。
 * RV-D8：以前锁已持有时 [hold] 不再获取、只把续期推后，每回一次前台续期推后一次，原来的 60 min 到期后会有一段时间没有唤醒锁。
 */
/**
 * 前台服务启停的顺序约束（RC-4）：startForegroundService 之后、服务调用 startForeground 之前不能 stopService，
 * 否则系统以 “Context.startForegroundService() did not then call Service.startForeground()” 终止应用。
 * 例如关闭“后台接收”时发出文件、对方立即拒绝，活跃状态只持续几毫秒。还有未处理的启动请求时推迟停止。
 * 调用方负责加锁。
 */
internal class ForegroundServiceGate {
    private var pendingStarts = 0

    /** 已发出一次 startForegroundService。 */
    fun startRequested() {
        pendingStarts++
    }

    /** 服务处理了一次启动请求（进入前台或失败）。 */
    fun startHandled() {
        if (pendingStarts > 0) pendingStarts--
    }

    /** 现在能否直接 stopService；false 时推迟，由服务处理完启动请求后按当前期望自行停止。 */
    fun canStopNow(): Boolean = pendingStarts == 0
}

internal class WakeLockRenewal(
    private val acquire: (Long) -> Unit,
    private val schedule: (Runnable, Long) -> Unit,
    private val cancel: (Runnable) -> Unit,
    private val stillNeeded: () -> Boolean,
) {
    private val renew = Runnable { if (stillNeeded()) hold() }

    fun hold() {
        acquire(TIMEOUT_MS)
        cancel(renew)
        schedule(renew, RENEW_MS)
    }

    fun stop() = cancel(renew)

    companion object {
        /** 唤醒锁的超时与续期间隔：续期早于到期，传输结束后最迟 60 min 自动释放。 */
        const val TIMEOUT_MS = 60 * 60 * 1000L
        const val RENEW_MS = 50 * 60 * 1000L
    }
}
