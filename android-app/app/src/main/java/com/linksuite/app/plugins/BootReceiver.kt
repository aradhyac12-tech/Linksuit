package com.linksuite.app.plugins

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import androidx.core.content.ContextCompat
import com.linksuite.app.transport.LinkForegroundService

/** Starts the (visible, notification-bearing) foreground service after boot. */
class BootReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        if (intent.action == Intent.ACTION_BOOT_COMPLETED) {
            ContextCompat.startForegroundService(context, Intent(context, LinkForegroundService::class.java))
        }
    }
}
