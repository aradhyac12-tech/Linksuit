package com.linksuite.app.transport

import android.content.Context
import kotlinx.coroutines.*
import org.json.JSONObject
import java.io.BufferedOutputStream
import java.io.BufferedReader
import java.io.InputStreamReader
import java.io.PrintWriter
import java.net.InetSocketAddress
import java.net.SocketTimeoutException
import java.security.cert.X509Certificate
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLSocket
import javax.net.ssl.X509TrustManager

/**
 * Persistent TLS connection to the paired PC.
 *
 * Pairing is permanent: the PC's certificate fingerprint and a never-expiring auth token are stored
 * at pairing time, and this client re-presents them on every connection. There is no session
 * timeout. If the link drops for any reason (PC asleep or rebooting, Wi-Fi change, service restart)
 * it reconnects on its own with backoff, forever, until [disconnect] is called or the PC says it no
 * longer recognises this phone ("auth.reject").
 *
 * The live instance is a process-wide singleton (see [Companion.getShared]) owned by
 * LinkSuiteConnectionService, a foreground service that keeps it - and this class's own
 * `runForever` reconnect loop - running for as long as the phone is paired, independent of whether
 * LinkSuite Companion's UI (the Capacitor Activity/Plugin) is open at all. The plugin just attaches
 * its UI-facing onMessage/onStateChanged callbacks to whichever shared instance is currently live;
 * closing the app detaches the UI, not the connection.
 *
 * Certificate pinning is enforced against the fingerprint captured during pairing.
 */
class PeerClient(private val context: Context) {

    enum class State { CONNECTING, CONNECTED, RECONNECTING, REVOKED, STOPPED }

    private val scope = CoroutineScope(Dispatchers.IO + SupervisorJob())
    private val pluginHandlers = mutableMapOf<String, (JSONObject) -> Unit>()

    @Volatile private var socket: SSLSocket? = null
    @Volatile private var writer: PrintWriter? = null
    @Volatile private var stopped = false

    @Volatile var state: State = State.STOPPED
        private set

    /** Called (on a background thread) whenever [state] changes. */
    var onStateChanged: ((State) -> Unit)? = null

    /** How the current session reaches the PC; shown beside the status badge. */
    @Volatile var linkType: String = ""
        private set

    val isConnected: Boolean get() = state == State.CONNECTED

    // Set once connect() has actually launched the reconnect loop, so a second connect() call on an
    // already-running shared instance (see companion object below) doesn't start a duplicate loop
    // fighting over the same socket/writer fields. This is an AtomicBoolean, not a @Volatile var,
    // because LinkSuiteConnectionService.onStartCommand() and LinkSuitePlugin.beginConnect() can both
    // call connect() within milliseconds of each other on different threads at cold start - a plain
    // "if (started) return; started = true" is a check-then-act race: both callers can read `false`
    // before either writes `true`, launching TWO runForever() loops on the same instance. Those two
    // loops then fight forever over the shared socket/writer fields and the PC's "phone reconnected,
    // drop the zombie" logic (PeerServer.cs) kicks whichever loop's connection is older every time the
    // other (re)authenticates - a self-sustaining connect/kick/reconnect cycle that looks exactly like
    // "Connected" flapping to "Reconnecting" every couple of seconds forever, even on a perfectly
    // stable LAN, and explains commands silently failing (whichever loop's socket is mid-kill eats the
    // reply). compareAndSet makes only one caller ever win the race.
    private val started = java.util.concurrent.atomic.AtomicBoolean(false)
    val isRunning: Boolean get() = started.get() && !stopped

    // Secondary subscribers to state changes (LinkSuiteConnectionService uses this to drive its
    // persistent notification) that don't disturb the single onStateChanged slot the UI plugin uses.
    private val stateListeners = java.util.concurrent.CopyOnWriteArrayList<(State) -> Unit>()
    fun addStateListener(listener: (State) -> Unit) { stateListeners.add(listener) }
    fun removeStateListener(listener: (State) -> Unit) { stateListeners.remove(listener) }

    fun onMessage(typePrefix: String, handler: (JSONObject) -> Unit) {
        pluginHandlers[typePrefix] = handler
    }

    private val wake = kotlinx.coroutines.channels.Channel<Unit>(kotlinx.coroutines.channels.Channel.CONFLATED)
    private var netCallback: android.net.ConnectivityManager.NetworkCallback? = null

    fun connect() {
        stopped = false
        if (!started.compareAndSet(false, true)) return // already running (or the UI reattached to a
        // shared, live instance) - nothing to (re)start. compareAndSet is atomic, so of two callers
        // racing here (see the comment on `started` above), exactly one proceeds past this line.
        registerNetworkCallback()
        scope.launch { runForever() }
    }

    companion object {
        // The live connection, shared across Activity/Plugin instances so backgrounding or recreating
        // the app's Activity doesn't tear down and rebuild the TLS session - LinkSuiteConnectionService
        // keeps this instance (and its own coroutine scope, which isn't tied to any Activity) running
        // for as long as the phone is paired, independent of whether the app's UI is open at all.
        @Volatile private var shared: PeerClient? = null

        @Synchronized
        fun getShared(context: Context): PeerClient {
            val existing = shared
            if (existing != null && existing.state != State.STOPPED && existing.state != State.REVOKED) {
                return existing
            }
            val fresh = PeerClient(context.applicationContext)
            shared = fresh
            return fresh
        }

        /** Call when unpairing or explicitly disconnecting - the next getShared() starts clean. */
        @Synchronized
        fun clearShared() {
            shared = null
        }
    }

    private fun registerNetworkCallback() {
        if (netCallback != null) return
        try {
            val cm = context.getSystemService(Context.CONNECTIVITY_SERVICE) as android.net.ConnectivityManager
            val cb = object : android.net.ConnectivityManager.NetworkCallback() {
                override fun onAvailable(network: android.net.Network) { wake.trySend(Unit) }
                // Switching networks (phone's Wi-Fi joins a different network, or hands off to mobile
                // data) doesn't necessarily make the OS report the old LAN socket as broken right away -
                // TCP has no built-in way to notice "the local interface is just gone" other than
                // eventually timing out, and runOneConnection() only times out silence after 45 s
                // (soTimeout). Until then runForever() is sitting inside reader.readLine() on a socket
                // that can never produce another byte, which looks exactly like "stuck reconnecting"
                // even though it's really just stuck *waiting to notice*. Proactively closing the live
                // socket the moment the default network changes makes readLine() return immediately,
                // so the loop restarts (and re-probes the PC on whatever network is now active) within
                // a second or two instead of up to 45.
                override fun onLost(network: android.net.Network) {
                    runCatching { socket?.close() }
                    wake.trySend(Unit)
                }
            }
            cm.registerDefaultNetworkCallback(cb)
            netCallback = cb
        } catch (_: Exception) { /* best effort: backoff still retries on its own */ }
    }

    private fun unregisterNetworkCallback() {
        val cb = netCallback ?: return
        netCallback = null
        try {
            (context.getSystemService(Context.CONNECTIVITY_SERVICE) as android.net.ConnectivityManager).unregisterNetworkCallback(cb)
        } catch (_: Exception) {}
    }

    private fun setState(newState: State) {
        if (state == newState) return
        state = newState
        try { onStateChanged?.invoke(newState) } catch (_: Exception) {}
        stateListeners.forEach { listener -> try { listener(newState) } catch (_: Exception) {} }
    }

    private suspend fun runForever() {
        var backoffMs = 1_000L
        setState(State.CONNECTING)
        while (!stopped && scope.isActive) {
            val peer = PairingStore(context).getPairedPeer()
            if (peer == null) { setState(State.STOPPED); return }

            // Pick whichever of the PC's known LAN addresses answers right now (the PC's IP can change,
            // and it advertises several). Remember the winner so the next start tries it first.
            val known = listOf(peer.host) + peer.altHosts
            val reachable = HostProbe.firstReachable(known, peer.port)
            val usePeer = if (reachable != null && reachable != peer.host) {
                peer.copy(host = reachable, altHosts = known.filter { it != reachable }.distinct())
                    .also { PairingStore(context).savePeer(it) }
            } else peer

            val outcome = try {
                if (reachable != null || peer.authToken.isEmpty()) runOneConnection(usePeer)
                else runRemoteConnection(peer, known)
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                // The pinned certificate no longer matches (PC's LinkSuite data was reset): retrying
                // can never succeed, so surface it as "pair again" instead of looping forever.
                val pinFailed = e is javax.net.ssl.SSLHandshakeException &&
                    generateSequence<Throwable>(e) { it.cause }.any { it is SecurityException }
                if (pinFailed) Outcome.REVOKED else Outcome.DROPPED_BEFORE_AUTH
            }

            if (outcome == Outcome.REVOKED) { setState(State.REVOKED); return }
            if (stopped) break

            // A connection that authenticated and then dropped starts the backoff over;
            // one that never got going backs off further (max 30 s).
            backoffMs = if (outcome == Outcome.DROPPED_AFTER_AUTH) 1_000L else minOf(backoffMs * 2, 30_000L)
            setState(State.RECONNECTING)
            // Sleep out the backoff, but wake immediately when the phone's network changes
            // (e.g. joins the home Wi-Fi) so reconnecting doesn't wait up to 30 s.
            if (wake.tryReceive().isSuccess) backoffMs = 1_000L
            withTimeoutOrNull(backoffMs) { wake.receive(); backoffMs = 1_000L }
        }
        setState(State.STOPPED)
    }

    private enum class Outcome { DROPPED_BEFORE_AUTH, DROPPED_AFTER_AUTH, REVOKED }

    @Volatile private var remoteClose: (() -> Unit)? = null

    /**
     * No LAN address answered, so try the remote path: a WebRTC data channel set up through the signed
     * signaling room. While connected this way we keep checking for the PC on the LAN and, as soon as it
     * answers, drop the remote link so the loop reconnects over the (faster, direct) LAN.
     */
    private suspend fun runRemoteConnection(peer: PairedPeer, knownHosts: List<String>): Outcome = coroutineScope {
        // 1) direct/TURN WebRTC data channel; 2) if that cannot be established, tunnel through the Supabase room
        val link = RtcLink(context, peer.authToken, PairingStore(context).getIceServers())
        val viaRtc = link.connect(20_000)
        // With a TURN server configured, WebRTC may be relayed, so only claim P2P without one.
        linkType = if (viaRtc == null) "Cloud relay"
            else if (PairingStore(context).getIceServers().contains("turn:")) "WebRTC"
            else "P2P (WebRTC)"
        val streams = viaRtc
            ?: RelayLink(peer.authToken).connect()
            ?: return@coroutineScope Outcome.DROPPED_BEFORE_AUTH
        remoteClose = streams.close
        val watcher = launch {
            while (isActive) {
                delay(20_000)
                if (HostProbe.firstReachable(knownHosts, peer.port) != null) { streams.close(); break }
            }
        }
        try {
            runSession(
                peer,
                BufferedReader(InputStreamReader(streams.input)),
                PrintWriter(streams.output, true)
            ) { streams.close() }
        } finally {
            watcher.cancel()
            remoteClose = null
        }
    }

    private suspend fun runOneConnection(peer: PairedPeer): Outcome = coroutineScope {
        val sslContext = SSLContext.getInstance("TLS").apply {
            init(null, arrayOf(buildPinnedTrustManager(peer.certFingerprint)), null)
        }
        val s = sslContext.socketFactory.createSocket() as SSLSocket
        s.keepAlive = true
        s.tcpNoDelay = true
        s.connect(InetSocketAddress(peer.host, peer.port), 10_000)
        s.soTimeout = 45_000 // the PC answers our 15 s pings; 45 s of silence means the link is dead
        socket = s
        linkType = "LAN (direct)"

        return@coroutineScope runSession(
            peer,
            BufferedReader(InputStreamReader(s.inputStream)),
            // PrintWriter's own internal buffer is only 8 KB, so a 1 MB file chunk line gets split into
            // ~170 small writes into the SSLSocket's output stream, each one its own TLS record +
            // syscall - real overhead multiplied by (file size / 8 KB), which is the main reason big
            // file sends have been slow. Wrapping the raw socket stream in a much bigger
            // BufferedOutputStream first means those ~170 small writes batch up here before actually
            // reaching the socket, cutting the real write/TLS-record count by roughly 32x; the
            // autoFlush=true below still pushes everything out before send() returns, so this changes
            // how many pieces the data leaves in, not whether it's all sent.
            PrintWriter(BufferedOutputStream(s.outputStream, 256 * 1024), true)
        ) {
            runCatching { s.close() }
            socket = null
        }
    }

    /**
     * The protocol loop, identical for the LAN TLS socket and the remote WebRTC data channel:
     * auth.hello, keepalive pings, dispatch to the plugin handlers.
     */
    private suspend fun runSession(
        peer: PairedPeer,
        reader: BufferedReader,
        w: PrintWriter,
        onClose: () -> Unit
    ): Outcome = coroutineScope {
        var authenticated = false
        var pinger: Job? = null
        try {
            w.println(JSONObject()
                .put("type", "auth.hello")
                .put("id", java.util.UUID.randomUUID().toString())
                .put("ts", System.currentTimeMillis())
                .put("payload", JSONObject().put("token", peer.authToken))
                .toString())

            while (!stopped) {
                val line = try { reader.readLine() } catch (e: SocketTimeoutException) { null } ?: break
                val envelope = JSONObject(line)
                val type = envelope.getString("type")

                when (type) {
                    "auth.ok" -> {
                        authenticated = true
                        envelope.optJSONObject("payload")?.optJSONArray("iceServers")?.let {
                            if (it.length() > 0) PairingStore(context).saveIceServers(it.toString())
                        }
                        writer = w
                        setState(State.CONNECTED)
                        pinger = launch {
                            while (isActive) {
                                delay(15_000)
                                w.println(JSONObject()
                                    .put("type", "ping")
                                    .put("id", java.util.UUID.randomUUID().toString())
                                    .put("ts", System.currentTimeMillis())
                                    .put("payload", JSONObject()).toString())
                            }
                        }
                    }
                    "auth.reject" -> return@coroutineScope Outcome.REVOKED
                    "pong" -> { /* keepalive reply; resets the read timeout by arriving */ }
                    else -> pluginHandlers[type.substringBefore(".")]?.invoke(envelope)
                }
            }
            if (authenticated) Outcome.DROPPED_AFTER_AUTH else Outcome.DROPPED_BEFORE_AUTH
        } finally {
            pinger?.cancel()
            writer = null
            onClose()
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
        stopped = true
        started.set(false)
        unregisterNetworkCallback()
        scope.cancel()
        runCatching { socket?.close() }
        runCatching { remoteClose?.invoke() }
        state = State.STOPPED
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
