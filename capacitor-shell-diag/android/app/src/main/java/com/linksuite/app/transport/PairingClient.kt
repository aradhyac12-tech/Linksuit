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
    data class Success(val deviceId: String, val certFingerprint: String) : PairingResult()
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

    suspend fun pair(host: String, port: Int, code: String): PairingResult = withContext(Dispatchers.IO) {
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
        val socket = sslContext.socketFactory.createSocket(host, port) as SSLSocket
        socket.soTimeout = 130_000 // slightly over the PC's 2-minute approval window

        val writer = PrintWriter(socket.outputStream, true)
        val reader = BufferedReader(InputStreamReader(socket.inputStream))

        val request = JSONObject()
            .put("type", "pair.request")
            .put("id", java.util.UUID.randomUUID().toString())
            .put("ts", System.currentTimeMillis())
            .put("payload", JSONObject().put("code", code).put("deviceName", Build.MODEL ?: "Android device"))
        writer.println(request.toString())

        val responseLine = try { reader.readLine() } catch (e: Exception) { null }
            ?: return@withContext PairingResult.Timeout

        val response = JSONObject(responseLine)
        socket.close()

        return@withContext when (response.getString("type")) {
            "pair.accept" -> PairingResult.Success(
                deviceId = response.getJSONObject("payload").getString("deviceId"),
                certFingerprint = capturedFingerprint // what we pin going forward
            )
            "pair.reject" -> PairingResult.Rejected(
                response.getJSONObject("payload").optString("reason", "Rejected")
            )
            else -> PairingResult.Rejected("Unexpected response")
        }
    }

    private fun sha256Fingerprint(cert: X509Certificate): String {
        val digest = java.security.MessageDigest.getInstance("SHA-256").digest(cert.encoded)
        return digest.joinToString("") { "%02X".format(it) }
    }
}
