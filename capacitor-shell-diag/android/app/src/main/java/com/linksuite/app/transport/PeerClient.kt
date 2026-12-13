package com.linksuite.app.transport

import android.content.Context
import kotlinx.coroutines.*
import org.json.JSONObject
import java.io.BufferedReader
import java.io.InputStreamReader
import java.io.PrintWriter
import java.net.Socket
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLSocketFactory
import javax.net.ssl.TrustManager
import javax.net.ssl.X509TrustManager
import java.security.cert.X509Certificate

/**
 * TLS client connecting to the paired PC. Certificate pinning is enforced
 * against the fingerprint captured during pairing (see PairingManager) —
 * this is NOT a "trust everything" TrustManager in the real build.
 */
class PeerClient(private val context: Context) {

    private val scope = CoroutineScope(Dispatchers.IO + SupervisorJob())
    private var socket: Socket? = null
    private var writer: PrintWriter? = null
    private val pluginHandlers = mutableMapOf<String, (JSONObject) -> Unit>()

    // Pairing itself is permanent (PairingStore has no expiry, and the PC
    // honors pair.resume forever - see LinkServerHost.cs). This flag only
    // controls whether a DROPPED CONNECTION (wifi blip, PC sleep/wake, app
    // backgrounded) should keep trying to come back on its own; it has
    // nothing to do with the pairing itself ever expiring. Only an explicit
    // disconnect() (user action) turns it off.
    @Volatile private var shouldStayConnected = false

    fun onMessage(typePrefix: String, handler: (JSONObject) -> Unit) {
        pluginHandlers[typePrefix] = handler
    }

    fun connect() {
        shouldStayConnected = true
        scope.launch { connectLoop() }
    }

    private suspend fun connectLoop() {
        val peer = PairingStore(context).getPairedPeer() ?: return
        var backoffMs = 2_000L
        while (shouldStayConnected) {
            try {
                val pinnedTrustManager = buildPinnedTrustManager(peer.certFingerprint)
                val sslContext = SSLContext.getInstance("TLS").apply {
                    init(null, arrayOf(pinnedTrustManager), null)
                }
                val factory: SSLSocketFactory = sslContext.socketFactory
                val s = factory.createSocket() as Socket
                s.connect(java.net.InetSocketAddress(peer.host, peer.port), 10_000)
                socket = s
                writer = PrintWriter(s.getOutputStream(), true)
                val reader = BufferedReader(InputStreamReader(s.getInputStream()))

                backoffMs = 2_000L // a successful connect resets the backoff

                // Pairing is permanent: this device was already approved once
                // (pair.request, which needed the code + tray click) and
                // never needs to be approved again. pair.resume just tells
                // the PC "it's me again" using the deviceId it issued back
                // then - no code, no approval, no expiry.
                send("pair.resume", JSONObject().put("deviceId", peer.deviceId))

                var line: String?
                while (reader.readLine().also { line = it } != null) {
                    val envelope = JSONObject(line!!)
                    val prefix = envelope.getString("type").substringBefore(".")
                    pluginHandlers[prefix]?.invoke(envelope)
                }
            } catch (e: Exception) {
                // Connection dropped or never came up - fall through to the
                // backoff-and-retry below, unless the user explicitly
                // disconnected while we were trying.
            }
            socket = null
            writer = null
            if (!shouldStayConnected) break
            delay(backoffMs)
            backoffMs = (backoffMs * 2).coerceAtMost(30_000L)
        }
    }

    /** @return the envelope id used — callers that need to correlate a reply (e.g. file transfers) should capture it. */
    fun send(type: String, payload: JSONObject, id: String = java.util.UUID.randomUUID().toString()): String {
        val envelope = JSONObject()
            .put("type", type)
            .put("id", id)
            .put("ts", System.currentTimeMillis())
            .put("payload", payload)
        writer?.println(envelope.toString())
        return id
    }

    fun disconnect() {
        shouldStayConnected = false
        scope.cancel()
        socket?.close()
    }

    private fun buildPinnedTrustManager(expectedFingerprint: String): X509TrustManager =
        object : X509TrustManager {
            override fun checkClientTrusted(chain: Array<out X509Certificate>?, authType: String?) {}
            override fun checkServerTrusted(chain: Array<out X509Certificate>?, authType: String?) {
                val cert = chain?.firstOrNull() ?: throw SecurityException("No server certificate")
                val fingerprint = sha256Fingerprint(cert)
                if (!fingerprint.equals(expectedFingerprint, ignoreCase = true)) {
                    throw SecurityException("Certificate fingerprint mismatch — refusing connection")
                }
            }
            override fun getAcceptedIssuers(): Array<X509Certificate> = arrayOf()
        }

    private fun sha256Fingerprint(cert: X509Certificate): String {
        val digest = java.security.MessageDigest.getInstance("SHA-256").digest(cert.encoded)
        return digest.joinToString("") { "%02X".format(it) }
    }
}
