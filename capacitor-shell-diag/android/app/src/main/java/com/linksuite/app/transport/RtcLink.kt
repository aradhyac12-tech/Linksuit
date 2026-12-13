package com.linksuite.app.transport

import android.content.Context
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeoutOrNull
import org.json.JSONObject
import org.webrtc.DataChannel
import org.webrtc.IceCandidate
import org.webrtc.MediaConstraints
import org.webrtc.MediaStream
import org.webrtc.PeerConnection
import org.webrtc.PeerConnectionFactory
import org.webrtc.RtpReceiver
import org.webrtc.SdpObserver
import org.webrtc.SessionDescription
import java.io.InputStream
import java.io.OutputStream
import java.net.SocketTimeoutException
import java.nio.ByteBuffer
import java.util.UUID
import java.util.concurrent.LinkedBlockingQueue
import java.util.concurrent.TimeUnit

/**
 * Remote (off-LAN) transport: a WebRTC data channel to the paired PC, set up through the signed signaling
 * room ([SignalingClient]). It is exposed as a plain byte stream, so PeerClient runs the exact same
 * newline-delimited protocol over it as over the LAN TLS socket. The SDP (which carries the DTLS
 * fingerprint) travels inside HMAC-signed signaling messages, so only the paired PC can answer.
 * The phone always initiates; the PC answers.
 */
class RtcLink(private val context: Context, private val authToken: String, private val iceServersJson: String = "") {

    class Streams(val input: InputStream, val output: OutputStream, val close: () -> Unit)

    private val rx = LinkedBlockingQueue<ByteArray>()
    private val eof = ByteArray(0)
    private val lock = Any()

    @Volatile private var closed = false
    private var pc: PeerConnection? = null
    private var dc: DataChannel? = null
    private var signaling: SignalingClient? = null

    /** @return streams once the data channel is open, or null if it could not be established in time. */
    suspend fun connect(timeoutMs: Long = 25_000): Streams? = withContext(Dispatchers.IO) {
        ensureFactory(context)
        val rid = UUID.randomUUID().toString().replace("-", "").substring(0, 12)
        val sig = SignalingClient(authToken)
        signaling = sig
        val opened = CompletableDeferred<Boolean>()
        val pendingIce = mutableListOf<IceCandidate>()
        var remoteSet = false

        val iceServers = buildIceServers()
        val config = PeerConnection.RTCConfiguration(iceServers)

        val peer = factory!!.createPeerConnection(config, object : PeerConnection.Observer {
            override fun onIceCandidate(c: IceCandidate) {
                sig.send("ice", JSONObject().put("rid", rid).put("candidate", c.sdp)
                    .put("sdpMid", c.sdpMid).put("sdpMLineIndex", c.sdpMLineIndex))
            }
            override fun onConnectionChange(s: PeerConnection.PeerConnectionState) {
                if (s == PeerConnection.PeerConnectionState.FAILED || s == PeerConnection.PeerConnectionState.CLOSED ||
                    s == PeerConnection.PeerConnectionState.DISCONNECTED) {
                    rx.offer(eof); opened.complete(false)
                }
            }
            override fun onSignalingChange(s: PeerConnection.SignalingState) {}
            override fun onIceConnectionChange(s: PeerConnection.IceConnectionState) {}
            override fun onIceConnectionReceivingChange(r: Boolean) {}
            override fun onIceGatheringChange(s: PeerConnection.IceGatheringState) {}
            override fun onIceCandidatesRemoved(c: Array<out IceCandidate>) {}
            override fun onAddStream(s: MediaStream) {}
            override fun onRemoveStream(s: MediaStream) {}
            override fun onDataChannel(d: DataChannel) {}
            override fun onRenegotiationNeeded() {}
            override fun onAddTrack(r: RtpReceiver, s: Array<out MediaStream>) {}
        }) ?: return@withContext null
        pc = peer

        val channel = peer.createDataChannel("ls", DataChannel.Init().apply { ordered = true })
        dc = channel
        channel.registerObserver(object : DataChannel.Observer {
            override fun onBufferedAmountChange(previous: Long) {}
            override fun onStateChange() {
                when (channel.state()) {
                    DataChannel.State.OPEN -> opened.complete(true)
                    DataChannel.State.CLOSED, DataChannel.State.CLOSING -> { rx.offer(eof); opened.complete(false) }
                    else -> {}
                }
            }
            override fun onMessage(buffer: DataChannel.Buffer) {
                val bytes = ByteArray(buffer.data.remaining())
                buffer.data.get(bytes)
                rx.offer(bytes)
            }
        })

        val joined = sig.open { kind, data ->
            if (data.optString("rid") != rid) return@open
            when (kind) {
                "answer" -> peer.setRemoteDescription(object : SimpleSdp() {
                    override fun onSetSuccess() {
                        val drain: List<IceCandidate>
                        synchronized(lock) { remoteSet = true; drain = pendingIce.toList(); pendingIce.clear() }
                        drain.forEach { peer.addIceCandidate(it) }
                    }
                }, SessionDescription(SessionDescription.Type.ANSWER, data.optString("sdp")))
                "ice" -> {
                    val cand = data.optString("candidate")
                    if (cand.isNotEmpty()) {
                        val ice = IceCandidate(data.optString("sdpMid"), data.optInt("sdpMLineIndex", 0), cand)
                        val queue = synchronized(lock) { if (!remoteSet) { pendingIce.add(ice); true } else false }
                        if (!queue) peer.addIceCandidate(ice)
                    }
                }
            }
        }
        if (!joined) { close(); return@withContext null }

        peer.createOffer(object : SimpleSdp() {
            override fun onCreateSuccess(sdp: SessionDescription) {
                peer.setLocalDescription(object : SimpleSdp() {
                    override fun onSetSuccess() {
                        sig.send("offer", JSONObject().put("rid", rid).put("sdp", sdp.description))
                    }
                }, sdp)
            }
        }, MediaConstraints())

        val ok = withTimeoutOrNull(timeoutMs) { opened.await() } ?: false
        if (!ok || closed) { close(); return@withContext null }

        Streams(
            input = object : InputStream() {
                private var cur = ByteArray(0)
                private var pos = 0
                override fun read(): Int {
                    val one = ByteArray(1)
                    return if (read(one, 0, 1) <= 0) -1 else one[0].toInt() and 0xFF
                }
                override fun read(b: ByteArray, off: Int, len: Int): Int {
                    while (pos >= cur.size) {
                        // same contract as the LAN socket: 45 s of silence means the link is dead
                        val next = rx.poll(45, TimeUnit.SECONDS) ?: throw SocketTimeoutException("remote link silent")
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
                override fun write(b: ByteArray, off: Int, len: Int) {
                    var o = off
                    val end = off + len
                    while (o < end) {
                        val n = minOf(CHUNK, end - o)
                        // simple backpressure so big file transfers don't flood the channel's buffer
                        while (!closed && channel.bufferedAmount() > 1_000_000) Thread.sleep(10)
                        channel.send(DataChannel.Buffer(ByteBuffer.wrap(b.copyOfRange(o, o + n)), true))
                        o += n
                    }
                }
            },
            close = { close() }
        )
    }

    /** STUN/TURN list the PC sent in auth.ok; falls back to Google STUN if none has been received yet. */
    private fun buildIceServers(): List<PeerConnection.IceServer> {
        val out = mutableListOf<PeerConnection.IceServer>()
        runCatching {
            val arr = org.json.JSONArray(iceServersJson)
            for (i in 0 until arr.length()) {
                val o = arr.getJSONObject(i)
                val b = PeerConnection.IceServer.builder(o.getString("url"))
                if (o.has("username")) b.setUsername(o.getString("username"))
                if (o.has("credential")) b.setPassword(o.getString("credential"))
                out.add(b.createIceServer())
            }
        }
        if (out.isEmpty()) out.add(PeerConnection.IceServer.builder("stun:stun.l.google.com:19302").createIceServer())
        return out
    }

    fun close() {
        if (closed) return
        closed = true
        rx.offer(eof)
        runCatching { dc?.close() }
        runCatching { pc?.close() }
        runCatching { signaling?.close() }
    }

    private open class SimpleSdp : SdpObserver {
        override fun onCreateSuccess(sdp: SessionDescription) {}
        override fun onSetSuccess() {}
        override fun onCreateFailure(error: String?) {}
        override fun onSetFailure(error: String?) {}
    }

    companion object {
        private const val CHUNK = 16_000
        @Volatile private var factory: PeerConnectionFactory? = null

        @Synchronized
        private fun ensureFactory(context: Context) {
            if (factory != null) return
            PeerConnectionFactory.initialize(
                PeerConnectionFactory.InitializationOptions.builder(context.applicationContext).createInitializationOptions()
            )
            factory = PeerConnectionFactory.builder().createPeerConnectionFactory()
        }
    }
}
