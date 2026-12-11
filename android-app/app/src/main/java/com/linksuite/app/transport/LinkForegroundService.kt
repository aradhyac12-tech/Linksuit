package com.linksuite.app.transport

import android.app.Notification
import android.app.PendingIntent
import android.app.Service
import android.content.Intent
import androidx.core.app.NotificationCompat
import com.linksuite.app.plugins.CallStateReporter
import com.linksuite.app.ui.MainActivity

/**
 * Foreground service that keeps the LAN/relay connection to the PC alive.
 * Always shows a persistent notification while running — this is intentional:
 * there is no hidden/background-only mode.
 */
class LinkForegroundService : Service() {

    private var callStateReporter: CallStateReporter? = null

    override fun onCreate() {
        super.onCreate()
        startForeground(NOTIFICATION_ID, buildNotification())
        val client = LinkSession.getOrCreate(applicationContext)
        client.connect()
        callStateReporter = CallStateReporter(applicationContext, client).also { it.start() }
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        return START_STICKY // restart if killed; re-establishes connection, nothing hidden
    }

    override fun onDestroy() {
        callStateReporter?.stop()
        LinkSession.reset()
        super.onDestroy()
    }

    override fun onBind(intent: Intent?) = null

    private fun buildNotification(): Notification {
        val openApp = PendingIntent.getActivity(
            this, 0, Intent(this, MainActivity::class.java),
            PendingIntent.FLAG_IMMUTABLE
        )
        return NotificationCompat.Builder(this, "linksuite_service")
            .setContentTitle("LinkSuite Companion")
            .setContentText("Connected and syncing with PC")
            .setSmallIcon(android.R.drawable.stat_sys_data_bluetooth) // replace with branded icon
            .setContentIntent(openApp)
            .setOngoing(true)
            .build()
    }

    companion object {
        const val NOTIFICATION_ID = 1
    }
}
