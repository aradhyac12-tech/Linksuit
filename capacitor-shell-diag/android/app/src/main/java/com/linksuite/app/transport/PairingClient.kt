package com.linksuite.app.transport

import android.os.Build
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import org.json.JSONObject
import java.io.BufferedReader
import java.io.InputStreamReader
import java.io.PrintWriter
import java.net.Socket
import javax.net.ssl.*
import java.security.cert.X509Certificate

sealed class PairingResult {
    data class Success(val deviceId: String, val certFingerprint: String, val authToken: String, val host: String) : PairingResult()
    data class Rejected(val reason: String) : PairingResult()
    object Timeout : PairingResult()
}

/**
 * One-shot client used only during pairing. Accepts the server's
 * certificate WITHOUT pinning (there's nothing to pin yet — that's the
 * point of TOFU), captures its fingerprint, and sends pair.request. Once
 * pair.accept comes back, the fingerprint captured here is what gets
 * pinned for every future connection via PeerClient.
 */
class PairingClient {

    suspend fun pair(requestedHost: String, port: Int, code: String, altHosts: List<String> = emptyList(), relayKey: String = ""): PairingResult = withContext(Dispatchers.IO) {
        // The QR lists every LAN address of the PC; use the first one this phone can actually reach.
        val candidates = (listOf(requestedHost) + altHosts).filter { it.isNotBlank() }.distinct()
        val host = HostProbe.firstReachable(candidates, port)
        if (host == null) {
            val msg = "Couldn't reach the PC at ${candidates.joinToString(", ")} (port $port). " +
                "Check the phone is on the same Wi-Fi as the PC and that the Windows Firewall allows LinkSuite on Private networks."
            // Typically the router isolates Wi-Fi clients: pair through Supabase instead (QR carries the relay secret).
            if (relayKey.isBlank()) return@withContext PairingResult.Rejected(msg)
            val viaRelay = RelayPairing.pair(relayKey, code, requestedHost)
            return@withContext if (viaRelay is PairingResult.Rejected && viaRelay.reason.startsWith("Couldn't"))
                PairingResult.Rejected("$msg Also couldn't reach the PC through the internet relay: ${viaRelay.reason}")
            else viaRelay
        }
        // Everything below can throw for reasons that have nothing to do
        // with pairing logic - the PC not listening yet, a wrong/stale
        // port, a dropped connection mid-handshake, a connect timeout. None
        // of that was ever caught: an uncaught exception inside a launched
        // coroutine crashes the whole app, which is exactly what happened
        // when scanning a QR code while the PC side was unreachable (e.g.
        // mid-restart after its own port-binding crash) - the scan itself
        // worked, pairing threw, and the app died with "keeps stopping"
        // right after. Every real failure now becomes a Rejected result
        // instead of a crash.
        try {
            var capturedFingerprint = ""
            val trustManager = object : X509TrustManager {
                override fun checkClientTrusted(chain: Array<out X509Certificate>?, authType: String?) {}
                override fun checkServerTrusted(chain: Array<out X509Certificate>?, authType: String?) {
                    val cert = chain?.firstOrNull() ?: throw SecurityException("No server certificate")
                    capturedFingerprint = sha256Fingerprint(cert)
                    // Intentionally not validated against anything yet — first pairing is TOFU.
                    // The user visually confirms the device name on the PC's own approval dialog.
                }
                override fun getAcceptedIssuers(): Array<X509Certificate> = arrayOf()
            }

            val sslContext = SSLContext.getInstance("TLS").apply { init(null, arrayOf(trustManager), null) }
            val socket = sslContext.socketFactory.createSocket() as SSLSocket
            try {
                socket.connect(java.net.InetSocketAddress(host, port), 10_000) // don't hang forever on an unreachable/wrong host
            } catch (e: java.net.SocketTimeoutException) {
                // Never reached the PC at all - that is NOT "approve it on the PC", so say what it really is.
                return@withContext PairingResult.Rejected(
                    "Couldn't reach $host:$port (no answer in 10 s). Check the phone is on the same Wi-Fi as the PC and that the Windows Firewall allows LinkSuite on Private networks."
                )
            }
            socket.soTimeout = 150_000 // comfortably over the PC's 2-minute approval window
            socket.use {
                val writer = PrintWriter(it.outputStream, true)
                val reader = BufferedReader(InputStreamReader(it.inputStream))

                val request = JSONObject()
                    .put("type", "pair.request")
                    .put("id", java.util.UUID.randomUUID().toString())
                    .put("ts", System.currentTimeMillis())
                    .put("payload", JSONObject().put("code", code).put("deviceName", Build.MODEL ?: "Android device"))
                writer.println(request.toString())

                val responseLine = try {
                    reader.readLine()
                } catch (e: java.net.SocketTimeoutException) {
                    return@withContext PairingResult.Timeout
                } catch (e: Exception) {
                    null
                } ?: return@withContext PairingResult.Rejected(
                    "The PC closed the connection before answering. Make sure the QR code on the PC is current (it refreshes every 2 minutes), then scan again."
                )

                val response = JSONObject(responseLine)

                return@withContext when (response.getString("type")) {
                    "pair.accept" -> {
                        val payload = response.getJSONObject("payload")
                        PairingResult.Success(
                            deviceId = payload.getString("deviceId"),
                            certFingerprint = capturedFingerprint, // what we pin going forward
                            authToken = payload.optString("authToken", ""), // permanent credential for every future connection
                            host = host
                        )
                    }
                    "pair.reject" -> PairingResult.Rejected(
                        response.getJSONObject("payload").optString("reason", "Rejected")
                    )
                    else -> PairingResult.Rejected("Unexpected response")
                }
            }
        } catch (e: java.net.ConnectException) {
            PairingResult.Rejected("Couldn't connect to $host:$port - check the PC's LinkSuite service is running")
        } catch (e: java.net.SocketTimeoutException) {
            PairingResult.Timeout
        } catch (e: Exception) {
            PairingResult.Rejected("Connection failed: ${e.message ?: e.javaClass.simpleName}")
        }
    }

    private fun sha256Fingerprint(cert: X509Certificate): String {
        val digest = java.security.MessageDigest.getInstance("SHA-256").digest(cert.encoded)
        return digest.joinToString("") { "%02X".format(it) }
    }
}
