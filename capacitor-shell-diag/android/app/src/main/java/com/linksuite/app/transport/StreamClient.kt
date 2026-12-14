package com.linksuite.app.transport

import kotlinx.coroutines.*
import java.io.OutputStream
import java.security.cert.X509Certificate
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLSocket
import javax.net.ssl.X509TrustManager

enum class StreamFrameType(val value: Int) { WEBCAM_JPEG(1), MIC_OPUS(2), MIC_PCM(3), SCREEN_JPEG(4) }

/**
 * Connects to the PC's dedicated binary stream port (docs/PROTOCOL.md
 * "Binary stream channel"), presents the one-time token, then reads
 * length-prefixed frames: [len:4][type:1][payload]. Used by both the
 * webcam viewer and the mic playback path so neither clogs the JSON
 * control connection.
 */
class StreamClient(
    private val host: String,
    private val port: Int,
    private val token: String,
    private val expectedFingerprint: String,
    private val onFrame: (StreamFrameType, ByteArray) -> Unit
) {
    private val scope = CoroutineScope(Dispatchers.IO + SupervisorJob())
    private var socket: SSLSocket? = null
    private var running = false

    fun start() {
        running = true
        scope.launch {
            try {
                val trustManager = pinnedTrustManager(expectedFingerprint)
                val sslContext = SSLContext.getInstance("TLS").apply { init(null, arrayOf(trustManager), null) }
                val s = sslContext.socketFactory.createSocket(host, port) as SSLSocket
                socket = s

                val out: OutputStream = s.outputStream
                out.write("TOKEN:$token\n".toByteArray())
                out.flush()

                val input = s.inputStream
                val header = ByteArray(5)
                while (running) {
                    if (!readFully(input, header, 5)) break
                    val len = ((header[0].toInt() and 0xFF) shl 24) or
                        ((header[1].toInt() and 0xFF) shl 16) or
                        ((header[2].toInt() and 0xFF) shl 8) or
                        (header[3].toInt() and 0xFF)
                    val type = header[4].toInt() and 0xFF
                    val payload = ByteArray(len - 1)
                    if (!readFully(input, payload, payload.size)) break

                    val frameType = StreamFrameType.values().firstOrNull { it.value == type } ?: continue
                    onFrame(frameType, payload)
                }
            } catch (e: Exception) {
                // connection ended / stream stopped — nothing to do, caller already
                // knows via its own webcam.stop / audio.mic.stop lifecycle.
            }
        }
    }

    private fun readFully(input: java.io.InputStream, buffer: ByteArray, size: Int): Boolean {
        var offset = 0
        while (offset < size) {
            val read = input.read(buffer, offset, size - offset)
            if (read == -1) return false
            offset += read
        }
        return true
    }

    fun stop() {
        running = false
        scope.cancel()
        socket?.close()
    }

    private fun pinnedTrustManager(expected: String): X509TrustManager = object : X509TrustManager {
        override fun checkClientTrusted(chain: Array<out X509Certificate>?, authType: String?) {}
        override fun checkServerTrusted(chain: Array<out X509Certificate>?, authType: String?) {
            val cert = chain?.firstOrNull() ?: throw SecurityException("No server certificate")
            val fingerprint = java.security.MessageDigest.getInstance("SHA-256")
                .digest(cert.encoded).joinToString("") { "%02X".format(it) }
            if (!fingerprint.equals(expected, ignoreCase = true)) {
                throw SecurityException("Stream certificate fingerprint mismatch — refusing connection")
            }
        }
        override fun getAcceptedIssuers(): Array<X509Certificate> = arrayOf()
    }
}
