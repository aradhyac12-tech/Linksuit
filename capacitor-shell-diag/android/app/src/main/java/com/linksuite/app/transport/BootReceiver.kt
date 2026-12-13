package com.linksuite.app.transport

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent

/**
 * Restarts the connection service after the phone reboots, if it's paired with a PC - otherwise the
 * "always connected" fix in LinkSuiteConnectionService would only hold until the next reboot, and
 * the user would have to remember to open the app once just to get reconnected.
 */
class BootReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        if (intent.action != Intent.ACTION_BOOT_COMPLETED) return
        if (PairingStore(context).getPairedPeer() != null) {
            LinkSuiteConnectionService.start(context)
        }
    }
}
