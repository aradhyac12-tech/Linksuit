package com.linksuite.app.transfer

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Context
import android.content.Intent
import android.content.pm.ServiceInfo
import android.os.Build
import android.os.IBinder
import androidx.core.app.NotificationCompat

/**
 * Keeps a file send/receive alive and visible while LinkSuite is backgrounded, so a transfer
 * doesn't silently stall (or get the process killed) just because the user switched apps.
 *
 * One ongoing, low-priority notification per active transfer with a real progress bar - Android
 * requires a foreground service (dataSync type on API 29+, with the matching permission on
 * API 34+) for work like this to be trusted to keep running off-screen, and the notification is
 * the OS's way of keeping that visible to the user rather than something silently happening.
 *
 * LinkSuitePlugin drives this with plain start/update/finish calls from its existing
 * fileProgress callbacks - it doesn't own the transfer itself, just reports it.
 */
class FileTransferService : Service() {

    companion object {
        private const val CHANNEL_ID = "linksuite_file_transfer"
        private const val SUMMARY_NOTIFICATION_ID = 7520
        private const val ACTION_START = "com.linksuite.app.transfer.START"
        private const val ACTION_UPDATE = "com.linksuite.app.transfer.UPDATE"
        private const val ACTION_FINISH = "com.linksuite.app.transfer.FINISH"
        private const val EXTRA_TRANSFER_ID = "transferId"
        private const val EXTRA_NAME = "name"
        private const val EXTRA_DIRECTION = "direction" // "send" | "receive"
        private const val EXTRA_BYTES = "bytes"
        private const val EXTRA_TOTAL = "total"
        private const val EXTRA_ERROR = "error"

        // One stable notification id per in-flight transfer, so several at once don't collide.
        private val activeIds = java.util.concurrent.ConcurrentHashMap<String, Int>()
        private val nextId = java.util.concurrent.atomic.AtomicInteger(7521)

        private fun idFor(transferId: String): Int =
            activeIds.getOrPut(transferId) { nextId.getAndIncrement() }

        /** Call when a send or receive begins. Starts the foreground service if it isn't running. */
        fun reportStart(context: Context, transferId: String, name: String, direction: String, total: Long) {
            val intent = Intent(context, FileTransferService::class.java).apply {
                action = ACTION_START
                putExtra(EXTRA_TRANSFER_ID, transferId)
                putExtra(EXTRA_NAME, name)
                putExtra(EXTRA_DIRECTION, direction)
                putExtra(EXTRA_TOTAL, total)
            }
            context.startForegroundService(intent)
        }

        /** Call on every progress tick (same cadence as the existing fileProgress event to the UI). */
        fun reportProgress(context: Context, transferId: String, name: String, direction: String, bytes: Long, total: Long) {
            val intent = Intent(context, FileTransferService::class.java).apply {
                action = ACTION_UPDATE
                putExtra(EXTRA_TRANSFER_ID, transferId)
                putExtra(EXTRA_NAME, name)
                putExtra(EXTRA_DIRECTION, direction)
                putExtra(EXTRA_BYTES, bytes)
                putExtra(EXTRA_TOTAL, total)
            }
            context.startService(intent)
        }

        /** Call when a transfer finishes, successfully or not. Stops the service once none remain. */
        fun reportFinish(context: Context, transferId: String, name: String, error: String? = null) {
            val intent = Intent(context, FileTransferService::class.java).apply {
                action = ACTION_FINISH
                putExtra(EXTRA_TRANSFER_ID, transferId)
                putExtra(EXTRA_NAME, name)
                putExtra(EXTRA_ERROR, error)
            }
            context.startService(intent)
        }
    }

    // transferId -> last known state, so a redraw of one notification doesn't need the others resent.
    private data class State(val name: String, val direction: String, var bytes: Long, var total: Long)
    private val transfers = java.util.concurrent.ConcurrentHashMap<String, State>()
    @Volatile private var foregrounded = false

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        ensureChannel()
        when (intent?.action) {
            ACTION_START -> {
                val id = intent.getStringExtra(EXTRA_TRANSFER_ID) ?: return START_NOT_STICKY
                val name = intent.getStringExtra(EXTRA_NAME) ?: "file"
                val direction = intent.getStringExtra(EXTRA_DIRECTION) ?: "send"
                val total = intent.getLongExtra(EXTRA_TOTAL, 0)
                transfers[id] = State(name, direction, 0, total)
                // The very first transfer promotes us to a real foreground service; its own
                // notification (drawn by redraw() below, under its own id) is what the user
                // sees - this call just needs *some* notification to satisfy the OS requirement
                // that startForeground post one within a few ms, so later transfers don't repeat it.
                if (!foregrounded) {
                    foregrounded = true
                    startForegroundCompat(notificationFor(transfers.getValue(id)))
                }
                redraw()
            }
            ACTION_UPDATE -> {
                val id = intent.getStringExtra(EXTRA_TRANSFER_ID) ?: return START_NOT_STICKY
                val state = transfers[id] ?: return START_NOT_STICKY
                state.bytes = intent.getLongExtra(EXTRA_BYTES, state.bytes)
                state.total = intent.getLongExtra(EXTRA_TOTAL, state.total)
                redraw()
            }
            ACTION_FINISH -> {
                val id = intent.getStringExtra(EXTRA_TRANSFER_ID)
                if (id != null) {
                    transfers.remove(id)
                    activeIds.remove(id)?.let { notificationManager().cancel(it) }
                }
                if (transfers.isEmpty()) {
                    foregrounded = false
                    stopForeground(STOP_FOREGROUND_REMOVE)
                    stopSelf()
                } else {
                    redraw()
                }
            }
        }
        return START_NOT_STICKY
    }

    private fun redraw() {
        val nm = notificationManager()
        transfers.forEach { (id, state) ->
            nm.notify(idFor(id), notificationFor(state))
        }
    }

    private fun notificationFor(state: State): Notification {
        val verb = if (state.direction == "send") "Sending" else "Receiving"
        val pct = if (state.total > 0) ((state.bytes * 100) / state.total).toInt().coerceIn(0, 100) else 0
        val builder = NotificationCompat.Builder(this, CHANNEL_ID)
            .setContentTitle("$verb ${state.name}")
            .setSmallIcon(android.R.drawable.stat_sys_download)
            .setOngoing(true)
            .setOnlyAlertOnce(true)
            .setPriority(NotificationCompat.PRIORITY_LOW)
        if (state.total > 0) {
            builder.setContentText("$pct%").setProgress(100, pct, false)
        } else {
            builder.setContentText("$verb...").setProgress(0, 0, true) // indeterminate: size unknown
        }
        return builder.build()
    }

    private fun startForegroundCompat(notification: Notification) {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            startForeground(SUMMARY_NOTIFICATION_ID, notification, ServiceInfo.FOREGROUND_SERVICE_TYPE_DATA_SYNC)
        } else {
            startForeground(SUMMARY_NOTIFICATION_ID, notification)
        }
    }

    private fun ensureChannel() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            notificationManager().createNotificationChannel(
                NotificationChannel(CHANNEL_ID, "File transfers", NotificationManager.IMPORTANCE_LOW)
            )
        }
    }

    private fun notificationManager() = getSystemService(Context.NOTIFICATION_SERVICE) as NotificationManager
}
