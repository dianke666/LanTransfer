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

    /**
     * 传输进行中定期续期唤醒锁（AU-D12）：唤醒锁带 60 min 超时，防止异常时一直不释放；
     * 以前到期后不会再获取，超过 1 小时的传输在灭屏后可能被系统挂起。非引用计数的锁再次 acquire 会重新开始计时。
     */
    private val renewWakeLock = object : Runnable {
        override fun run() {
            if (!(application as LanTransferApp).hasActiveTransfers()) return
            val lock = wakeLock
            if (lock == null) {
                acquireLocks()
                return
            }
            runCatching { lock.acquire(WAKE_LOCK_TIMEOUT_MS) }
            handler.postDelayed(this, WAKE_LOCK_RENEW_MS)
        }
    }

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
            app.onForegroundServiceBlocked()
            return START_NOT_STICKY
        }
        app.onForegroundServiceStarted()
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
        if (wakeLock?.isHeld != true) {
            val pm = getSystemService(Context.POWER_SERVICE) as? PowerManager
            wakeLock = pm?.newWakeLock(PowerManager.PARTIAL_WAKE_LOCK, "LanTransfer:Transfer")?.apply {
                setReferenceCounted(false)
                runCatching { acquire(WAKE_LOCK_TIMEOUT_MS) }
            }
        }
        handler.removeCallbacks(renewWakeLock)
        handler.postDelayed(renewWakeLock, WAKE_LOCK_RENEW_MS)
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
        handler.removeCallbacks(renewWakeLock)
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

        /** 唤醒锁的超时与续期间隔：续期早于到期，传输结束后最迟 60 min 自动释放。 */
        private const val WAKE_LOCK_TIMEOUT_MS = 60 * 60 * 1000L
        private const val WAKE_LOCK_RENEW_MS = 50 * 60 * 1000L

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
