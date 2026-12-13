package com.linksuite.app.transport

import android.util.Base64
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.withTimeoutOrNull
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.Response
import okhttp3.WebSocket
import okhttp3.WebSocketListener
import org.json.JSONObject
import java.security.MessageDigest
import java.util.UUID
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicInteger
import javax.crypto.Mac
import javax.crypto.spec.SecretKeySpec

/** Where remote (off-LAN) rendezvous happens: Supabase Realtime Broadcast only - no tables, nothing stored. */
object SignalingConfig {
    const val URL = "https://ynkztwyucjkkgtjkzuix.supabase.co"
    // Public client (anon) key by design; it grants no data access. Messages are HMAC-signed anyway.
    const val ANON_KEY =
        "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJpc3MiOiJzdXBhYmFzZSIsInJlZiI6Inlua3p0d3l1Y2pra2d0amt6dWl4Iiwicm9sZSI6ImFub24iLCJpYXQiOjE3OTQ0OTgzOTMsImV4cCI6MjExMDA3NDM5M30.JOuz9XKHLPhdf_Mupi7eD4-0AiR_2XZMx3MfXsu05AU"
}

/**
 * One signed signaling room with the paired PC. The PC stores SHA-256(token) as uppercase hex; we compute
 * the same value from our token and use it as the HMAC key, so only the paired phone and that PC can find
 * the room or forge messages. Envelope matches the PC's SignalingChannel:
 * { v, from, kind, sid, seq, ts, d, mac }, mac = HMAC(key, "v1|from|kind|sid|seq|ts|d").
 */
class SignalingClient(authToken: String, signingKeyOverride: String? = null) {
    /** Normally SHA-256(token) as uppercase hex; pairing-over-relay passes its own key ("pair:" + QR secret). */
    val key: String = signingKeyOverride ?: MessageDigest.getInstance("SHA-256")
        .digest(authToken.toByteArray(Charsets.UTF_8))
        .joinToString("") { "%02X".format(it) }
    private val topic = "realtime:" + roomFor(key)
    private val sid = UUID.randomUUID().toString().replace("-", "").substring(0, 12)
    private val seq = java.util.concurrent.atomic.AtomicLong(0)
    private val ref = AtomicInteger(0)
    private val http = OkHttpClient.Builder().readTimeout(0, TimeUnit.MILLISECONDS).pingInterval(20, TimeUnit.SECONDS).build()

    @Volatile private var ws: WebSocket? = null
    @Volatile private var onVerified: ((String, JSONObject) -> Unit)? = null

    /** Opens the room and returns once joined (or null on failure/timeout). */
    suspend fun open(timeoutMs: Long = 8_000, handler: (String, JSONObject) -> Unit): Boolean {
        onVerified = handler
        val joined = CompletableDeferred<Boolean>()
        val url = SignalingConfig.URL.replace("https://", "wss://").trimEnd('/') +
            "/realtime/v1/websocket?apikey=" + SignalingConfig.ANON_KEY + "&vsn=1.0.0"
        ws = http.newWebSocket(Request.Builder().url(url).build(), object : WebSocketListener() {
            override fun onOpen(webSocket: WebSocket, response: Response) {
                webSocket.send(
                    JSONObject()
                        .put("topic", topic).put("event", "phx_join")
                        .put("payload", JSONObject().put("config", JSONObject()
                            .put("broadcast", JSONObject().put("self", false).put("ack", false))
                            .put("presence", JSONObject().put("key", ""))
                            .put("private", false)))
                        .put("ref", ref.incrementAndGet().toString()).put("join_ref", "1").toString()
                )
            }

            override fun onMessage(webSocket: WebSocket, text: String) {
                try {
                    val f = JSONObject(text)
                    val ev = f.optString("event")
                    if (ev == "phx_reply" && f.optString("topic") == topic) {
                        joined.complete(f.optJSONObject("payload")?.optString("status") == "ok")
                    } else if (ev == "broadcast" && f.optString("topic") == topic) {
                        handleBroadcast(f.getJSONObject("payload"))
                    }
                } catch (_: Exception) { /* ignore malformed frames */ }
            }

            override fun onFailure(webSocket: WebSocket, t: Throwable, response: Response?) { joined.complete(false) }
            override fun onClosed(webSocket: WebSocket, code: Int, reason: String) { joined.complete(false) }
        })
        // keep the Phoenix connection alive while the test runs
        return withTimeoutOrNull(timeoutMs) { joined.await() } ?: false
    }

    private fun handleBroadcast(outer: JSONObject) {
        if (outer.optString("event") != "sig") return
        val m = outer.optJSONObject("payload") ?: return
        val from = m.optString("from"); val kind = m.optString("kind"); val s = m.optString("sid")
        val seqN = m.optLong("seq"); val ts = m.optLong("ts"); val d = m.optString("d"); val mac = m.optString("mac")
        if (from != "pc" || kind.isEmpty() || mac.isEmpty()) return
        if (!MessageDigest.isEqual(mac.toByteArray(), mac(from, kind, s, seqN, ts, d).toByteArray())) return
        if (Math.abs(System.currentTimeMillis() - ts) > 120_000) return
        onVerified?.invoke(kind, if (d.isEmpty()) JSONObject() else JSONObject(d))
    }

    fun send(kind: String, data: JSONObject) {
        val n = seq.incrementAndGet()
        val ts = System.currentTimeMillis()
        val d = data.toString()
        val msg = JSONObject().put("v", 1).put("from", "phone").put("kind", kind).put("sid", sid)
            .put("seq", n).put("ts", ts).put("d", d).put("mac", mac("phone", kind, sid, n, ts, d))
        ws?.send(
            JSONObject().put("topic", topic).put("event", "broadcast")
                .put("payload", JSONObject().put("type", "broadcast").put("event", "sig").put("payload", msg))
                .put("ref", ref.incrementAndGet().toString()).toString()
        )
    }

    fun close() {
        try { ws?.close(1000, null) } catch (_: Exception) {}
        http.dispatcher.executorService.shutdown()
    }

    private fun mac(from: String, kind: String, s: String, n: Long, ts: Long, d: String): String =
        b64url(hmac("v1|$from|$kind|$s|$n|$ts|$d"))

    private fun hmac(text: String): ByteArray = hmac(key, text)

    companion object {
        private fun hmac(key: String, text: String): ByteArray {
            val m = Mac.getInstance("HmacSHA256")
            m.init(SecretKeySpec(key.toByteArray(Charsets.UTF_8), "HmacSHA256"))
            return m.doFinal(text.toByteArray(Charsets.UTF_8))
        }

        private fun b64url(b: ByteArray): String =
            Base64.encodeToString(b, Base64.URL_SAFE or Base64.NO_PADDING or Base64.NO_WRAP)

        fun roomFor(key: String): String = "lnk-" + b64url(hmac(key, "linksuite-room-v1")).substring(0, 22)
    }
}
