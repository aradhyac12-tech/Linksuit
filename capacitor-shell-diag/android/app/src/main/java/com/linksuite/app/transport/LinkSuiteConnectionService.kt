package com.linksuite.app.transport

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.Service
import android.content.Context
import android.content.Intent
import android.os.Build
import android.os.IBinder
import androidx.core.app.NotificationCompat

/**
 * Keeps the PC connection alive and reconnecting on its own for as long as the phone is paired,
 * independent of whether LinkSuite Companion's own UI is open at all.
 *
 * Without this, the connection lived only inside the Capacitor Activity/Plugin - closing the app
 * (swiping it away, Android reclaiming memory) killed the whole process, including the socket and
 * its reconnect loop, so every reopen meant starting completely from scratch. A foreground service
 * with its own persistent (minimum-priority) notification is what tells Android this process is
 * doing something the user cares about and should not be killed just because no Activity is
 * visible - the standard, supported way background-connected apps (chat clients, sync tools, this
 * app's own screen-share and file-transfer features) stay alive off-screen.
 *
 * This service owns nothing of its own beyond the notification: the actual TLS session lives in
 * PeerClient's shared singleton (see PeerClient.Companion.getShared), which the UI plugin also
 * attaches its own listeners to whenever the app is open. Closing the app just means nobody is
 * listening to the *UI-facing* callbacks for a while; the socket and its reconnect loop keep going
 * right here, so reopening the app attaches to an already-live (or already reconnecting-on-its-own)
 * connection instead of rebuilding one.
 */
class LinkSuiteConnectionService : Service() {

    companion object {
        private const val CHANNEL_ID = "linksuite_connection"
        private const val NOTIFICATION_ID = 7001

        fun start(context: Context) {
            // Called synchronously from LinkSuitePlugin.beginConnect() on the main thread: if the
            // platform refuses to start a foreground service right now for any reason (background-
            // start restrictions, a device-specific policy), that must not crash the whole app - the
            // plugin's own direct PeerClient connection still works without this background service,
            // it just won't survive the app being closed.
            try {
                val intent = Intent(context, LinkSuiteConnectionService::class.java)
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) context.startForegroundService(intent)
                else context.startService(intent)
            } catch (_: Exception) {}
        }

        fun stop(context: Context) {
            context.stopService(Intent(context, LinkSuiteConnectionService::class.java))
        }
    }

    private var client: PeerClient? = null
    private val stateListener: (PeerClient.State) -> Unit = { state -> updateNotification(state) }

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        // startForeground() is the one call here that can throw for reasons entirely outside this
        // code's control (a foreground-service-type restriction on some future OS version, a
        // manufacturer-specific battery-saver policy, etc.) - and because this runs on the main
        // thread synchronously from LinkSuitePlugin.beginConnect(), any uncaught exception here
        // doesn't just fail silently, it crashes the whole app process the instant the user taps
        // Connect. The whole point of this service is to make the connection MORE reliable, so it
        // must never be the thing that takes the app down; if it can't become a foreground service
        // for any reason, give up on the persistent-background part only and let the plugin's own
        // direct (foreground-only) PeerClient connection still work exactly as it did before.
        try {
            ensureChannel()
            startForegroundCompat(notificationFor(PeerClient.State.CONNECTING))
        } catch (e: Exception) {
            stopSelf()
            return START_NOT_STICKY
        }

        if (PairingStore(this).getPairedPeer() == null) {
            // Nothing to stay connected to (e.g. survived a stray start after "forget pairing").
            stopSelf()
            return START_NOT_STICKY
        }

        val c = PeerClient.getShared(this)
        client = c
        c.addStateListener(stateListener)
        updateNotification(c.state)
        if (!c.isRunning) c.connect() // idempotent: a no-op if the shared instance is already running

        // START_STICKY: if the system kills this service under extreme memory pressure, it restarts
        // it (with a null intent) rather than leaving the connection down silently.
        return START_STICKY
    }

    override fun onDestroy() {
        client?.removeStateListener(stateListener)
        client = null
        super.onDestroy()
    }

    private fun updateNotification(state: PeerClient.State) {
        val nm = getSystemService(Context.NOTIFICATION_SERVICE) as NotificationManager
        nm.notify(NOTIFICATION_ID, notificationFor(state))
    }

    private fun notificationFor(state: PeerClient.State): Notification {
        val text = when (state) {
            PeerClient.State.CONNECTED -> "Connected to your PC"
            PeerClient.State.CONNECTING -> "Connecting to your PC…"
            PeerClient.State.RECONNECTING -> "Reconnecting to your PC…"
            PeerClient.State.REVOKED -> "Pairing was removed on the PC - open the app to pair again"
            PeerClient.State.STOPPED -> "Not connected"
        }
        return NotificationCompat.Builder(this, CHANNEL_ID)
            .setContentTitle("LinkSuite")
            .setContentText(text)
            .setSmallIcon(android.R.drawable.stat_sys_data_bluetooth)
            .setOngoing(true)
            .setOnlyAlertOnce(true)
            // This is an always-there status line, not something to alert on - keep it out of the
            // way (collapsed, silent) the way background-sync notifications normally behave.
            .setPriority(NotificationCompat.PRIORITY_MIN)
            .build()
    }

    private fun startForegroundCompat(notification: Notification) {
        // specialUse, not dataSync or connectedDevice:
        //  - dataSync-type foreground services are capped by Android 14+ to a running budget of a
        //    few hours per day, which is fine for a one-off transfer but would silently cut this
        //    connection off partway through the day - exactly what this service exists to avoid.
        //  - connectedDevice looks like the natural fit for "a connection to another device" but
        //    Android 14+ refuses startForeground() with that type unless the app also holds
        //    BLUETOOTH_CONNECT, NEARBY_WIFI_DEVICES or UWB_RANGING (or has a CompanionDeviceManager
        //    association) - none of which apply to a plain TLS socket to a paired PC, so it threw
        //    immediately and crashed the whole app the instant connect() tried to start this service.
        // specialUse has no running-time cap and no extra permission beyond declaring the subtype
        // property in the manifest, which is exactly what this (a persistent link that doesn't fit
        // any of the other categories) needs.
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            startForeground(NOTIFICATION_ID, notification, android.content.pm.ServiceInfo.FOREGROUND_SERVICE_TYPE_SPECIAL_USE)
        } else {
            startForeground(NOTIFICATION_ID, notification)
        }
    }

    private fun ensureChannel() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            (getSystemService(Context.NOTIFICATION_SERVICE) as NotificationManager).createNotificationChannel(
                NotificationChannel(CHANNEL_ID, "PC connection status", NotificationManager.IMPORTANCE_MIN)
            )
        }
    }
}
