package com.linksuite.app.transport

import android.content.Context

data class PairedPeer(
    val deviceId: String,
    val host: String,
    val port: Int,
    val certFingerprint: String,
    /** Permanent credential issued by the PC at pairing time. Never expires; only "forget" removes it. */
    val authToken: String = "",
    /** Other LAN addresses the PC advertised at pairing time; tried when [host] stops answering. */
    val altHosts: List<String> = emptyList()
)

/** Stores the one pinned PC peer. No Windows credential is ever stored here. */
class PairingStore(context: Context) {
    private val prefs = context.getSharedPreferences("linksuite_pairing", Context.MODE_PRIVATE)

    fun getPairedPeer(): PairedPeer? {
        val deviceId = prefs.getString("deviceId", null) ?: return null
        return PairedPeer(
            deviceId = deviceId,
            host = prefs.getString("host", "")!!,
            port = prefs.getInt("port", 52122),
            certFingerprint = prefs.getString("certFingerprint", "")!!,
            authToken = prefs.getString("authToken", "")!!,
            altHosts = (prefs.getString("altHosts", "") ?: "").split(",").filter { it.isNotBlank() }
        )
    }

    fun savePeer(peer: PairedPeer) {
        prefs.edit()
            .putString("deviceId", peer.deviceId)
            .putString("host", peer.host)
            .putInt("port", peer.port)
            .putString("certFingerprint", peer.certFingerprint)
            .putString("authToken", peer.authToken)
            .putString("altHosts", peer.altHosts.joinToString(","))
            .apply()
    }

    /** ICE servers (STUN/TURN) the PC advertised in its last auth.ok, as a JSON array string. */
    fun getIceServers(): String = prefs.getString("iceServers", "") ?: ""

    fun saveIceServers(json: String) { prefs.edit().putString("iceServers", json).apply() }

    fun clear() = prefs.edit().clear().apply()
}
