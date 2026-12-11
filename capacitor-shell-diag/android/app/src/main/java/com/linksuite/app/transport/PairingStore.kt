package com.linksuite.app.transport

import android.content.Context

data class PairedPeer(val deviceId: String, val host: String, val port: Int, val certFingerprint: String)

/** Stores the one pinned PC peer. No Windows credential is ever stored here. */
class PairingStore(context: Context) {
    private val prefs = context.getSharedPreferences("linksuite_pairing", Context.MODE_PRIVATE)

    fun getPairedPeer(): PairedPeer? {
        val deviceId = prefs.getString("deviceId", null) ?: return null
        return PairedPeer(
            deviceId = deviceId,
            host = prefs.getString("host", "")!!,
            port = prefs.getInt("port", 52122),
            certFingerprint = prefs.getString("certFingerprint", "")!!
        )
    }

    fun savePeer(peer: PairedPeer) {
        prefs.edit()
            .putString("deviceId", peer.deviceId)
            .putString("host", peer.host)
            .putInt("port", peer.port)
            .putString("certFingerprint", peer.certFingerprint)
            .apply()
    }

    fun clear() = prefs.edit().clear().apply()
}
