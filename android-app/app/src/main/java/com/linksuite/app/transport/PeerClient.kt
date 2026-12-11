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

    fun onMessage(typePrefix: String, handler: (JSONObject) -> Unit) {
        pluginHandlers[typePrefix] = handler
    }

    fun connect() {
        scope.launch {
            val peer = PairingStore(context).getPairedPeer() ?: return@launch
            try {
                val pinnedTrustManager = buildPinnedTrustManager(peer.certFingerprint)
                val sslContext = SSLContext.getInstance("TLS").apply {
                    init(null, arrayOf(pinnedTrustManager), null)
                }
                val factory: SSLSocketFactory = sslContext.socketFactory
                socket = factory.createSocket(peer.host, peer.port)
                writer = PrintWriter((socket as Socket).getOutputStream(), true)
                val reader = BufferedReader(InputStreamReader((socket as Socket).getInputStream()))

                var line: String?
                while (reader.readLine().also { line = it } != null) {
                    val envelope = JSONObject(line!!)
                    val prefix = envelope.getString("type").substringBefore(".")
                    pluginHandlers[prefix]?.invoke(envelope)
                }
            } catch (e: Exception) {
                // reconnect with backoff in the real build
            }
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
