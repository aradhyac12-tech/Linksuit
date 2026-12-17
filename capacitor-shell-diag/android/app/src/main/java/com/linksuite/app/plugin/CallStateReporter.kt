package com.linksuite.app.plugin

import android.Manifest
import android.content.Context
import android.content.pm.PackageManager
import android.telephony.PhoneStateListener
import android.telephony.TelephonyManager
import androidx.core.content.ContextCompat
import com.linksuite.app.transport.PeerClient
import org.json.JSONObject

/** Reports phone call state to the PC so it can duck/mute PC audio automatically. */
class CallStateReporter(context: Context, private val client: PeerClient) {

    private val appContext = context
    private val telephonyManager =
        context.getSystemService(Context.TELEPHONY_SERVICE) as TelephonyManager

    private val listener = object : PhoneStateListener() {
        override fun onCallStateChanged(state: Int, phoneNumber: String?) {
            val reported = when (state) {
                TelephonyManager.CALL_STATE_RINGING -> "ringing"
                TelephonyManager.CALL_STATE_OFFHOOK -> "active"
                else -> "idle"
            }
            // listen() calls this back on whichever thread registered the listener (no Looper was
            // passed), which for CallStateReporter is the main thread - and client.send() is a
            // blocking socket write, so calling it straight from here throws
            // NetworkOnMainThreadException and crashes the app. This went unnoticed until call-state
            // reporting started automatically (previously it was only ever reached via a manual button
            // tap in a real call, never exercised by CI): listen() also invokes this once immediately
            // with the *current* state right after registration, so the crash was waiting to happen on
            // the very first phone to turn this on. Hop to a background thread for the actual send.
            Thread {
                try {
                    client.send("call.state", JSONObject().put("state", reported))
                } catch (e: Exception) {
                    android.util.Log.w("CallStateReporter", "Failed to report call state: ${e.message}", e)
                }
            }.start()
        }
    }

    fun start() {
        // READ_PHONE_STATE is a dangerous (runtime) permission on API 23+, not
        // just a manifest declaration — listen() throws SecurityException
        // immediately if it hasn't been granted, which otherwise crash-loops
        // the whole foreground service on every app launch. Call-aware
        // auto-mute is a nice-to-have, not core to the app, so degrade
        // silently rather than take the service down with it.
        if (ContextCompat.checkSelfPermission(appContext, Manifest.permission.READ_PHONE_STATE)
            != PackageManager.PERMISSION_GRANTED
        ) {
            return
        }
        try {
            @Suppress("DEPRECATION")
            telephonyManager.listen(listener, PhoneStateListener.LISTEN_CALL_STATE)
        } catch (_: SecurityException) {
            // Permission revoked between the check and the call (e.g. user
            // flipped it in Settings) — same deal, just skip call-state reporting.
        }
    }

    fun stop() {
        @Suppress("DEPRECATION")
        runCatching { telephonyManager.listen(listener, PhoneStateListener.LISTEN_NONE) }
    }
}
