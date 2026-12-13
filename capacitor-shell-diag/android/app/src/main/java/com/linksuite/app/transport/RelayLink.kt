package com.linksuite.app.transport

import android.util.Base64
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeoutOrNull
import org.json.JSONObject
import java.io.InputStream
import java.io.OutputStream
import java.net.SocketTimeoutException
import java.nio.ByteBuffer
import java.util.UUID
import java.util.concurrent.LinkedBlockingQueue
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicLong
import javax.crypto.Cipher
import javax.crypto.Mac
import javax.crypto.spec.GCMParameterSpec
import javax.crypto.spec.SecretKeySpec

/**
 * Last-resort remote transport: the same byte-stream protocol tunnelled through the signed Supabase Broadcast
 * room, end-to-end encrypted (AES-256-GCM, per-session key from HKDF) so Supabase only sees ciphertext.
 * Used when no WebRTC connection (direct or TURN) can be established. Slower than WebRTC: fine for clipboard,
 * commands and small files; large transfers are throttled to stay inside Supabase Realtime's message limits.
 * Mirrors the PC's RelayStream: direction 1 = phone->PC, 2 = PC->phone, counters strictly in order.
 */
class RelayLink(authToken: String) {
    private val sig = SignalingClient(authToken)
    private val rid = UUID.randomUUID().toString().replace("-", "").substring(0, 12)
    private val sessionKey: ByteArray = hkdf(sig.key.toByteArray(Charsets.UTF_8), "linksuite-relay-v1|$rid")
    private val rx = LinkedBlockingQueue<ByteArray>()
    private val eof = ByteArray(0)
    private val txN = AtomicLong(0)
    @Volatile private var rxN = 0L
    @Volatile private var closed = false

    suspend fun connect(timeoutMs: Long = 15_000): RtcLink.Streams? = withContext(Dispatchers.IO) {
        val ready = CompletableDeferred<Boolean>()
        val joined = sig.open { kind, data ->
            if (data.optString("rid") != rid) return@open
            when (kind) {
                "relay-ready" -> ready.complete(true)
                "rly-close" -> { rx.offer(eof); closed = true }
                "rly" -> onData(data)
            }
        }
        if (!joined) { close(); return@withContext null }
        sig.send("relay-open", JSONObject().put("rid", rid))
        val ok = withTimeoutOrNull(timeoutMs) { ready.await() } ?: false
        if (!ok) { close(); return@withContext null }

        RtcLink.Streams(
            input = object : InputStream() {
                private var cur = ByteArray(0)
                private var pos = 0
                override fun read(): Int {
                    val one = ByteArray(1)
                    return if (read(one, 0, 1) <= 0) -1 else one[0].toInt() and 0xFF
                }
                override fun read(b: ByteArray, off: Int, len: Int): Int {
                    while (pos >= cur.size) {
                        val next = rx.poll(45, TimeUnit.SECONDS) ?: throw SocketTimeoutException("relay silent")
                        if (next.isEmpty()) return -1
                        cur = next; pos = 0
                    }
                    val n = minOf(len, cur.size - pos)
                    System.arraycopy(cur, pos, b, off, n)
                    pos += n
                    return n
                }
            },
            output = object : OutputStream() {
                override fun write(b: Int) = write(byteArrayOf(b.toByte()), 0, 1)
                @Synchronized
                override fun write(b: ByteArray, off: Int, len: Int) {
                    var o = off
                    val end = off + len
                    while (o < end) {
                        if (closed) throw java.io.IOException("relay closed")
                        val n = minOf(CHUNK, end - o)
                        val c = txN.incrementAndGet()
                        val enc = crypt(Cipher.ENCRYPT_MODE, 1, c, b.copyOfRange(o, o + n))
                        sig.send("rly", JSONObject().put("rid", rid).put("n", c)
                            .put("c", Base64.encodeToString(enc, Base64.NO_WRAP)))
                        o += n
                        Thread.sleep(PACE_MS)
                    }
                }
            },
            close = { close() }
        )
    }

    private fun onData(d: JSONObject) {
        val n = d.optLong("n")
        if (n <= rxN) return
        if (n != rxN + 1) { rx.offer(eof); close(); return }   // a lost message would corrupt the stream
        val plain = try {
            crypt(Cipher.DECRYPT_MODE, 2, n, Base64.decode(d.optString("c"), Base64.DEFAULT))
        } catch (e: Exception) { rx.offer(eof); close(); return }
        rxN = n
        rx.offer(plain)
    }

    private fun crypt(mode: Int, dir: Int, n: Long, data: ByteArray): ByteArray {
        val nonce = ByteBuffer.allocate(12).put(dir.toByte()).putLong(n).array()
        val c = Cipher.getInstance("AES/GCM/NoPadding")
        c.init(mode, SecretKeySpec(sessionKey, "AES"), GCMParameterSpec(128, nonce))
        c.updateAAD(rid.toByteArray(Charsets.UTF_8))
        return c.doFinal(data)
    }

    fun close() {
        val wasClosed = closed
        closed = true
        rx.offer(eof)
        if (!wasClosed) runCatching { sig.send("rly-close", JSONObject().put("rid", rid)) }
        runCatching { sig.close() }
    }

    companion object {
        private const val CHUNK = 12_000
        private const val PACE_MS = 12L

        /** HKDF-SHA256, 32 bytes, zero salt - identical to .NET HKDF.DeriveKey(salt: null). */
        private fun hkdf(ikm: ByteArray, info: String): ByteArray {
            val m = Mac.getInstance("HmacSHA256")
            m.init(SecretKeySpec(ByteArray(32), "HmacSHA256"))
            val prk = m.doFinal(ikm)
            m.init(SecretKeySpec(prk, "HmacSHA256"))
            m.update(info.toByteArray(Charsets.UTF_8))
            m.update(1.toByte())
            return m.doFinal()
        }
    }
}
