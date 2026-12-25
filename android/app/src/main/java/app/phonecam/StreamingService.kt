package app.phonecam

import android.annotation.SuppressLint
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Context
import android.content.Intent
import android.content.pm.ServiceInfo
import android.net.wifi.WifiManager
import android.os.Build
import android.os.IBinder
import android.os.PowerManager
import android.util.Log
import androidx.core.app.NotificationCompat
import androidx.core.app.ServiceCompat

/** Не даёт Android остановить камеру и сеть, когда приложение свёрнуто или экран выключен. */
class StreamingService : Service() {
    private var wakeLock: PowerManager.WakeLock? = null
    private var wifiLock: WifiManager.WifiLock? = null

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        val engine = Engine.get(this)
        if (intent?.action == ACTION_STOP) {
            engine.stopStreaming()
            stopSelf()
            return START_NOT_STICKY
        }
        var types = 0
        if (Build.VERSION.SDK_INT >= 30) {
            types = ServiceInfo.FOREGROUND_SERVICE_TYPE_CAMERA
            if (engine.microphoneGranted()) types = types or ServiceInfo.FOREGROUND_SERVICE_TYPE_MICROPHONE
        }
        try {
            ServiceCompat.startForeground(this, NOTIFICATION, notification(), types)
        } catch (e: RuntimeException) { // система не разрешила: видео пойдёт, пока открыт экран
            Log.w("PhoneCam", "startForeground: ${e.message}")
            stopSelf()
            return START_NOT_STICKY
        }
        engine.serviceStarted()
        acquireLocks()
        return START_NOT_STICKY
    }

    /** Приложение смахнули из недавних: в отличие от сворачивания, это значит «закончить». */
    override fun onTaskRemoved(rootIntent: Intent?) {
        Engine.get(this).stopStreaming()
        stopSelf()
    }

    override fun onDestroy() {
        wakeLock?.release()
        wifiLock?.release()
        Engine.get(this).serviceStopped()
        super.onDestroy()
    }

    @SuppressLint("WakelockTimeout") // держится ровно столько, сколько работает служба
    private fun acquireLocks() {
        if (wakeLock != null) return
        wakeLock = (getSystemService(Context.POWER_SERVICE) as PowerManager)
            .newWakeLock(PowerManager.PARTIAL_WAKE_LOCK, "PhoneCam:stream").apply { acquire() }
        @Suppress("DEPRECATION")
        val mode = if (Build.VERSION.SDK_INT >= 29) WifiManager.WIFI_MODE_FULL_LOW_LATENCY else WifiManager.WIFI_MODE_FULL_HIGH_PERF
        wifiLock = (applicationContext.getSystemService(Context.WIFI_SERVICE) as WifiManager)
            .createWifiLock(mode, "PhoneCam:stream").apply { acquire() }
    }

    private fun notification() = NotificationCompat.Builder(this, CHANNEL).apply {
        (getSystemService(Context.NOTIFICATION_SERVICE) as NotificationManager).createNotificationChannel(
            NotificationChannel(CHANNEL, getString(R.string.channel_name), NotificationManager.IMPORTANCE_LOW))
        setSmallIcon(R.drawable.ic_notification)
        setContentTitle(getString(R.string.notification_title))
        setOngoing(true)
        setContentIntent(PendingIntent.getActivity(this@StreamingService, 0,
            Intent(this@StreamingService, MainActivity::class.java), PendingIntent.FLAG_IMMUTABLE))
        addAction(0, getString(R.string.notification_stop), PendingIntent.getService(this@StreamingService, 1,
            Intent(this@StreamingService, StreamingService::class.java).setAction(ACTION_STOP), PendingIntent.FLAG_IMMUTABLE))
    }.build()

    private companion object {
        const val CHANNEL = "stream"
        const val NOTIFICATION = 1
        const val ACTION_STOP = "app.phonecam.STOP"
    }
}
