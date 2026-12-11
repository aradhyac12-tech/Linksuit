package com.linksuite.app.plugins

import android.content.Context
import android.telephony.PhoneStateListener
import android.telephony.TelephonyManager
import com.linksuite.app.transport.PeerClient
import org.json.JSONObject

/** Reports phone call state to the PC so it can duck/mute PC audio automatically. */
class CallStateReporter(context: Context, private val client: PeerClient) {

    private val telephonyManager =
        context.getSystemService(Context.TELEPHONY_SERVICE) as TelephonyManager

    private val listener = object : PhoneStateListener() {
        override fun onCallStateChanged(state: Int, phoneNumber: String?) {
            val reported = when (state) {
                TelephonyManager.CALL_STATE_RINGING -> "ringing"
                TelephonyManager.CALL_STATE_OFFHOOK -> "active"
                else -> "idle"
            }
            client.send("call.state", JSONObject().put("state", reported))
        }
    }

    fun start() {
        @Suppress("DEPRECATION")
        telephonyManager.listen(listener, PhoneStateListener.LISTEN_CALL_STATE)
    }

    fun stop() {
        @Suppress("DEPRECATION")
        telephonyManager.listen(listener, PhoneStateListener.LISTEN_NONE)
    }
}
