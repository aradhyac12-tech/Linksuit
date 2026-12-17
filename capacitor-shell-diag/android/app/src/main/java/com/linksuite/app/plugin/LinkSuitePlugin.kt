package com.linksuite.app.plugin

import android.content.ClipData
import android.content.ClipboardManager
import android.content.ContentValues
import android.content.Context
import android.content.Intent
import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.net.Uri
import android.os.Build
import android.os.Environment
import android.provider.MediaStore
import android.provider.OpenableColumns
import android.Manifest
import com.getcapacitor.JSObject
import com.getcapacitor.Plugin
import com.getcapacitor.PluginCall
import com.getcapacitor.PluginMethod
import com.getcapacitor.annotation.ActivityCallback
import com.getcapacitor.annotation.CapacitorPlugin
import com.getcapacitor.annotation.Permission
import com.getcapacitor.annotation.PermissionCallback
import com.linksuite.app.transport.PairedPeer
import com.linksuite.app.transport.PairingClient
import com.linksuite.app.transport.SignalingClient
import com.linksuite.app.transport.PairingResult
import com.linksuite.app.transport.PairingStore
import com.linksuite.app.transport.PeerClient
import com.linksuite.app.transport.StreamClient
import com.linksuite.app.transport.StreamFrameType
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.launch
import org.json.JSONObject
import java.io.ByteArrayOutputStream
import java.io.OutputStream
import java.util.UUID

/**
 * Bridges the web UI to the real LinkSuite pairing/transport code (the same
 * PairingClient/PeerClient classes used by the native Kotlin app) and to the
 * device clipboard. This is a real connection to the Windows service, not a
 * placeholder: `pair()` performs the actual TLS pairing handshake, and
 * `connect()` opens the actual pinned TLS session and starts handling
 * `clipboard.*` envelopes.
 *
 * Pairing is permanent (certificate pin + a never-expiring auth token stored on
 * pairing) and the connection reconnects automatically whenever it drops. The actual
 * socket lives in a PeerClient singleton owned by LinkSuiteConnectionService, a foreground
 * service - so the link stays up (and keeps reconnecting on its own) whether or not this
 * plugin's Activity/UI is open. beginConnect() just (re)attaches this plugin's own
 * onMessage/onStateChanged callbacks to whichever shared PeerClient instance is live.
 */
@CapacitorPlugin(
    name = "LinkSuite",
    permissions = [
        Permission(strings = [Manifest.permission.READ_PHONE_STATE], alias = "phoneState"),
        // CAMERA is declared in AndroidManifest.xml, but that alone only lets
        // the OS install the app with the permission available to request -
        // it is a dangerous/runtime permission on Android 6+, and nothing
        // was ever requesting it before opening the QR scanner. zxing's
        // CaptureActivity does not request camera permission itself; it
        // assumes the host app already has it and lets the camera-open
        // failure crash out otherwise, which is exactly the reported crash
        // on tapping "Scan PC's QR code".
        Permission(strings = [Manifest.permission.CAMERA], alias = "camera"),
        // Android 13+ only; requested explicitly from a UI tap (see requestNotificationPermission),
        // never automatically, since the system dialog steals window focus and that was found to
        // break clipboard sync (Android 10+ blocks clipboard reads from an unfocused app) when it
        // was tried during connect().
        Permission(strings = [Manifest.permission.POST_NOTIFICATIONS], alias = "postNotifications")
    ]
)
class LinkSuitePlugin : Plugin() {

    private val scope = CoroutineScope(Dispatchers.Main + SupervisorJob())
    private var peerClient: PeerClient? = null
    private var nowPlayingNotifierInstance: com.linksuite.app.media.NowPlayingNotifier? = null

    override fun handleOnDestroy() {
        nowPlayingNotifierInstance?.release()
        unregisterClipboardAutoSync()
        super.handleOnDestroy()
    }

    // Automatic clipboard sync, phone -> PC (PC -> phone was already automatic: UiHost.cs's
    // AddClipboardFormatListener broadcasts every PC clipboard change unprompted). Only listens while
    // the app is in the foreground - Android 10+ blocks clipboard reads from a background/unfocused
    // app outright, so there is no reliable way to do this while LinkSuite Companion isn't the
    // foreground app; this matches the restriction readLocalClipboard()'s own comment already notes.
    private var clipListener: ClipboardManager.OnPrimaryClipChangedListener? = null
    // Set just before setLocalClipboard() applies an incoming PC push, so the listener above doesn't
    // immediately echo that exact text straight back to the PC as if the user had copied it - the
    // same "remember what I just set, skip once" guard UiHost.cs's _suppressText already uses PC-side.
    private var suppressNextClipboardPush: String? = null
    // The one thing OnPrimaryClipChangedListener genuinely can't catch: the by-far most common real
    // flow is "copy something in another app (a browser, Messages...), then switch to LinkSuite" -
    // and Android only lets the *foreground* app read the clipboard at all, so the listener below
    // isn't even registered yet when that copy happens; there's no "clipboard changed" event left to
    // fire once LinkSuite comes back to the foreground; only the content itself. So on top of the
    // listener (for a change that happens while already looking at LinkSuite), resume also does one
    // immediate read-and-compare against the last text we're already aware of (sent to the PC, or
    // received from it) and sends it if it's new - this is what actually makes "just copy something,
    // no button" work for the flow people actually use.
    private var lastKnownClipboardText: String? = null

    override fun handleOnResume() {
        super.handleOnResume()
        try { registerClipboardAutoSync() } catch (e: Exception) {
            android.util.Log.w("LinkSuiteClipboard", "Couldn't register auto-sync listener: ${e.message}", e)
        }
        try { pushClipboardIfChanged() } catch (e: Exception) {
            android.util.Log.w("LinkSuiteClipboard", "Resume clipboard check failed: ${e.message}", e)
        }
    }

    private fun pushClipboardIfChanged() {
        val text = readLocalClipboard() ?: return
        if (text == lastKnownClipboardText) return
        lastKnownClipboardText = text
        if (text == suppressNextClipboardPush) { suppressNextClipboardPush = null; return }
        val client = liveClient() ?: return
        client.send("clipboard.push", JSONObject().put("text", text))
    }

    override fun handleOnPause() {
        try { unregisterClipboardAutoSync() } catch (e: Exception) {
            android.util.Log.w("LinkSuiteClipboard", "Couldn't unregister auto-sync listener: ${e.message}", e)
        }
        super.handleOnPause()
    }

    private fun registerClipboardAutoSync() {
        if (clipListener != null) return
        val clipboard = context.getSystemService(Context.CLIPBOARD_SERVICE) as ClipboardManager
        val listener = ClipboardManager.OnPrimaryClipChangedListener {
            // This fires on whatever thread Android's clipboard IPC callback lands on, which isn't
            // documented as guaranteed to be the main thread - hop there explicitly before touching
            // anything (readLocalClipboard() ends up calling into ClipData/ContentResolver, which can
            // require a Looper), and wrap the body in try/catch so a problem here is a logged miss, not
            // a killed app: an external system callback should never be able to take the whole process
            // down with it.
            android.os.Handler(android.os.Looper.getMainLooper()).post {
                try {
                    val text = readLocalClipboard() ?: return@post
                    lastKnownClipboardText = text
                    if (text == suppressNextClipboardPush) { suppressNextClipboardPush = null; return@post }
                    val client = liveClient() ?: return@post
                    client.send("clipboard.push", JSONObject().put("text", text))
                } catch (e: Exception) {
                    android.util.Log.w("LinkSuiteClipboard", "Auto-sync listener failed: ${e.message}", e)
                }
            }
        }
        clipboard.addPrimaryClipChangedListener(listener)
        clipListener = listener
    }

    private fun unregisterClipboardAutoSync() {
        val listener = clipListener ?: return
        (context.getSystemService(Context.CLIPBOARD_SERVICE) as ClipboardManager).removePrimaryClipChangedListener(listener)
        clipListener = null
    }

    // Android 13+ (API 33) made notifications a dangerous/runtime permission; without it,
    // NotificationManagerCompat.notify() just silently does nothing - no crash, no error, the
    // file-transfer progress bar and now-playing notification would simply never appear.
    //
    // This is deliberately NOT fired automatically on connect: the system permission dialog takes
    // window focus away from the app the instant it appears, and Android 10+ blocks clipboard reads
    // from a backgrounded/unfocused app - popping this mid-connect silently broke clipboard sync
    // immediately afterward (and would be a jarring surprise for a real user too). Call it from a
    // real tap instead (see the "Enable notifications" UI), which is also what Android's own
    // permission-request guidance recommends: ask in response to user action, not automatically.
    @PluginMethod
    fun requestNotificationPermission(call: PluginCall) {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.TIRAMISU) {
            call.resolve(JSObject().put("granted", true)) // no runtime permission needed before Android 13
            return
        }
        if (getPermissionState("postNotifications") == com.getcapacitor.PermissionState.GRANTED) {
            call.resolve(JSObject().put("granted", true))
            return
        }
        requestPermissionForAlias("postNotifications", call, "onNotificationPermissionResult")
    }

    @PermissionCallback
    private fun onNotificationPermissionResult(call: PluginCall) {
        call.resolve(JSObject().put("granted", getPermissionState("postNotifications") == com.getcapacitor.PermissionState.GRANTED))
    }

    // Incoming PC -> phone file transfers in progress, keyed by transferId.
    private data class InTransfer(val name: String, var stream: OutputStream?, val totalSize: Long = 0, var received: Long = 0)
    private val incomingTransfers = mutableMapOf<String, InTransfer>()

    // Outbound phone -> PC sends awaiting the PC's file.ack before chunking starts.
    private val pendingOutboundAcks = mutableMapOf<String, (Boolean) -> Unit>()

    // One screenshot request in flight at a time (matches the native app's UX).
    private var pendingScreenshotCall: PluginCall? = null

    // One meeting-open request, and one stats request, in flight at a time.
    private var pendingMeetingCall: PluginCall? = null
    private var pendingZoomScheduleCall: PluginCall? = null
    private var pendingZoomCancelCall: PluginCall? = null
    private var pendingZoomListCall: PluginCall? = null
    private var pendingStatsCall: PluginCall? = null
    private var pendingTerminalCall: PluginCall? = null

    // Webcam viewer and mic playback: ported from the native app's
    // WebcamActivity/MicActivity, which each open their own StreamClient on
    // the dedicated binary stream port once the PC replies with
    // webcam.stream.info / audio.mic.stream.info.
    private var webcamStreamClient: StreamClient? = null
    private var micStreamClient: StreamClient? = null
    private var pcmPlayer: PcmAudioPlayer? = null
    private var opusPlayer: OpusAudioPlayer? = null
    private var callStateReporter: CallStateReporter? = null

    @PluginMethod
    fun pair(call: PluginCall) {
        val host = call.getString("host")
        val port = call.getInt("port", 52122) ?: 52122
        val code = call.getString("code")
        if (host.isNullOrBlank() || code.isNullOrBlank()) {
            call.reject("host and code are required")
            return
        }
        scope.launch { call.resolve(performPair(host, port, code)) }
    }

    // Shared by pair() (manual entry) and the QR-scan flow below, so both
    // paths go through the exact same PairingClient handshake and
    // PairingStore write - scanning is only a different way of supplying
    // host/port/code, never a separate trust path.
    private suspend fun performPair(host: String, port: Int, code: String, altHosts: List<String> = emptyList(), relayKey: String = ""): JSObject {
        val result = PairingClient().pair(host, port, code, altHosts, relayKey)
        val ret = JSObject()
        when (result) {
            is PairingResult.Success -> {
                PairingStore(context).savePeer(
                    PairedPeer(
                        deviceId = result.deviceId,
                        host = result.host,
                        port = port,
                        certFingerprint = result.certFingerprint,
                        authToken = result.authToken,
                        altHosts = (listOf(host) + altHosts).filter { it != result.host }.distinct()
                    )
                )
                ret.put("host", result.host)
                ret.put("status", "paired")
                ret.put("deviceId", result.deviceId)
            }
            is PairingResult.Rejected -> {
                ret.put("status", "rejected")
                ret.put("reason", result.reason)
            }
            is PairingResult.Timeout -> {
                ret.put("status", "timeout")
            }
        }
        return ret
    }

    // Scans the PC tray's pairing QR (TrayIconHost.ShowPairingCode / PairingQrForm,
    // payload {"host","port","code"} - identical to what the native Android app's
    // PairingActivity parses from the same QR) so the user never types the PC's
    // IP, then immediately pairs and connects with no further button press.
    // Keeping the manual host/port/code fields as a fallback is unaffected;
    // this just gives the scan flow the same end-to-end automatic behavior.
    @PluginMethod
    fun scanQrAndPair(call: PluginCall) {
        if (getPermissionState("camera") != com.getcapacitor.PermissionState.GRANTED) {
            requestPermissionForAlias("camera", call, "onCameraPermissionResult")
            return
        }
        launchQrScanner(call)
    }

    @PermissionCallback
    private fun onCameraPermissionResult(call: PluginCall) {
        if (getPermissionState("camera") != com.getcapacitor.PermissionState.GRANTED) {
            call.reject("Camera permission is required to scan the PC's QR code")
            return
        }
        launchQrScanner(call)
    }

    private fun launchQrScanner(call: PluginCall) {
        val integrator = com.google.zxing.integration.android.IntentIntegrator(activity)
        integrator.setCaptureActivity(com.journeyapps.barcodescanner.CaptureActivity::class.java)
        integrator.setOrientationLocked(false)
        integrator.setBeepEnabled(false)
        integrator.setPrompt("Scan the QR code shown by LinkSuite on your PC")
        startActivityForResult(call, integrator.createScanIntent(), "onQrScanned")
    }

    @ActivityCallback
    private fun onQrScanned(call: PluginCall?, result: androidx.activity.result.ActivityResult) {
        if (call == null) return
        val scanResult = com.google.zxing.integration.android.IntentIntegrator.parseActivityResult(
            result.resultCode, result.data
        )
        val raw = scanResult.contents
        if (raw == null) {
            call.reject("Scan cancelled")
            return
        }
        completeScanAndPair(call, raw)
    }

    // Test-only helper: feeds a QR payload string straight into the same
    // parse-pair-connect path onQrScanned() uses, bypassing the camera/
    // CaptureActivity itself. A scripted CI test has no way to point a real
    // camera at a real QR code (same constraint documented on
    // debugSetClipboard/debugSendTestFile above) - this proves the scanned-
    // payload handling and the auto-connect chain genuinely work, without
    // claiming the camera capture step itself was exercised. Not called
    // anywhere in www/.
    @PluginMethod
    fun debugScanResult(call: PluginCall) {
        val raw = call.getString("raw")
        if (raw.isNullOrBlank()) {
            call.reject("raw is required")
            return
        }
        completeScanAndPair(call, raw)
    }

    // Parses the {"host","port","code"} QR payload, pairs, and - unlike the
    // manual pair() method, which leaves connecting as a separate step -
    // immediately connects too, so scanning the code is the only action the
    // user takes.
    private fun completeScanAndPair(call: PluginCall, raw: String) {
        val host: String
        val port: Int
        val code: String
        val altHosts = mutableListOf<String>()
        var relayKey = ""
        try {
            val json = JSONObject(raw)
            host = json.getString("host")
            json.optJSONArray("hosts")?.let { arr -> for (i in 0 until arr.length()) altHosts.add(arr.getString(i)) }
            port = json.optInt("port", 52122)
            code = json.getString("code")
            relayKey = json.optString("rk", "")
        } catch (e: Exception) {
            call.reject("Unrecognized QR code")
            return
        }
        scope.launch {
            val pairRet = performPair(host, port, code, altHosts, relayKey)
            if (pairRet.getString("status") != "paired") {
                call.resolve(pairRet)
                return@launch
            }
            beginConnect()
            val ret = JSObject()
            ret.put("status", "paired-and-connected")
            ret.put("deviceId", pairRet.getString("deviceId"))
            ret.put("host", pairRet.getString("host") ?: host)
            ret.put("port", port)
            call.resolve(ret)
        }
    }

    // Proves the REMOTE path works: sends a signed "hello" through the signaling room (Supabase Realtime)
    // and waits for the PC's signed "hello-ack". Independent of the LAN connection; changes nothing.
    @PluginMethod
    fun signalingTest(call: PluginCall) {
        val peer = PairingStore(context).getPairedPeer()
        if (peer == null || peer.authToken.isEmpty()) {
            call.reject("Not paired yet")
            return
        }
        scope.launch(kotlinx.coroutines.Dispatchers.IO) {
            val ret = JSObject()
            val client = SignalingClient(peer.authToken)
            try {
                val nonce = java.util.UUID.randomUUID().toString()
                val ack = kotlinx.coroutines.CompletableDeferred<Boolean>()
                val joined = client.open { kind, data ->
                    if (kind == "hello-ack" && data.optString("nonce") == nonce) ack.complete(true)
                }
                if (!joined) {
                    ret.put("status", "no-signaling")
                } else {
                    val t0 = System.currentTimeMillis()
                    client.send("hello", org.json.JSONObject().put("nonce", nonce))
                    val ok = kotlinx.coroutines.withTimeoutOrNull(8_000) { ack.await() } ?: false
                    ret.put("status", if (ok) "ok" else "no-reply")
                    if (ok) ret.put("rttMs", System.currentTimeMillis() - t0)
                }
            } catch (e: Exception) {
                ret.put("status", "error")
                ret.put("reason", e.message ?: e.javaClass.simpleName)
            } finally {
                client.close()
            }
            call.resolve(ret)
        }
    }

    @PluginMethod
    fun runDiagnostic(call: PluginCall) {
        val typed = call.getString("host", "") ?: ""
        scope.launch(kotlinx.coroutines.Dispatchers.IO) {
            val out = StringBuilder()
            try {
                val cm = context.getSystemService(android.content.Context.CONNECTIVITY_SERVICE) as android.net.ConnectivityManager
                val net = cm.activeNetwork
                val caps = net?.let { cm.getNetworkCapabilities(it) }
                val wifi = caps?.hasTransport(android.net.NetworkCapabilities.TRANSPORT_WIFI) == true
                out.appendLine(if (wifi) "OK: on Wi-Fi" else "WARN: not on Wi-Fi (local connection impossible)")
                if (caps?.hasTransport(android.net.NetworkCapabilities.TRANSPORT_VPN) == true) out.appendLine("WARN: VPN is on, turn it off")
                val mine = net?.let { cm.getLinkProperties(it) }?.linkAddresses
                    ?.mapNotNull { (it.address as? java.net.Inet4Address)?.hostAddress } ?: emptyList()
                out.appendLine("Phone address: ${mine.joinToString()}")
                val peer = PairingStore(context).getPairedPeer()
                val hosts = (listOf(typed, peer?.host ?: "") + (peer?.altHosts ?: emptyList())).filter { it.isNotBlank() }.distinct()
                if (hosts.isEmpty()) out.appendLine("INFO: not paired. Type the PC address under manual entry to test it.")
                for (h in hosts) {
                    if (mine.none { it.substringBeforeLast('.') == h.substringBeforeLast('.') }) out.appendLine("WARN: $h looks like a different subnet")
                    for (port in listOf(peer?.port ?: 52122, 52123)) out.appendLine("$h:$port ${probe(h, port)}")
                }
                out.appendLine("Relay server: ${probe("ynkztwyucjkkgtjkzuix.supabase.co", 443)}")
            } catch (e: Exception) {
                out.appendLine("Diagnostic error: ${e.message ?: e.javaClass.simpleName}")
            }
            call.resolve(JSObject().put("report", out.toString()))
        }
    }

    private fun probe(host: String, port: Int): String = try {
        java.net.Socket().use { it.connect(java.net.InetSocketAddress(host, port), 4000) }
        "OK"
    } catch (e: java.net.SocketTimeoutException) {
        "FAIL: no answer (firewall, router isolation, or wrong address)"
    } catch (e: java.net.ConnectException) {
        "FAIL: could not connect (${e.message})"
    } catch (e: Exception) {
        "FAIL: ${e.javaClass.simpleName} ${e.message ?: ""}"
    }

    @PluginMethod
    fun getPairedPeer(call: PluginCall) {
        val peer = PairingStore(context).getPairedPeer()
        val ret = JSObject()
        if (peer == null) {
            ret.put("paired", false)
        } else {
            ret.put("paired", true)
            ret.put("deviceId", peer.deviceId)
            ret.put("host", peer.host)
            ret.put("port", peer.port)
        }
        call.resolve(ret)
    }

    @PluginMethod
    fun forget(call: PluginCall) {
        peerClient?.disconnect()
        PeerClient.clearShared()
        com.linksuite.app.transport.LinkSuiteConnectionService.stop(context)
        peerClient = null
        PairingStore(context).clear()
        call.resolve()
    }

    @PluginMethod
    fun connect(call: PluginCall) {
        if (!beginConnect()) {
            call.reject("Not paired yet")
            return
        }
        val ret = JSObject()
        ret.put("status", "connecting")
        call.resolve(ret)
    }

    // Shared by connect() (manual button) and completeScanAndPair() (automatic,
    // right after a successful scan) so both set up the exact same message
    // handlers on the exact same PeerClient. Returns false only if nothing is
    // paired yet, which can't happen right after completeScanAndPair just
    // paired successfully.
    private fun beginConnect(): Boolean {
        val peer = PairingStore(context).getPairedPeer() ?: return false
        // Start (or confirm already-running) the foreground service that keeps this connection
        // alive independent of the app's own process lifetime, then attach to whichever PeerClient
        // instance it's using - a live one if the app was just reopened and the connection never
        // actually dropped, or a fresh one on first connect. Either way, this is no longer "always
        // make a new client and disconnect the old one": the old client (if any) might BE the live,
        // already-connected session, and disconnecting it on every beginConnect() call is exactly
        // the behavior that made reopening the app always start a reconnect from scratch.
        com.linksuite.app.transport.LinkSuiteConnectionService.start(context)
        val client = PeerClient.getShared(context)
        client.onStateChanged = { st ->
            val data = JSObject()
            data.put("state", st.name.lowercase())
            data.put("linkType", client.linkType)
            notifyListeners("connectionState", data)
        }
        client.onMessage("clipboard") { envelope ->
            if (envelope.getString("type") == "clipboard.push") {
                val text = envelope.getJSONObject("payload").optString("text", "")
                suppressNextClipboardPush = text
                lastKnownClipboardText = text
                setLocalClipboard(text)
                val data = JSObject()
                data.put("text", text)
                notifyListeners("clipboardReceived", data)
            }
        }
        client.onMessage("file") { envelope -> handleFileEnvelope(client, envelope) }
        client.onMessage("screenshot") { envelope -> handleScreenshotEnvelope(envelope) }
        client.onMessage("webcam") { envelope -> handleWebcamEnvelope(peer, envelope) }
        client.onMessage("audio") { envelope -> handleAudioEnvelope(peer, envelope) }
        client.onMessage("meeting") { envelope -> handleMeetingEnvelope(envelope) }
        client.onMessage("zoom") { envelope -> handleZoomEnvelope(envelope) }
        client.onMessage("stats") { envelope -> handleStatsEnvelope(envelope) }
        client.onMessage("terminal") { envelope -> handleTerminalEnvelope(envelope) }
        client.onMessage("power") { envelope -> handlePowerEnvelope(envelope) }
        client.onMessage("lock") { envelope -> handleLockStateEnvelope(envelope) }
        client.onMessage("media") { envelope -> handleMediaEnvelope(envelope) }
        client.onMessage("fs") { envelope -> handleFsEnvelope(envelope) }
        client.onMessage("apps") { envelope -> handleAppsOrServicesEnvelope(envelope) }
        client.onMessage("services") { envelope -> handleAppsOrServicesEnvelope(envelope) }
        client.onMessage("display") { envelope -> handleDisplayEnvelope(envelope) }
        client.onMessage("pcscreen") { envelope -> handlePcScreenEnvelope(peer, envelope) }
        client.onMessage("input") { envelope -> handleInputEnvelope(envelope) }
        client.onMessage("pcunlock") { envelope -> handlePcUnlockEnvelope(client, envelope) }
        val wasAlreadyConnected = client.isConnected
        client.connect() // no-op if client.isRunning already - avoids racing a second reconnect loop
        peerClient = client
        if (wasAlreadyConnected) {
            // The shared client never dropped while the app was closed - onStateChanged above only
            // fires on a *change*, so without this the UI would sit on "connecting" forever even
            // though the link has been up the whole time.
            val data = JSObject()
            data.put("state", PeerClient.State.CONNECTED.name.lowercase())
            data.put("linkType", client.linkType)
            notifyListeners("connectionState", data)
        }
        return true
    }

    // The live connection, or null while the link is down / reconnecting. Calls made in that window
    // are rejected immediately instead of being sent into the void and never answered.
    private fun liveClient(): PeerClient? = peerClient?.takeIf { it.isConnected }

    @PluginMethod
    fun getConnectionState(call: PluginCall) {
        val ret = JSObject()
        ret.put("state", (peerClient?.state ?: PeerClient.State.STOPPED).name.lowercase())
        call.resolve(ret)
    }

    // ---- PC power + display brightness ----
    // Replies are matched to calls by envelope id (the PC echoes the request id), so a slider that
    // fires several set-brightness calls quickly can't get answers crossed.

    private val pendingPower = java.util.concurrent.ConcurrentHashMap<String, PluginCall>()
    private val pendingBrightness = java.util.concurrent.ConcurrentHashMap<String, PluginCall>()

    @PluginMethod
    fun powerAction(call: PluginCall) {
        val client = liveClient()
        if (client == null) {
            call.reject("Not connected to the PC right now - it reconnects automatically.")
            return
        }
        val action = call.getString("action")
        if (action == null || action !in listOf("lock", "sleep", "hibernate", "restart", "shutdown")) {
            call.reject("Unknown power action")
            return
        }
        val id = UUID.randomUUID().toString()
        pendingPower[id] = call // register before sending so a fast reply can't beat us
        client.send("power.action", JSONObject().put("action", action), id)
        scope.launch {
            kotlinx.coroutines.delay(8_000)
            pendingPower.remove(id)?.reject("The PC didn't confirm. Check that LinkSuite is running.")
        }
    }

    private fun handlePowerEnvelope(envelope: JSONObject) {
        if (envelope.getString("type") != "power.result") return
        val call = pendingPower.remove(envelope.optString("id")) ?: return
        val payload = envelope.getJSONObject("payload")
        val ret = JSObject()
        ret.put("ok", payload.optBoolean("ok", false))
        ret.put("action", payload.optString("action"))
        if (!payload.optBoolean("ok", false)) ret.put("error", payload.optString("error", "unknown error"))
        call.resolve(ret)
    }

    // ---- PC lock status (display only - there is no remote "unlock"; see PowerControl.cs on the PC
    // side for why input can't be injected into the Windows lock screen from an ordinary app). The PC
    // sends "lock.state" both as a reply to an explicit request and, unprompted, whenever the session
    // locks/unlocks, so the phone UI can grey out "Lock" the moment the PC is already locked.

    private val pendingLockState = java.util.concurrent.ConcurrentHashMap<String, PluginCall>()

    @PluginMethod
    fun requestLockState(call: PluginCall) {
        val client = liveClient()
        if (client == null) {
            call.reject("Not connected to the PC right now - it reconnects automatically.")
            return
        }
        val id = UUID.randomUUID().toString()
        pendingLockState[id] = call
        client.send("lock.state.request", JSONObject(), id)
        scope.launch {
            kotlinx.coroutines.delay(8_000)
            pendingLockState.remove(id)?.reject("The PC didn't confirm. Check that LinkSuite is running.")
        }
    }

    private fun handleLockStateEnvelope(envelope: JSONObject) {
        if (envelope.getString("type") != "lock.state") return
        val locked = envelope.getJSONObject("payload").optBoolean("locked", false)
        pendingLockState.remove(envelope.optString("id"))?.let { call ->
            call.resolve(JSObject().put("locked", locked))
        }
        // Unprompted push (the PC's session just locked/unlocked) - update any open UI live.
        notifyListeners("lockStateChanged", JSObject().put("locked", locked))
    }

    // ---- System media controls (volume, play/pause, next/previous) ----
    // Fire-and-forget from the UI's point of view (buttons don't wait on a reply), but still
    // round-tripped through the PC so the UI can show "no response" if LinkSuite isn't running.

    private val pendingMedia = java.util.concurrent.ConcurrentHashMap<String, PluginCall>()

    @PluginMethod
    fun mediaControl(call: PluginCall) {
        val client = liveClient()
        if (client == null) {
            call.reject("Not connected to the PC right now - it reconnects automatically.")
            return
        }
        val action = call.getString("action")
        if (action == null || action !in listOf("volumeUp", "volumeDown", "mute", "playPause", "next", "previous")) {
            call.reject("Unknown media action")
            return
        }
        val id = UUID.randomUUID().toString()
        pendingMedia[id] = call
        client.send("media.control", JSONObject().put("action", action), id)
        scope.launch {
            kotlinx.coroutines.delay(5_000)
            pendingMedia.remove(id)?.reject("The PC didn't confirm. Check that LinkSuite is running.")
        }
    }

    private fun handleMediaEnvelope(envelope: JSONObject) {
        when (envelope.getString("type")) {
            "media.result" -> {
                val call = pendingMedia.remove(envelope.optString("id")) ?: return
                val payload = envelope.getJSONObject("payload")
                val ret = JSObject()
                ret.put("ok", payload.optBoolean("ok", false))
                ret.put("action", payload.optString("action"))
                if (!payload.optBoolean("ok", false)) ret.put("error", payload.optString("error", "unknown error"))
                call.resolve(ret)
            }
            "media.volume" -> {
                val payload = envelope.getJSONObject("payload")
                val ret = JSObject()
                ret.put("level", payload.optInt("level", 0))
                ret.put("muted", payload.optBoolean("muted", false))
                pendingMedia.remove(envelope.optString("id"))?.resolve(ret)
            }
            "media.nowplaying" -> {
                val payload = envelope.getJSONObject("payload")
                val ret = JSObject()
                ret.put("available", payload.optBoolean("available", false))
                ret.put("title", payload.optString("title", ""))
                ret.put("artist", payload.optString("artist", ""))
                ret.put("appName", payload.optString("appName", ""))
                ret.put("playing", payload.optBoolean("playing", false))
                // A pending id means a one-off requestNowPlaying() call; no id (or no matching call)
                // means this is the PC pushing an unsolicited update, which is the common case -
                // either way, keep the lock-screen/notification mirror in sync.
                pendingMedia.remove(envelope.optString("id"))?.resolve(ret)
                notifyListeners("nowPlayingChanged", ret)
                // MediaSessionCompat needs a thread with a prepared Looper (it builds an internal
                // callback Handler from the calling thread) - this envelope arrives on PeerClient's
                // IO-dispatcher receive loop, which has none, so touching nowPlayingNotifier there
                // directly throws and was taking the whole connection down with it. Hop to Main.
                val available = ret.getBoolean("available")
                val title = ret.getString("title") ?: ""
                val artist = ret.getString("artist") ?: ""
                val playing = ret.getBoolean("playing")
                scope.launch { nowPlayingNotifier.update(available, title, artist, playing) }
            }
        }
    }

    // Real Android media notification (lock screen / quick settings controls) mirroring whatever is
    // playing on the PC - not local playback. Created lazily since it needs a live Context.
    private val nowPlayingNotifier by lazy {
        com.linksuite.app.media.NowPlayingNotifier(
            context,
            onPlayPause = { sendBareMediaAction("playPause") },
            onNext = { sendBareMediaAction("next") },
            onPrevious = { sendBareMediaAction("previous") }
        ).also { nowPlayingNotifierInstance = it }
    }

    // Fire-and-forget version of the mediaControl() flow below, for notification button taps that
    // have no PluginCall to resolve.
    private fun sendBareMediaAction(action: String) {
        val client = liveClient() ?: return
        client.send("media.control", JSONObject().put("action", action), id = UUID.randomUUID().toString())
    }

    @PluginMethod
    fun requestNowPlaying(call: PluginCall) {
        val client = liveClient()
        if (client == null) { call.reject("Not connected to the PC right now - it reconnects automatically."); return }
        val id = UUID.randomUUID().toString()
        pendingMedia[id] = call
        client.send("media.nowplaying.request", JSONObject(), id)
        scope.launch {
            kotlinx.coroutines.delay(5_000)
            pendingMedia.remove(id)?.reject("The PC didn't confirm. Check that LinkSuite is running.")
        }
    }

    // Absolute volume level (0-100), backing a real slider rather than the +/- step buttons above.
    @PluginMethod
    fun getVolume(call: PluginCall) {
        val client = liveClient()
        if (client == null) { call.reject("Not connected to the PC right now - it reconnects automatically."); return }
        val id = UUID.randomUUID().toString()
        pendingMedia[id] = call
        client.send("media.volume.get", JSONObject(), id)
        scope.launch {
            kotlinx.coroutines.delay(5_000)
            pendingMedia.remove(id)?.reject("The PC didn't confirm. Check that LinkSuite is running.")
        }
    }

    @PluginMethod
    fun setVolume(call: PluginCall) {
        val client = liveClient()
        if (client == null) { call.reject("Not connected to the PC right now - it reconnects automatically."); return }
        val level = call.getInt("level") ?: run { call.reject("Missing level"); return }
        val id = UUID.randomUUID().toString()
        pendingMedia[id] = call
        client.send("media.volume.set", JSONObject().put("level", level), id)
        scope.launch {
            kotlinx.coroutines.delay(5_000)
            pendingMedia.remove(id)?.reject("The PC didn't confirm. Check that LinkSuite is running.")
        }
    }

    // ---- PC file browser: list/search/open/delete, and pulling an arbitrary file to this phone ----
    // The actual bytes of a pulled file arrive through the same unsolicited file.offer/file.chunk
    // path the phone's own uploads use (handleFileEnvelope below already accepts any file.offer from
    // the PC), so fsDownload only has to kick that off and report the initial ok/error + size.

    private val pendingFs = java.util.concurrent.ConcurrentHashMap<String, PluginCall>()

    private fun sendFsRequest(call: PluginCall, type: String, payload: JSONObject) {
        val client = liveClient()
        if (client == null) {
            call.reject("Not connected to the PC right now - it reconnects automatically.")
            return
        }
        val id = UUID.randomUUID().toString()
        pendingFs[id] = call
        client.send(type, payload, id = id)
        scope.launch {
            kotlinx.coroutines.delay(15_000)
            pendingFs.remove(id)?.reject("The PC didn't respond.")
        }
    }

    @PluginMethod
    fun fsList(call: PluginCall) {
        sendFsRequest(call, "fs.list", JSONObject().put("path", call.getString("path") ?: ""))
    }

    @PluginMethod
    fun fsSearch(call: PluginCall) {
        val query = call.getString("query")
        if (query.isNullOrBlank()) { call.reject("query is required"); return }
        sendFsRequest(call, "fs.search", JSONObject().put("root", call.getString("root") ?: "").put("query", query))
    }

    @PluginMethod
    fun fsOpen(call: PluginCall) {
        val path = call.getString("path") ?: run { call.reject("path is required"); return }
        sendFsRequest(call, "fs.open", JSONObject().put("path", path))
    }

    @PluginMethod
    fun fsDelete(call: PluginCall) {
        val path = call.getString("path") ?: run { call.reject("path is required"); return }
        sendFsRequest(call, "fs.delete", JSONObject().put("path", path))
    }

    @PluginMethod
    fun fsDownload(call: PluginCall) {
        val path = call.getString("path") ?: run { call.reject("path is required"); return }
        sendFsRequest(call, "fs.download", JSONObject().put("path", path))
    }

    private fun handleFsEnvelope(envelope: JSONObject) {
        val type = envelope.getString("type")
        val call = pendingFs.remove(envelope.optString("id")) ?: return
        val payload = envelope.optJSONObject("payload") ?: JSONObject()
        when (type) {
            "fs.list.result" -> {
                val ret = JSObject()
                ret.put("ok", payload.optBoolean("ok", false))
                ret.put("path", payload.optString("path", ""))
                ret.put("entries", org.json.JSONArray(payload.optJSONArray("entries")?.toString() ?: "[]"))
                if (!payload.optBoolean("ok", false)) ret.put("error", payload.optString("error"))
                call.resolve(ret)
            }
            "fs.search.result" -> {
                val ret = JSObject()
                ret.put("ok", payload.optBoolean("ok", false))
                ret.put("matches", org.json.JSONArray(payload.optJSONArray("matches")?.toString() ?: "[]"))
                ret.put("truncated", payload.optBoolean("truncated", false))
                if (!payload.optBoolean("ok", false)) ret.put("error", payload.optString("error"))
                call.resolve(ret)
            }
            "fs.open.result", "fs.delete.result" -> {
                val ret = JSObject()
                ret.put("ok", payload.optBoolean("ok", false))
                if (!payload.optBoolean("ok", false)) ret.put("error", payload.optString("error"))
                call.resolve(ret)
            }
            "fs.download.result" -> {
                val ret = JSObject()
                ret.put("ok", payload.optBoolean("ok", false))
                ret.put("name", payload.optString("name"))
                ret.put("size", payload.optLong("size", 0))
                if (!payload.optBoolean("ok", false)) ret.put("error", payload.optString("error"))
                call.resolve(ret)
            }
        }
    }

    // ---- PC app + service manager: list, open, end task, restart ----
    // Same pending-call-by-id pattern as every other round trip above, kept entirely separate
    // (its own map, its own handler) so it can't interact with fs/power/media in-flight calls.

    private val pendingAppsOrServices = java.util.concurrent.ConcurrentHashMap<String, PluginCall>()

    private fun sendAppsOrServicesRequest(call: PluginCall, type: String, payload: JSONObject) {
        val client = liveClient()
        if (client == null) {
            call.reject("Not connected to the PC right now - it reconnects automatically.")
            return
        }
        val id = UUID.randomUUID().toString()
        pendingAppsOrServices[id] = call
        client.send(type, payload, id = id)
        scope.launch {
            kotlinx.coroutines.delay(15_000)
            pendingAppsOrServices.remove(id)?.reject("The PC didn't respond.")
        }
    }

    @PluginMethod
    fun listRunningApps(call: PluginCall) {
        sendAppsOrServicesRequest(call, "apps.list", JSONObject())
    }

    @PluginMethod
    fun listInstalledApps(call: PluginCall) {
        sendAppsOrServicesRequest(call, "apps.installed", JSONObject())
    }

    @PluginMethod
    fun openApp(call: PluginCall) {
        val path = call.getString("path") ?: run { call.reject("path is required"); return }
        sendAppsOrServicesRequest(call, "apps.open", JSONObject().put("path", path))
    }

    @PluginMethod
    fun endTask(call: PluginCall) {
        val pid = call.getInt("pid") ?: run { call.reject("pid is required"); return }
        sendAppsOrServicesRequest(call, "apps.endTask", JSONObject().put("pid", pid))
    }

    @PluginMethod
    fun restartApp(call: PluginCall) {
        val pid = call.getInt("pid") ?: run { call.reject("pid is required"); return }
        sendAppsOrServicesRequest(call, "apps.restart", JSONObject().put("pid", pid))
    }

    @PluginMethod
    fun listServices(call: PluginCall) {
        sendAppsOrServicesRequest(call, "services.list", JSONObject())
    }

    @PluginMethod
    fun endService(call: PluginCall) {
        val name = call.getString("name") ?: run { call.reject("name is required"); return }
        sendAppsOrServicesRequest(call, "services.end", JSONObject().put("name", name))
    }

    @PluginMethod
    fun restartService(call: PluginCall) {
        val name = call.getString("name") ?: run { call.reject("name is required"); return }
        sendAppsOrServicesRequest(call, "services.restart", JSONObject().put("name", name))
    }

    private fun handleAppsOrServicesEnvelope(envelope: JSONObject) {
        val type = envelope.getString("type")
        val call = pendingAppsOrServices.remove(envelope.optString("id")) ?: return
        val payload = envelope.optJSONObject("payload") ?: JSONObject()
        when (type) {
            "apps.list.result" -> {
                val ret = JSObject()
                ret.put("ok", payload.optBoolean("ok", false))
                ret.put("apps", org.json.JSONArray(payload.optJSONArray("apps")?.toString() ?: "[]"))
                if (!payload.optBoolean("ok", false)) ret.put("error", payload.optString("error"))
                call.resolve(ret)
            }
            "apps.installed.result" -> {
                val ret = JSObject()
                ret.put("ok", payload.optBoolean("ok", false))
                ret.put("apps", org.json.JSONArray(payload.optJSONArray("apps")?.toString() ?: "[]"))
                if (!payload.optBoolean("ok", false)) ret.put("error", payload.optString("error"))
                call.resolve(ret)
            }
            "apps.open.result", "apps.endTask.result", "apps.restart.result" -> {
                val ret = JSObject()
                ret.put("ok", payload.optBoolean("ok", false))
                if (!payload.optBoolean("ok", false)) ret.put("error", payload.optString("error"))
                call.resolve(ret)
            }
            "services.list.result" -> {
                val ret = JSObject()
                ret.put("ok", payload.optBoolean("ok", false))
                ret.put("services", org.json.JSONArray(payload.optJSONArray("services")?.toString() ?: "[]"))
                if (!payload.optBoolean("ok", false)) ret.put("error", payload.optString("error"))
                call.resolve(ret)
            }
            "services.end.result", "services.restart.result" -> {
                val ret = JSObject()
                ret.put("ok", payload.optBoolean("ok", false))
                if (!payload.optBoolean("ok", false)) ret.put("error", payload.optString("error"))
                call.resolve(ret)
            }
        }
    }

    // ---- Phone -> PC screen sharing ----
    // The reverse direction of the PC's webcam/screenshot: this phone's own screen, captured via
    // MediaProjection and streamed as JPEG frames over the control channel (modest resolution/
    // frame rate, so inline base64 is simple and good enough - unlike the PC's webcam/mic, which
    // use the dedicated binary stream port because those run at a higher rate). The PC side shows
    // a small viewer window (Ui/ScreenShareViewerForm.cs) and closes it on screenshare.stop or
    // disconnect.

    private var screenShareActive = false

    @PluginMethod
    fun startScreenShare(call: PluginCall) {
        if (liveClient() == null) {
            call.reject("Not connected to the PC right now - it reconnects automatically.")
            return
        }
        val mgr = context.getSystemService(Context.MEDIA_PROJECTION_SERVICE) as android.media.projection.MediaProjectionManager
        startActivityForResult(call, mgr.createScreenCaptureIntent(), "onScreenShareConsent")
    }

    @ActivityCallback
    private fun onScreenShareConsent(call: PluginCall?, result: androidx.activity.result.ActivityResult) {
        if (call == null) return
        if (result.resultCode != android.app.Activity.RESULT_OK || result.data == null) {
            call.reject("Screen-share permission was not granted")
            return
        }
        val client = liveClient()
        if (client == null) {
            call.reject("Not connected to the PC right now - it reconnects automatically.")
            return
        }
        try {
            com.linksuite.app.screenshare.ScreenShareService.onFrame = { jpeg ->
                liveClient()?.send(
                    "screenshare.frame",
                    JSONObject().put("data", android.util.Base64.encodeToString(jpeg, android.util.Base64.NO_WRAP))
                )
            }
            com.linksuite.app.screenshare.ScreenShareService.onStopped = {
                screenShareActive = false
                liveClient()?.send("screenshare.stop", JSONObject())
                notifyListeners("screenShareStopped", JSObject())
            }
            val intent = Intent(context, com.linksuite.app.screenshare.ScreenShareService::class.java)
                .putExtra(com.linksuite.app.screenshare.ScreenShareService.EXTRA_RESULT_CODE, result.resultCode)
                .putExtra(com.linksuite.app.screenshare.ScreenShareService.EXTRA_RESULT_DATA, result.data)
            if (android.os.Build.VERSION.SDK_INT >= android.os.Build.VERSION_CODES.O) context.startForegroundService(intent) else context.startService(intent)
            client.send("screenshare.start", JSONObject())
            screenShareActive = true
            call.resolve(JSObject().put("status", "started"))
        } catch (e: Exception) {
            call.reject("Couldn't start screen sharing: ${e.message}")
        }
    }

    @PluginMethod
    fun stopScreenShare(call: PluginCall) {
        try {
            context.stopService(Intent(context, com.linksuite.app.screenshare.ScreenShareService::class.java))
            com.linksuite.app.screenshare.ScreenShareService.onFrame = null
            com.linksuite.app.screenshare.ScreenShareService.onStopped = null
            screenShareActive = false
            liveClient()?.send("screenshare.stop", JSONObject())
            call.resolve(JSObject().put("status", "stopped"))
        } catch (e: Exception) {
            call.reject("Couldn't stop screen sharing: ${e.message}")
        }
    }

    // Test-only helper: sends one small, hardcoded JPEG frame through the exact same
    // screenshare.frame round trip startScreenShare's real frames use, so CI can confirm the wire
    // format and the PC's viewer-window handling without driving the system's screen-capture
    // consent dialog - a CDP-scripted test has no way to tap that dialog (same constraint
    // documented on debugScanResult above). The real MediaProjection capture path itself
    // (ScreenShareService) is NOT exercised by this and remains unverified on a real device.
    @PluginMethod
    fun debugSendScreenShareFrame(call: PluginCall) {
        val client = liveClient()
        if (client == null) { call.reject("Not connected"); return }
        // 1x1 white pixel JPEG, just enough for Image.FromStream on the PC side to decode.
        val tinyJpeg = "/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAgGBgcGBQgHBwcJCQgKDBQNDAsLDBkSEw8UHRofHh0aHBwgJC4nICIsIxwcKDcpLDAxNDQ0Hyc5PTgyPC4zNDL/2wBDAQkJCQwLDBgNDRgyIRwhMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjL/wAARCAABAAEDASIAAhEBAxEB/8QAHwAAAQUBAQEBAQEAAAAAAAAAAAECAwQFBgcICQoL/8QAtRAAAgEDAwIEAwUFBAQAAAF9AQIDAAQRBRIhMUEGE1FhByJxFDKBkaEII0KxwRVS0fAkM2JyggkKFhcYGRolJicoKSo0NTY3ODk6Q0RFRkdISUpTVFVWV1hZWmNkZWZnaGlqc3R1dnd4eXqDhIWGh4iJipKTlJWWl5iZmqKjpKWmp6ipqrKztLW2t7i5usLDxMXGx8jJytLT1NXW19jZ2uHi4+Tl5ufo6erx8vP09fb3+Pn6/8QAHwEAAwEBAQEBAQEBAQAAAAAAAAECAwQFBgcICQoL/8QAtREAAgECBAQDBAcFBAQAAQJ3AAECAxEEBSExBhJBUQdhcRMiMoEIFEKRobHBCSMzUvAVYnLRChYkNOEl8RcYGRomJygpKjU2Nzg5OkNERUZHSElKU1RVVldYWVpjZGVmZ2hpanN0dXZ3eHl6goOEhYaHiImKkpOUlZaXmJmaoqOkpaanqKmqsrO0tba3uLm6wsPExcbHyMnK0tPU1dbX2Nna4uPk5ebn6Onq8vP09fb3+Pn6/9oADAMBAAIRAxEAPwD5/ooor6E+aCiiigD/2Q=="
        client.send("screenshare.frame", JSONObject().put("data", tinyJpeg))
        call.resolve(JSObject().put("status", "sent"))
    }

    @PluginMethod
    fun getBrightness(call: PluginCall) {
        val client = liveClient()
        if (client == null) {
            call.reject("Not connected to the PC right now - it reconnects automatically.")
            return
        }
        sendBrightnessRequest(client, "display.brightness.get", JSONObject(), call)
    }

    @PluginMethod
    fun setBrightness(call: PluginCall) {
        val client = liveClient()
        if (client == null) {
            call.reject("Not connected to the PC right now - it reconnects automatically.")
            return
        }
        val level = call.getInt("level")
        if (level == null || level < 0 || level > 100) {
            call.reject("level must be 0-100")
            return
        }
        sendBrightnessRequest(client, "display.brightness.set", JSONObject().put("level", level), call)
    }

    private fun sendBrightnessRequest(client: PeerClient, type: String, payload: JSONObject, call: PluginCall) {
        val id = UUID.randomUUID().toString()
        pendingBrightness[id] = call
        client.send(type, payload, id)
        scope.launch {
            kotlinx.coroutines.delay(8_000)
            pendingBrightness.remove(id)?.reject("The PC didn't answer the brightness request.")
        }
    }

    private fun handleDisplayEnvelope(envelope: JSONObject) {
        if (envelope.getString("type") != "display.brightness.state") return
        val call = pendingBrightness.remove(envelope.optString("id")) ?: return
        val payload = envelope.getJSONObject("payload")
        val ret = JSObject()
        ret.put("ok", payload.optBoolean("ok", false))
        ret.put("level", payload.optInt("level", 0))
        if (!payload.optBoolean("ok", false)) ret.put("error", payload.optString("error", "unknown error"))
        call.resolve(ret)
    }

    @PluginMethod
    fun disconnect(call: PluginCall) {
        stopWebcamInternal()
        stopMicInternal()
        stopPcScreenInternal()
        callStateReporter?.stop()
        callStateReporter = null
        pendingMeetingCall = null
        pendingStatsCall = null
        pendingTerminalCall = null
        peerClient?.disconnect()
        // An explicit disconnect (unlike just closing the app) means the user wants the link down,
        // not silently kept alive and reconnected a second later by the background service.
        PeerClient.clearShared()
        com.linksuite.app.transport.LinkSuiteConnectionService.stop(context)
        peerClient = null
        call.resolve()
    }

    @PluginMethod
    fun pushClipboard(call: PluginCall) {
        val client = liveClient()
        if (client == null) {
            call.reject("Not connected")
            return
        }
        val text = readLocalClipboard()
        if (text == null) {
            val ret = JSObject()
            ret.put("status", "empty")
            call.resolve(ret)
            return
        }
        client.send("clipboard.push", JSONObject().put("text", text))
        val ret = JSObject()
        ret.put("status", "sent")
        ret.put("text", text)
        call.resolve(ret)
    }

    // Test-only helper: sets the system clipboard directly, the same way
    // setLocalClipboard() does for an incoming clipboard.push. This exists
    // because automated CI tests (no real human to copy text in another
    // app) have no reliable way to populate the Android system clipboard
    // from WebView JS -- navigator.clipboard.writeText() silently no-ops
    // without a permission prompt, and document.execCommand('copy') needs
    // a user gesture a scripted test can't produce. It does not change
    // what pushClipboard() itself does: that still only reads
    // ClipboardManager.getPrimaryClip(), exactly as it would for a real
    // user who copied text somewhere else. Not called anywhere in www/.
    @PluginMethod
    fun debugSetClipboard(call: PluginCall) {
        val text = call.getString("text") ?: ""
        setLocalClipboard(text)
        call.resolve()
    }

    @PluginMethod
    fun readClipboard(call: PluginCall) {
        val text = readLocalClipboard()
        val ret = JSObject()
        ret.put("text", text ?: "")
        call.resolve(ret)
    }

    // Android 10+ restricts background clipboard reads to the focused app;
    // this is always called from a user-initiated action (button tap) or
    // while LinkSuite Companion is the foreground app, so it is allowed.
    private fun readLocalClipboard(): String? {
        val clipboard = context.getSystemService(Context.CLIPBOARD_SERVICE) as ClipboardManager
        if (!clipboard.hasPrimaryClip()) return null
        val clip = clipboard.primaryClip ?: return null
        if (clip.itemCount == 0) return null
        return clip.getItemAt(0).coerceToText(context)?.toString()
    }

    private fun setLocalClipboard(text: String) {
        val clipboard = context.getSystemService(Context.CLIPBOARD_SERVICE) as ClipboardManager
        clipboard.setPrimaryClip(ClipData.newPlainText("LinkSuite", text))
    }

    // ---- PC unlock (biometric challenge/response) ----
    // See docs/PC_UNLOCK_RESEARCH.md for the full design. This phone-side half does two things:
    //   1. pcUnlockSetup(): generate an EC keypair in the Android Keystore, gated so the private key
    //      can only be *used* right after a fresh fingerprint/face check, and send the public key to
    //      the PC once (it never leaves the phone otherwise).
    //   2. Answer "pcunlock.challenge" from the PC: prompt biometrics, sign the challenge with that
    //      same gated key, send the signature back. The PC never sees anything that could be replayed
    //      without the phone's own biometric sensor saying yes first.
    private val pcUnlockKeyAlias = "linksuite_pcunlock_key"

    // Lets the UI tell "setup never run" apart from "ready" before guiding someone to the PC's lock
    // screen - checking the Keystore directly rather than trusting a JS-side flag, since the key can
    // also disappear on its own (setInvalidatedByBiometricEnrollment above) without any UI action.
    @PluginMethod
    fun pcUnlockIsSetUp(call: PluginCall) {
        val ret = JSObject()
        ret.put("setUp", try {
            val keyStore = java.security.KeyStore.getInstance("AndroidKeyStore").apply { load(null) }
            keyStore.containsAlias(pcUnlockKeyAlias)
        } catch (e: Exception) { false })
        call.resolve(ret)
    }

    @PluginMethod
    fun pcUnlockSetup(call: PluginCall) {
        val client = liveClient()
        if (client == null) {
            call.reject("Not connected to the PC right now - it reconnects automatically.")
            return
        }
        try {
            val keyStore = java.security.KeyStore.getInstance("AndroidKeyStore").apply { load(null) }
            // Always generate fresh: if a key from a previous setup exists (e.g. this phone's
            // fingerprints were re-enrolled since, which Android invalidates the old key for), this
            // just replaces it and re-registers the new public key with the PC below.
            if (keyStore.containsAlias(pcUnlockKeyAlias)) keyStore.deleteEntry(pcUnlockKeyAlias)

            val generator = java.security.KeyPairGenerator.getInstance(
                android.security.keystore.KeyProperties.KEY_ALGORITHM_EC, "AndroidKeyStore")
            val spec = android.security.keystore.KeyGenParameterSpec.Builder(
                pcUnlockKeyAlias,
                android.security.keystore.KeyProperties.PURPOSE_SIGN
            )
                .setDigests(android.security.keystore.KeyProperties.DIGEST_SHA256)
                .setAlgorithmParameterSpec(java.security.spec.ECGenParameterSpec("secp256r1"))
                .setUserAuthenticationRequired(true)
                // Invalidated (not just "needs re-auth") if the phone's biometric enrollment changes -
                // a key a stranger's newly-added fingerprint could still use would defeat the whole
                // point of gating PC unlock behind "this phone's owner, right now".
                .setInvalidatedByBiometricEnrollment(true)
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.P) {
                spec.setUserAuthenticationParameters(0, android.security.keystore.KeyProperties.AUTH_BIOMETRIC_STRONG)
            }
            generator.initialize(spec.build())
            val keyPair = generator.generateKeyPair()
            val publicKeyB64 = android.util.Base64.encodeToString(
                keyPair.public.encoded, android.util.Base64.NO_WRAP) // X.509 SubjectPublicKeyInfo DER, same as .encoded always gives

            client.send("pcunlock.setup", JSONObject().put("publicKey", publicKeyB64))
            val ret = JSObject()
            ret.put("ok", true)
            call.resolve(ret)
        } catch (e: Exception) {
            call.reject("Couldn't set up phone unlock: " + (e.message ?: "unknown error"))
        }
    }

    private fun handlePcUnlockEnvelope(client: PeerClient, envelope: JSONObject) {
        if (envelope.getString("type") != "pcunlock.challenge") return
        val payload = envelope.getJSONObject("payload")
        val requestId = payload.getString("requestId")
        val challenge = android.util.Base64.decode(payload.getString("challenge"), android.util.Base64.NO_WRAP)

        val fragmentActivity = activity as? androidx.fragment.app.FragmentActivity
        if (fragmentActivity == null) {
            // The app isn't in the foreground (or isn't a FragmentActivity, which BiometricPrompt
            // requires) - we can't show a biometric prompt without one. There is nothing useful to
            // send back; the PC's own 25s timeout will report "no response" rather than hang, which
            // is the right behavior (open the app before trying to unlock remotely).
            android.util.Log.w("LinkSuitePcUnlock", "PC-unlock challenge arrived with no usable foreground activity - ignoring.")
            return
        }

        try {
            val keyStore = java.security.KeyStore.getInstance("AndroidKeyStore").apply { load(null) }
            val privateKey = keyStore.getKey(pcUnlockKeyAlias, null) as? java.security.PrivateKey
            if (privateKey == null) {
                android.util.Log.w("LinkSuitePcUnlock", "No PC-unlock key on this phone - run setup first.")
                return
            }
            val signature = java.security.Signature.getInstance("SHA256withECDSA").apply { initSign(privateKey) }
            val cryptoObject = androidx.biometric.BiometricPrompt.CryptoObject(signature)

            val executor = androidx.core.content.ContextCompat.getMainExecutor(context)
            val prompt = androidx.biometric.BiometricPrompt(
                fragmentActivity,
                executor,
                object : androidx.biometric.BiometricPrompt.AuthenticationCallback() {
                    override fun onAuthenticationSucceeded(result: androidx.biometric.BiometricPrompt.AuthenticationResult) {
                        try {
                            val sig = result.cryptoObject?.signature ?: return
                            sig.update(challenge)
                            val signed = sig.sign()
                            client.send("pcunlock.response", JSONObject()
                                .put("requestId", requestId)
                                .put("signature", android.util.Base64.encodeToString(signed, android.util.Base64.NO_WRAP)))
                        } catch (e: Exception) {
                            android.util.Log.e("LinkSuitePcUnlock", "Signing the PC-unlock challenge failed: ${e.message}")
                        }
                    }
                    override fun onAuthenticationError(errorCode: Int, errString: CharSequence) {
                        android.util.Log.w("LinkSuitePcUnlock", "Biometric check for PC unlock failed/cancelled: $errString")
                        // Deliberately no response sent - the PC's own timeout handles this as "no
                        // response", same as if the app weren't open at all. Replying with an explicit
                        // failure here would leak "a prompt was shown and declined" with no extra
                        // benefit, since the net effect at the PC is identical either way.
                    }
                }
            )
            val info = androidx.biometric.BiometricPrompt.PromptInfo.Builder()
                .setTitle("Unlock your PC")
                .setSubtitle("Confirm it's you to let LinkSuite unlock your computer")
                .setAllowedAuthenticators(androidx.biometric.BiometricManager.Authenticators.BIOMETRIC_STRONG)
                .setNegativeButtonText("Cancel")
                .build()
            prompt.authenticate(info, cryptoObject)
        } catch (e: Exception) {
            android.util.Log.e("LinkSuitePcUnlock", "Could not start the PC-unlock biometric prompt: ${e.message}")
        }
    }

    // ---- File sharing (ports IncomingFileReceiver + FilesActivity's send flow) ----

    @PluginMethod
    fun pickAndSendFile(call: PluginCall) {
        if (peerClient == null) {
            call.reject("Not connected")
            return
        }
        val intent = Intent(Intent.ACTION_GET_CONTENT).apply { type = "*/*" }
        startActivityForResult(call, intent, "onFilePicked")
    }

    @ActivityCallback
    private fun onFilePicked(call: PluginCall?, result: androidx.activity.result.ActivityResult) {
        if (call == null) return
        val uri = result.data?.data
        if (uri == null) {
            call.reject("No file selected")
            return
        }
        try {
            val name = queryDisplayName(uri) ?: "file"
            val bytes = context.contentResolver.openInputStream(uri)?.use { input ->
                val buffer = ByteArrayOutputStream()
                input.copyTo(buffer)
                buffer.toByteArray()
            } ?: ByteArray(0)
            offerAndSendFile(call, name, bytes)
        } catch (e: Exception) {
            call.reject(e.message ?: "Failed to read file")
        }
    }

    // Shared by the real file-picker path (onFilePicked) and the CI test-only
    // path (debugSendTestFile): sends file.offer, then on file.ack chunks the
    // bytes out via sendFileChunks -- the actual wire behavior under test.
    private fun offerAndSendFile(call: PluginCall, name: String, bytes: ByteArray) {
        val client = liveClient()
        if (client == null) {
            call.reject("Not connected")
            return
        }
        val transferId = UUID.randomUUID().toString()
        // If the PC's file.ack never arrives - most likely because the connection dropped or was
        // mid-reconnect right as the offer went out - there was previously nothing to time this out:
        // pendingOutboundAcks[transferId] just sat there forever and the call()'s promise never
        // resolved or rejected, so the UI showed no progress and no error either. A send that silently
        // hangs looks identical to "file sharing doesn't work" from the user's side, so give it a
        // bounded wait and a real, visible failure instead.
        val timeoutHandler = android.os.Handler(android.os.Looper.getMainLooper())
        val timeoutRunnable = Runnable {
            if (pendingOutboundAcks.remove(transferId) != null) {
                call.reject("The PC didn't respond to the file request - check it's still connected and try again.")
            }
        }
        timeoutHandler.postDelayed(timeoutRunnable, 15_000)
        pendingOutboundAcks[transferId] = { accepted ->
            timeoutHandler.removeCallbacks(timeoutRunnable)
            if (accepted) {
                sendFileChunks(client, transferId, name, bytes)
                val ret = JSObject()
                ret.put("status", "sent")
                ret.put("name", name)
                ret.put("bytes", bytes.size)
                call.resolve(ret)
            } else {
                // The PC's file.ack had accepted=false (file too large, or it failed to open a
                // destination for it). Previously this was ignored - pendingOutboundAcks.remove(...)
                // was invoked unconditionally regardless of the accepted flag, so the phone sent every
                // chunk anyway (the PC just silently dropped them, since it never created a transfer
                // entry for this id) and still told the user "Sent". Stop here instead: no wasted
                // upload, and a real error reaches the UI.
                call.reject("The PC couldn't accept this file (it may be too large, or the PC hit an error saving it).")
            }
        }
        client.send("file.offer", JSONObject().put("name", name).put("size", bytes.size), id = transferId)
    }

    // Test-only helper, mirroring debugSetClipboard(): exercises the exact
    // same file.offer -> file.ack -> file.chunk(s) send path as
    // pickAndSendFile(), but with bytes supplied directly instead of from an
    // ACTION_GET_CONTENT picker result. This exists because a scripted CDP
    // test running Runtime.evaluate calls has no way to drive the system
    // document picker (it's a native Activity, not WebView JS, and opening
    // it requires a foreground user-style interaction this harness doesn't
    // have). Everything downstream of "we have file bytes and a name" --
    // the offer/ack handshake and chunked base64 transfer -- is identical
    // to the real picker path and is genuinely exercised. Not called
    // anywhere in www/.
    @PluginMethod
    fun debugSendTestFile(call: PluginCall) {
        val name = call.getString("name") ?: "test.txt"
        val text = call.getString("text") ?: ""
        offerAndSendFile(call, name, text.toByteArray(Charsets.UTF_8))
    }

    private fun sendFileChunks(client: PeerClient, transferId: String, name: String, bytes: ByteArray) {
        // 1 MB, raised again from 256 KB: on the common LAN path this is a direct TCP/TLS socket, so the
        // limiting factor was per-chunk JSON+base64 overhead, not bandwidth. Still well inside the PC's
        // 4 MB per-line cap once base64-encoded (~1.37 MB per chunk).
        val chunkSize = 1024 * 1024
        var offset = 0
        com.linksuite.app.transfer.FileTransferService.reportStart(context, transferId, name, "send", bytes.size.toLong())
        if (bytes.isEmpty()) {
            client.send("file.chunk", JSONObject().put("transferId", transferId).put("data", "").put("final", true))
            com.linksuite.app.transfer.FileTransferService.reportFinish(context, transferId, name)
            return
        }
        // A sustained send like this is exactly the pattern Android's Wi-Fi power-save mode punishes:
        // PeerClient writes each chunk through a small (8 KB) buffered PrintWriter onto the TLS socket,
        // so one 1 MB chunk is actually ~170 separate small writes - and if the radio dips into
        // power-save between bursts, each burst after a gap can eat a real wake-up delay (commonly
        // 100-300ms) before it actually leaves the phone. Over ~80 chunks for an 80 MB file, stalls
        // like that - not raw bandwidth - are the most likely explanation for a transfer taking minutes
        // instead of seconds. A WifiLock(WIFI_MODE_FULL_HIGH_PERF) held only for the duration of the
        // send keeps the radio active throughout, same approach apps like file-sharing tools use for
        // bulk transfers. Harmless if it turns out not to be the whole story - it costs a bit of extra
        // phone battery only while a transfer is actually in flight, nothing else changes.
        val wifiLock = (context.applicationContext.getSystemService(Context.WIFI_SERVICE) as? android.net.wifi.WifiManager)
            ?.createWifiLock(android.net.wifi.WifiManager.WIFI_MODE_FULL_HIGH_PERF, "LinkSuite:fileTransfer")
        try {
            wifiLock?.acquire()
            while (offset < bytes.size) {
                val end = minOf(offset + chunkSize, bytes.size)
                client.send(
                    "file.chunk",
                    JSONObject()
                        .put("transferId", transferId)
                        .put("data", android.util.Base64.encodeToString(bytes.copyOfRange(offset, end), android.util.Base64.NO_WRAP))
                        .put("final", end >= bytes.size)
                )
                offset = end
                notifyListeners("fileProgress", JSObject().apply {
                    put("direction", "send"); put("name", name)
                    put("bytes", offset.toLong()); put("total", bytes.size.toLong())
                })
                com.linksuite.app.transfer.FileTransferService.reportProgress(context, transferId, name, "send", offset.toLong(), bytes.size.toLong())
            }
        } finally {
            try { if (wifiLock?.isHeld == true) wifiLock.release() } catch (e: Exception) {
                android.util.Log.w("LinkSuiteTransfer", "WifiLock release failed: ${e.message}", e)
            }
        }
        com.linksuite.app.transfer.FileTransferService.reportFinish(context, transferId, name)
    }

    private fun handleFileEnvelope(client: PeerClient, envelope: JSONObject) {
        when (envelope.getString("type")) {
            "file.ack" -> {
                val accepted = envelope.optJSONObject("payload")?.optBoolean("accepted", true) ?: true
                pendingOutboundAcks.remove(envelope.getString("id"))?.invoke(accepted)
            }
            "file.offer" -> {
                val payload = envelope.getJSONObject("payload")
                val name = payload.getString("name")
                val transferId = envelope.getString("id")
                val stream = openDownloadStream(name)
                val totalSize = payload.optLong("size", 0)
                incomingTransfers[transferId] = InTransfer(name, stream, totalSize)
                client.send("file.ack", JSONObject().put("accepted", true).put("forSend", true), id = transferId)
                com.linksuite.app.transfer.FileTransferService.reportStart(context, transferId, name, "receive", totalSize)
            }
            "file.chunk" -> {
                val payload = envelope.getJSONObject("payload")
                val id = payload.getString("transferId")
                val t = incomingTransfers[id] ?: return
                val bytes = android.util.Base64.decode(payload.getString("data"), android.util.Base64.NO_WRAP)
                t.stream?.write(bytes)
                t.received += bytes.size
                notifyListeners("fileProgress", JSObject().apply {
                    put("direction", "receive"); put("name", t.name)
                    put("bytes", t.received); put("total", t.totalSize)
                })
                com.linksuite.app.transfer.FileTransferService.reportProgress(context, id, t.name, "receive", t.received, t.totalSize)
                if (payload.getBoolean("final")) {
                    t.stream?.close()
                    incomingTransfers.remove(id)
                    val data = JSObject()
                    data.put("name", t.name)
                    notifyListeners("fileReceived", data)
                    com.linksuite.app.transfer.FileTransferService.reportFinish(context, id, t.name)
                }
            }
        }
    }

    private fun openDownloadStream(name: String): OutputStream? {
        val values = ContentValues().apply {
            put(MediaStore.Downloads.DISPLAY_NAME, name)
            put(MediaStore.Downloads.RELATIVE_PATH, Environment.DIRECTORY_DOWNLOADS + "/LinkSuite")
        }
        val uri = context.contentResolver.insert(MediaStore.Downloads.EXTERNAL_CONTENT_URI, values)
        return uri?.let { context.contentResolver.openOutputStream(it) }
    }

    // Shares a file this phone already pulled from the PC (via fsDownload) through the normal
    // Android share sheet - looks it up by name in the MediaStore Downloads/LinkSuite folder that
    // openDownloadStream() above writes into, rather than needing a path/Uri round-tripped from JS.
    @PluginMethod
    fun shareDownloadedFile(call: PluginCall) {
        val name = call.getString("name") ?: run { call.reject("name is required"); return }
        val uri = findDownloadedFileUri(name)
        if (uri == null) {
            call.reject("Couldn't find \"$name\" - download it again first.")
            return
        }
        val mime = context.contentResolver.getType(uri) ?: "*/*"
        val shareIntent = Intent(Intent.ACTION_SEND).apply {
            type = mime
            putExtra(Intent.EXTRA_STREAM, uri)
            addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
        }
        val chooser = Intent.createChooser(shareIntent, name).apply {
            addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
        }
        try {
            context.startActivity(chooser)
            call.resolve(JSObject().put("ok", true))
        } catch (ex: android.content.ActivityNotFoundException) {
            // No app on the device can handle a share of this type (e.g. a bare test image with
            // nothing installed) - tell the UI plainly instead of crashing.
            call.resolve(JSObject().put("ok", false).put("error", "No app on this phone can receive that file."))
        }
    }

    private fun findDownloadedFileUri(name: String): Uri? {
        val projection = arrayOf(MediaStore.Downloads._ID)
        val selection = "${MediaStore.Downloads.DISPLAY_NAME} = ? AND ${MediaStore.Downloads.RELATIVE_PATH} = ?"
        val args = arrayOf(name, Environment.DIRECTORY_DOWNLOADS + "/LinkSuite/")
        context.contentResolver.query(
            MediaStore.Downloads.EXTERNAL_CONTENT_URI, projection, selection, args,
            "${MediaStore.Downloads.DATE_ADDED} DESC"
        )?.use { cursor ->
            if (cursor.moveToFirst()) {
                val id = cursor.getLong(cursor.getColumnIndexOrThrow(MediaStore.Downloads._ID))
                return Uri.withAppendedPath(MediaStore.Downloads.EXTERNAL_CONTENT_URI, id.toString())
            }
        }
        return null
    }

    private fun queryDisplayName(uri: Uri): String? {
        context.contentResolver.query(uri, null, null, null, null)?.use { cursor ->
            val nameIndex = cursor.getColumnIndex(OpenableColumns.DISPLAY_NAME)
            if (cursor.moveToFirst() && nameIndex >= 0) return cursor.getString(nameIndex)
        }
        return null
    }

    // ---- PC screenshot (ports ScreenshotActivity's request/result flow) ----

    @PluginMethod
    fun requestScreenshot(call: PluginCall) {
        val client = liveClient()
        if (client == null) {
            call.reject("Not connected")
            return
        }
        pendingScreenshotCall = call
        client.send("screenshot.request", JSONObject())
    }

    private fun handleScreenshotEnvelope(envelope: JSONObject) {
        if (envelope.getString("type") != "screenshot.result") return
        val call = pendingScreenshotCall ?: return
        pendingScreenshotCall = null
        val payload = envelope.getJSONObject("payload")
        val ret = JSObject()
        if (payload.optBoolean("ok", false)) {
            ret.put("ok", true)
            ret.put("data", payload.getString("data")) // base64 PNG, rendered directly by the web UI
            ret.put("width", payload.optInt("width"))
            ret.put("height", payload.optInt("height"))
        } else {
            ret.put("ok", false)
            ret.put("error", payload.optString("error", "unknown error"))
        }
        call.resolve(ret)
    }

    @PluginMethod
    fun saveScreenshot(call: PluginCall) {
        val base64 = call.getString("data")
        if (base64.isNullOrBlank()) {
            call.reject("No image data")
            return
        }
        val name = savePngToDownloads(base64, "linksuite-screenshot")
        if (name == null) {
            call.reject("Could not create download entry")
            return
        }
        val ret = JSObject()
        ret.put("status", "saved")
        ret.put("name", name)
        call.resolve(ret)
    }

    /// Shared by the manual "Save screenshot" button and the automatic Zoom auto-join screenshot
    /// (handleZoomEnvelope below) - same MediaStore/Downloads write either way, just a different
    /// file name prefix and no PluginCall to resolve for the automatic path. Returns the saved file
    /// name, or null if the MediaStore insert failed.
    private fun savePngToDownloads(base64: String, namePrefix: String): String? {
        val bytes = android.util.Base64.decode(base64, android.util.Base64.NO_WRAP)
        val bitmap = BitmapFactory.decodeByteArray(bytes, 0, bytes.size)
        val name = "$namePrefix-${System.currentTimeMillis()}.png"
        val values = ContentValues().apply {
            put(MediaStore.Downloads.DISPLAY_NAME, name)
            put(MediaStore.Downloads.MIME_TYPE, "image/png")
            put(MediaStore.Downloads.RELATIVE_PATH, Environment.DIRECTORY_DOWNLOADS + "/LinkSuite")
        }
        val uri = context.contentResolver.insert(MediaStore.Downloads.EXTERNAL_CONTENT_URI, values) ?: return null
        context.contentResolver.openOutputStream(uri)?.use { out -> bitmap.compress(Bitmap.CompressFormat.PNG, 100, out) }
        return name
    }

    // ---- Webcam viewer (ports WebcamActivity's stream-open flow) ----

    @PluginMethod
    fun requestWebcamStream(call: PluginCall) {
        val client = liveClient()
        if (client == null) {
            call.reject("Not connected")
            return
        }
        stopWebcamInternal() // only one webcam stream at a time, matching the native UX
        client.send("webcam.start", JSONObject().put("inline", true))
        call.resolve()
    }

    @PluginMethod
    fun stopWebcamStream(call: PluginCall) {
        stopWebcamInternal()
        peerClient?.send("webcam.stop", JSONObject())
        call.resolve()
    }

    private fun stopWebcamInternal() {
        webcamStreamClient?.stop()
        webcamStreamClient = null
    }

    private fun handleWebcamEnvelope(peer: PairedPeer, envelope: JSONObject) {
        when (envelope.getString("type")) {
            "webcam.frame" -> {
                val frame = JSObject()
                frame.put("data", envelope.getJSONObject("payload").getString("data"))
                notifyListeners("webcamFrame", frame)
            }
            "webcam.stream.info" -> {
                val payload = envelope.getJSONObject("payload")
                val port = payload.getInt("port")
                val token = payload.getString("token")
                webcamStreamClient = StreamClient(
                    host = peer.host, port = port, token = token,
                    expectedFingerprint = peer.certFingerprint
                ) { type, data ->
                    if (type == StreamFrameType.WEBCAM_JPEG) {
                        val frame = JSObject()
                        frame.put("data", android.util.Base64.encodeToString(data, android.util.Base64.NO_WRAP))
                        notifyListeners("webcamFrame", frame)
                    }
                }.also { it.start() }
            }
            "webcam.error" -> {
                val error = JSObject()
                error.put("message", envelope.getJSONObject("payload").optString("message"))
                notifyListeners("webcamError", error)
            }
        }
    }

    // ---- PC screen viewer (watch the PC's own display - the reverse of screenshare.*, which sends
    // this phone's screen the other way). Mirrors the webcam viewer above exactly. ----

    private var pcScreenStreamClient: StreamClient? = null

    @PluginMethod
    fun requestPcScreenStream(call: PluginCall) {
        val client = liveClient()
        if (client == null) { call.reject("Not connected"); return }
        stopPcScreenInternal() // one screen-share stream at a time
        client.send("pcscreen.start", JSONObject().put("inline", true))
        call.resolve()
    }

    @PluginMethod
    fun stopPcScreenStream(call: PluginCall) {
        stopPcScreenInternal()
        peerClient?.send("pcscreen.stop", JSONObject())
        call.resolve()
    }

    private fun stopPcScreenInternal() {
        pcScreenStreamClient?.stop()
        pcScreenStreamClient = null
    }

    /**
     * Click-through / remote mouse control: x,y are normalized (0..1) against the last "pcscreen.size"
     * the PC reported, so the phone doesn't need to know the PC's real pixel dimensions itself - it
     * just reports where on the mirrored image it was tapped/dragged.
     */
    @PluginMethod
    fun sendPcMouseInput(call: PluginCall) {
        val client = liveClient()
        if (client == null) { call.reject("Not connected"); return }
        val payload = JSONObject()
            .put("x", call.getDouble("x") ?: 0.0)
            .put("y", call.getDouble("y") ?: 0.0)
            .put("action", call.getString("action") ?: "click")
        call.getString("button")?.let { payload.put("button", it) }
        client.send("input.mouse", payload)
        call.resolve()
    }

    /** Touchpad-style relative move (+ optional click), for standalone mouse control with no screen-share view visible. */
    @PluginMethod
    fun sendPcRelativeMouseInput(call: PluginCall) {
        val client = liveClient()
        if (client == null) { call.reject("Not connected"); return }
        val payload = JSONObject()
            .put("dx", call.getInt("dx") ?: 0)
            .put("dy", call.getInt("dy") ?: 0)
            .put("action", call.getString("action") ?: "move")
        call.getString("button")?.let { payload.put("button", it) }
        client.send("input.mouse", payload)
        call.resolve()
    }

    @PluginMethod
    fun sendPcScrollInput(call: PluginCall) {
        val client = liveClient()
        if (client == null) { call.reject("Not connected"); return }
        client.send("input.scroll", JSONObject().put("deltaLines", call.getInt("deltaLines") ?: 0))
        call.resolve()
    }

    /** text -> literal characters typed; key -> a named key (Enter, Backspace, arrows, ...). */
    @PluginMethod
    fun sendPcKeyInput(call: PluginCall) {
        val client = liveClient()
        if (client == null) { call.reject("Not connected"); return }
        val payload = JSONObject()
        call.getString("text")?.let { payload.put("text", it) }
        call.getString("key")?.let { payload.put("key", it) }
        payload.put("action", call.getString("action") ?: "tap")
        client.send("input.key", payload)
        call.resolve()
    }

    private fun handlePcScreenEnvelope(peer: PairedPeer, envelope: JSONObject) {
        when (envelope.getString("type")) {
            "pcscreen.frame" -> {
                val frame = JSObject()
                frame.put("data", envelope.getJSONObject("payload").getString("data"))
                notifyListeners("pcScreenFrame", frame)
            }
            "pcscreen.stream.info" -> {
                val payload = envelope.getJSONObject("payload")
                val port = payload.getInt("port")
                val token = payload.getString("token")
                pcScreenStreamClient = StreamClient(
                    host = peer.host, port = port, token = token,
                    expectedFingerprint = peer.certFingerprint
                ) { type, data ->
                    if (type == StreamFrameType.SCREEN_JPEG) {
                        val frame = JSObject()
                        frame.put("data", android.util.Base64.encodeToString(data, android.util.Base64.NO_WRAP))
                        notifyListeners("pcScreenFrame", frame)
                    }
                }.also { it.start() }
            }
            "pcscreen.size" -> {
                val payload = envelope.getJSONObject("payload")
                val size = JSObject()
                size.put("width", payload.getInt("width"))
                size.put("height", payload.getInt("height"))
                notifyListeners("pcScreenSize", size)
            }
            "pcscreen.error" -> {
                val error = JSObject()
                error.put("message", envelope.getJSONObject("payload").optString("message"))
                notifyListeners("pcScreenError", error)
            }
        }
    }

    private fun handleInputEnvelope(envelope: JSONObject) {
        if (envelope.getString("type") == "input.error") {
            val error = JSObject()
            error.put("message", envelope.getJSONObject("payload").optString("message"))
            notifyListeners("pcInputError", error)
        }
    }

    // ---- PC microphone playback (ports MicActivity's stream-open flow) ----

    @PluginMethod
    fun requestMicStream(call: PluginCall) {
        val client = liveClient()
        if (client == null) {
            call.reject("Not connected")
            return
        }
        stopMicInternal() // only one mic stream at a time, matching the native UX
        client.send("audio.mic.start", JSONObject().put("inline", true))
        call.resolve()
    }

    // ---- Fullscreen orientation lock (webcam / PC screen share) ----
    // The web Screen Orientation API (screen.orientation.lock) that app.js tries first is
    // unreliable inside an embedded Android WebView - it depends on the device's WebView build
    // actually supporting orientation lock from a *web* fullscreen element, which many don't, and
    // silently rejects instead of throwing anything actionable. Locking the host Activity's own
    // requestedOrientation is the one mechanism Android guarantees will actually rotate the screen,
    // so www/app.js calls this as the real fix and only falls back to the web API as a no-op nicety.
    @PluginMethod
    fun lockLandscape(call: PluginCall) {
        activity?.requestedOrientation = android.content.pm.ActivityInfo.SCREEN_ORIENTATION_SENSOR_LANDSCAPE
        call.resolve()
    }

    @PluginMethod
    fun unlockOrientation(call: PluginCall) {
        activity?.requestedOrientation = android.content.pm.ActivityInfo.SCREEN_ORIENTATION_UNSPECIFIED
        call.resolve()
    }

    @PluginMethod
    fun stopMicStream(call: PluginCall) {
        stopMicInternal()
        peerClient?.send("audio.mic.stop", JSONObject())
        call.resolve()
    }

    @Volatile private var micEarpiece = false

    @PluginMethod
    fun setMicOutput(call: PluginCall) {
        micEarpiece = call.getString("output") == "earpiece"
        if (pcmPlayer != null) {
            routeAudio()
            pcmPlayer?.setEarpiece(micEarpiece)
        }
        call.resolve()
    }

    // The earpiece needs the phone's "communication" audio mode; speaker playback uses the normal mode.
    @Suppress("DEPRECATION")
    private fun routeAudio() {
        val am = context.getSystemService(android.content.Context.AUDIO_SERVICE) as android.media.AudioManager
        am.mode = if (micEarpiece) android.media.AudioManager.MODE_IN_COMMUNICATION else android.media.AudioManager.MODE_NORMAL
        if (android.os.Build.VERSION.SDK_INT >= 31) {
            val ear = am.availableCommunicationDevices.firstOrNull { it.type == android.media.AudioDeviceInfo.TYPE_BUILTIN_EARPIECE }
            if (micEarpiece && ear != null) am.setCommunicationDevice(ear) else am.clearCommunicationDevice()
        } else {
            am.isSpeakerphoneOn = false
        }
    }

    private fun stopMicInternal() {
        (context.getSystemService(android.content.Context.AUDIO_SERVICE) as android.media.AudioManager).let {
            it.mode = android.media.AudioManager.MODE_NORMAL
            if (android.os.Build.VERSION.SDK_INT >= 31) it.clearCommunicationDevice()
        }
        micStreamClient?.stop()
        micStreamClient = null
        pcmPlayer?.stop()
        pcmPlayer = null
        opusPlayer?.stop()
        opusPlayer = null
    }

    private val pendingMicPcDiagnose = java.util.concurrent.ConcurrentHashMap<String, PluginCall>()

    @PluginMethod
    fun micDiagnose(call: PluginCall) {
        val player = pcmPlayer
        if (player == null) {
            val ret = JSObject()
            ret.put("trackExists", false)
            ret.put("note", "No mic stream is active right now - start listening on the PC first, then run this.")
            call.resolve(ret)
            return
        }
        val diag = player.diagnose()
        val ret = JSObject()
        val keys = diag.keys()
        while (keys.hasNext()) {
            val k = keys.next()
            ret.put(k, diag.get(k))
        }

        // The phone-side checks above can only see its own playback pipeline (frames arriving, the
        // track actually playing, this phone's own volume) - they're structurally blind to the PC's
        // half: a muted or zero-level Windows mic input, or the wrong/disconnected device selected,
        // all produce a perfectly healthy-looking stream of silent audio with no error anywhere. That
        // was the gap in the previous "everything looks normal" result. So before settling on a
        // phone-only guess, ask the PC for its half of the picture and fold both into one diagnosis.
        val client = liveClient()
        if (client == null) {
            ret.put("diagnosis", phoneOnlyMicDiagnosis(diag))
            call.resolve(ret)
            return
        }
        val id = UUID.randomUUID().toString()
        pendingMicPcDiagnose[id] = call
        client.send("audio.mic.diagnose", JSONObject(), id)
        scope.launch {
            kotlinx.coroutines.delay(4_000)
            // Timed out waiting on the PC - still give the phone-side read rather than nothing.
            pendingMicPcDiagnose.remove(id)?.let {
                ret.put("diagnosis", phoneOnlyMicDiagnosis(diag) + " (Couldn't also check the PC's side just now - its microphone input level/mute state is unknown.)")
                it.resolve(ret)
            }
        }
    }

    private fun phoneOnlyMicDiagnosis(diag: JSONObject): String = when {
        diag.getInt("framesFed") == 0 -> "No audio data has reached the player at all yet - this is a connection/streaming problem, not a volume problem. Wait a few seconds after starting the mic and run this again."
        !diag.getBoolean("trackPlaying") -> "Audio is arriving, but the player never actually entered the playing state - this points at a device-specific AudioTrack failure. Please share this diagnosis so it can be investigated further."
        diag.getInt("systemStreamVolume") == 0 -> "Audio is arriving and playing, but this phone's own ${if (diag.getBoolean("usingEarpiece")) "call" else "media"} volume is at zero - turn it up with the volume buttons while LinkSuite is in the foreground."
        diag.optBoolean("doNotDisturbActive", false) -> "Do Not Disturb is on and may be silently muting this - check your phone's Do Not Disturb / Focus mode settings."
        !diag.optBoolean("hasAudioFocus", true) -> "Another app (a call, music, another media app) is holding this phone's audio focus, so the system is keeping this stream muted or ducked even though it's technically playing. Close or pause whatever else is playing audio, then run this again."
        diag.optBoolean("routedDeviceIsSuspect", false) -> "Audio is being routed to a Bluetooth device this phone still thinks is connected (or a virtual output) instead of the phone's own speaker/earpiece. Disconnect/forget that Bluetooth device, or turn it off, then try again."
        diag.optBoolean("writeFailing", false) -> "Audio is arriving and the player reports it's playing, but the phone's audio system has been rejecting the actual sound data (error code ${diag.optInt("lastWriteResult")}) - this is a known real-device issue where the audio hardware connection dies, often right after a Bluetooth device connects/disconnects. Listening should recover automatically within a second; if it doesn't, stop and restart listening."
        else -> "Everything on this phone's side looks normal (audio arriving, track playing, volume above zero)."
    }

    // Reply to audio.mic.diagnose - combines the PC's half (is it muted, at 0% volume, has it ever
    // actually captured real sound) with the phone-side read already gathered in micDiagnose() above.
    private fun handleMicPcDiagnose(envelope: JSONObject) {
        val call = pendingMicPcDiagnose.remove(envelope.optString("id")) ?: return
        val payload = envelope.getJSONObject("payload")
        val ret = JSObject()
        val player = pcmPlayer
        val diag = player?.diagnose()
        if (diag != null) {
            val keys = diag.keys()
            while (keys.hasNext()) { val k = keys.next(); ret.put(k, diag.get(k)) }
        }
        val running = payload.optBoolean("running", false)
        ret.put("pcMicRunning", running)
        if (running) {
            val deviceName = payload.optString("deviceName", "")
            val muted = payload.optBoolean("muted", false)
            val volumePercent = payload.optInt("volumePercent", -1)
            val everSawSound = payload.optBoolean("everSawNonSilentAudio", false)
            ret.put("pcDeviceName", deviceName)
            ret.put("pcMuted", muted)
            ret.put("pcVolumePercent", volumePercent)
            ret.put("pcEverSawNonSilentAudio", everSawSound)
            ret.put("diagnosis", when {
                diag != null && diag.getInt("framesFed") == 0 ->
                    "No audio data has reached the phone's player at all yet - this is a connection/streaming problem, not a volume problem. Wait a few seconds after starting the mic and run this again."
                muted -> "The PC's microphone (\"$deviceName\") is muted in Windows. Unmute it in Windows Sound settings (or the hardware mute switch/button, if the device has one) and try again."
                volumePercent == 0 -> "The PC's microphone (\"$deviceName\") input level is set to 0% in Windows. Raise it in Settings > Sound > Input and try again."
                !everSawSound -> "The PC is capturing from \"$deviceName\", but hasn't picked up any real sound since you started listening - everything downstream of it (streaming, playback) is working fine, so this points at the device itself: it may be unplugged, pointed away, or the wrong device may be selected as Windows' default microphone. Open Windows Sound settings, confirm \"$deviceName\" is actually the input you expect, and watch its level meter move while you talk."
                diag != null -> phoneOnlyMicDiagnosis(diag)
                else -> "The PC's microphone input looks fine (not muted, volume above zero, and it has captured real sound) - if it's still silent on this phone, it may be a phone-side playback quirk."
            })
        } else {
            ret.put("diagnosis", "The PC doesn't currently have a microphone session running - start listening first, then run this again." + (diag?.let { " (" + phoneOnlyMicDiagnosis(it) + ")" } ?: ""))
        }
        call.resolve(ret)
    }

    private fun handleAudioEnvelope(peer: PairedPeer, envelope: JSONObject) {
        if (envelope.getString("type") == "audio.mic.diagnose.result") {
            handleMicPcDiagnose(envelope)
            return
        }
        if (envelope.getString("type") == "audio.mic.error") {
            val error = JSObject()
            error.put("message", envelope.getJSONObject("payload").optString("message"))
            notifyListeners("micError", error)
            return
        }
        if (envelope.getString("type") == "audio.mic.frame") {
            val pcm = android.util.Base64.decode(envelope.getJSONObject("payload").getString("data"), android.util.Base64.DEFAULT)
            pcmPlayer?.feed(pcm)
            notifyMicFrameReceived(pcm.size)
            return
        }
        if (envelope.getString("type") != "audio.mic.stream.info") return
        val payload = envelope.getJSONObject("payload")
        if (payload.optBoolean("inline")) {
            pcmPlayer = PcmAudioPlayer(payload.getInt("sampleRate"), payload.getInt("channels"), micEarpiece, context).also { routeAudio(); it.start() }
            return
        }
        val port = payload.getInt("port")
        val token = payload.getString("token")
        val sampleRate = payload.getInt("sampleRate")
        val channels = payload.getInt("channels")
        val codec = payload.optString("codec", "pcm16")

        // Defaults to PcmAudioPlayer (guaranteed correct); only uses the
        // opt-in, unverified OpusAudioPlayer if the PC explicitly reports
        // codec:"opus" -- same precedent as the native MicActivity.kt.
        if (codec == "opus") {
            val preSkip = payload.optInt("preSkip", 0)
            val player = OpusAudioPlayer(sampleRate, channels, preSkip).also { it.start() }
            opusPlayer = player
            micStreamClient = StreamClient(peer.host, port, token, peer.certFingerprint) { type, data ->
                if (type == StreamFrameType.MIC_OPUS) {
                    player.feed(data)
                    notifyMicFrameReceived(data.size)
                }
            }.also { it.start() }
        } else {
            val player = PcmAudioPlayer(sampleRate, channels, micEarpiece, context).also { routeAudio(); it.start() }
            pcmPlayer = player
            micStreamClient = StreamClient(peer.host, port, token, peer.certFingerprint) { type, data ->
                if (type == StreamFrameType.MIC_PCM) {
                    player.feed(data)
                    notifyMicFrameReceived(data.size)
                }
            }.also { it.start() }
        }
    }

    // Fired alongside feeding each frame to the audio player (which has no
    // observable return value of its own) purely so a test harness -- or a
    // future "connected" indicator in the UI -- has something to listen
    // for confirming frames are actually arriving. Does not change what
    // the audio player does with the data.
    private fun notifyMicFrameReceived(bytes: Int) {
        val data = JSObject()
        data.put("bytes", bytes)
        notifyListeners("micFrameReceived", data)
    }

    // ---- Call-aware auto-mute (ports CallStateReporter.kt) ----
    // Reports phone call state (ringing/active/idle) to the PC so it can
    // duck/mute its own audio automatically. READ_PHONE_STATE is a runtime
    // (dangerous) permission -- the request/callback pair below follows the
    // same "degrade silently if denied" behavior CallStateReporter itself
    // already has as a second line of defense.

    @PluginMethod
    fun startCallStateReporting(call: PluginCall) {
        val client = liveClient()
        if (client == null) {
            call.reject("Not connected")
            return
        }
        if (getPermissionState("phoneState") != com.getcapacitor.PermissionState.GRANTED) {
            requestPermissionForAlias("phoneState", call, "onPhoneStatePermissionResult")
            return
        }
        beginCallStateReporting(client, call)
    }

    @PermissionCallback
    private fun onPhoneStatePermissionResult(call: PluginCall) {
        val client = liveClient()
        if (client == null) {
            call.reject("Not connected")
            return
        }
        // CallStateReporter.start() itself re-checks the permission and
        // degrades silently if it's still not granted, so this proceeds
        // either way -- matching the native app's "nice-to-have, not core"
        // treatment of this feature.
        beginCallStateReporting(client, call)
    }

    private fun beginCallStateReporting(client: PeerClient, call: PluginCall) {
        callStateReporter?.stop()
        val reporter = CallStateReporter(context, client)
        reporter.start()
        callStateReporter = reporter
        val ret = JSObject()
        ret.put("granted", getPermissionState("phoneState") == com.getcapacitor.PermissionState.GRANTED)
        call.resolve(ret)
    }

    @PluginMethod
    fun stopCallStateReporting(call: PluginCall) {
        callStateReporter?.stop()
        callStateReporter = null
        call.resolve()
    }

    // ---- Open a meeting link on the PC (ports MeetingActivity.kt) ----
    // Manual and one-shot, same as double-clicking the link at the PC: no
    // scheduling, no unattended join, no mic/camera muting from this app.

    @PluginMethod
    fun openMeetingLink(call: PluginCall) {
        val client = liveClient()
        if (client == null) {
            call.reject("Not connected")
            return
        }
        val url = call.getString("url")
        if (url.isNullOrBlank()) {
            call.reject("url is required")
            return
        }
        pendingMeetingCall = call
        client.send("meeting.open", JSONObject().put("url", url))
    }

    private fun handleMeetingEnvelope(envelope: JSONObject) {
        if (envelope.getString("type") != "meeting.open.result") return
        val call = pendingMeetingCall ?: return
        pendingMeetingCall = null
        val payload = envelope.getJSONObject("payload")
        val ret = JSObject()
        ret.put("ok", payload.optBoolean("ok", false))
        if (!payload.optBoolean("ok", false)) {
            ret.put("error", payload.optString("error", "unknown error"))
        }
        call.resolve(ret)
    }

    // ---- Zoom scheduled auto-join ----
    // Schedule a meeting link to be opened on the PC at a future time, with camera/mic muted and a
    // screenshot afterwards (LinkSuite.Service.Platform.ZoomAutomationService does the actual work).
    // zoom.join.result arrives unprompted, whenever the PC fires - not in response to any call from
    // here - so it's handled separately below from the request/response calls.

    @PluginMethod
    fun scheduleZoomJoin(call: PluginCall) {
        val client = liveClient()
        if (client == null) {
            call.reject("Not connected")
            return
        }
        val url = call.getString("url")
        val joinAtUtc = call.getString("joinAtUtc") // ISO-8601, e.g. from JS Date#toISOString()
        // "once" (default) or "weekly"; when weekly, weekdays is an array of 0-6 (Sunday=0, matching
        // JS Date#getDay()) and joinAtUtc supplies only the time-of-day + an anchor date - the PC
        // works out each actual future occurrence itself (ZoomAutomationService.NextWeeklyOccurrence).
        val recurrence = call.getString("recurrence") ?: "once"
        val weekdaysArray = call.getArray("weekdays")
        if (url.isNullOrBlank() || joinAtUtc.isNullOrBlank()) {
            call.reject("url and joinAtUtc are required")
            return
        }
        pendingZoomScheduleCall = call
        val payload = JSONObject().put("url", url).put("joinAtUtc", joinAtUtc).put("recurrence", recurrence)
        if (weekdaysArray != null) {
            val weekdaysJson = org.json.JSONArray()
            for (i in 0 until weekdaysArray.length()) weekdaysJson.put(weekdaysArray.getInt(i))
            payload.put("weekdays", weekdaysJson)
        }
        client.send("zoom.schedule", payload)
    }

    @PluginMethod
    fun listZoomSchedules(call: PluginCall) {
        val client = liveClient()
        if (client == null) {
            call.reject("Not connected")
            return
        }
        pendingZoomListCall = call
        client.send("zoom.list", JSONObject())
    }

    @PluginMethod
    fun cancelZoomJoin(call: PluginCall) {
        val client = liveClient()
        if (client == null) {
            call.reject("Not connected")
            return
        }
        val scheduleId = call.getString("scheduleId")
        if (scheduleId.isNullOrBlank()) {
            call.reject("scheduleId is required")
            return
        }
        pendingZoomCancelCall = call
        client.send("zoom.cancel", JSONObject().put("scheduleId", scheduleId))
    }

    private fun handleZoomEnvelope(envelope: JSONObject) {
        when (envelope.getString("type")) {
            "zoom.schedule.result" -> {
                val call = pendingZoomScheduleCall ?: return
                pendingZoomScheduleCall = null
                val payload = envelope.getJSONObject("payload")
                val ret = JSObject()
                ret.put("ok", payload.optBoolean("ok", false))
                if (payload.optBoolean("ok", false)) {
                    ret.put("scheduleId", payload.optString("scheduleId"))
                    ret.put("joinAtUtc", payload.optString("joinAtUtc"))
                } else {
                    ret.put("error", payload.optString("error", "unknown error"))
                }
                call.resolve(ret)
            }
            "zoom.cancel.result" -> {
                val call = pendingZoomCancelCall ?: return
                pendingZoomCancelCall = null
                val payload = envelope.getJSONObject("payload")
                call.resolve(JSObject().put("ok", payload.optBoolean("ok", false)))
            }
            "zoom.list.result" -> {
                val call = pendingZoomListCall ?: return
                pendingZoomListCall = null
                val payload = envelope.getJSONObject("payload")
                val ret = JSObject()
                ret.put("ok", payload.optBoolean("ok", false))
                val schedulesIn = payload.optJSONArray("schedules") ?: org.json.JSONArray()
                val schedulesOut = com.getcapacitor.JSArray()
                for (i in 0 until schedulesIn.length()) {
                    val s = schedulesIn.getJSONObject(i)
                    val out = JSObject()
                    out.put("id", s.optString("id"))
                    out.put("joinAtUtc", s.optString("joinAtUtc"))
                    out.put("meetingUrl", s.optString("meetingUrl"))
                    out.put("status", s.optString("status"))
                    out.put("recurrence", s.optString("recurrence", "once"))
                    val weekdaysIn = s.optJSONArray("weekdays") ?: org.json.JSONArray()
                    val weekdaysOut = com.getcapacitor.JSArray()
                    for (j in 0 until weekdaysIn.length()) weekdaysOut.put(weekdaysIn.getInt(j))
                    out.put("weekdays", weekdaysOut)
                    schedulesOut.put(out)
                }
                ret.put("schedules", schedulesOut)
                call.resolve(ret)
            }
            "zoom.join.result" -> {
                // Unprompted - the PC fires this on its own schedule, not in response to a call from
                // here. Save the screenshot (if any) straight to Downloads, same as the manual
                // "Save screenshot" button, without the user having to do anything, then tell the
                // WebView so it can show what happened.
                val payload = envelope.getJSONObject("payload")
                val ok = payload.optBoolean("ok", false)
                val data = JSObject()
                data.put("scheduleId", payload.optString("scheduleId"))
                data.put("ok", ok)
                if (ok) {
                    val screenshotBase64 = payload.optString("screenshot", "")
                    if (screenshotBase64.isNotEmpty()) {
                        val name = savePngToDownloads(screenshotBase64, "linksuite-zoom-autojoin")
                        data.put("savedAs", name)
                    }
                    if (payload.has("note")) data.put("note", payload.optString("note"))
                } else {
                    data.put("error", payload.optString("error", "unknown error"))
                }
                notifyListeners("zoomAutoJoinResult", data)
            }
        }
    }

    // ---- PC system stats (ports StatsActivity.kt) ----
    // One-shot per call; the web UI polls by calling this repeatedly
    // (StatsActivity.kt polled every 2s while its screen was open -- same
    // idea, just driven from JS with setInterval instead of a Compose
    // LaunchedEffect loop).

    @PluginMethod
    fun requestStats(call: PluginCall) {
        val client = liveClient()
        if (client == null) {
            call.reject("Not connected")
            return
        }
        pendingStatsCall = call
        client.send("stats.request", JSONObject())
    }

    private fun handleStatsEnvelope(envelope: JSONObject) {
        if (envelope.getString("type") != "stats.snapshot") return
        val call = pendingStatsCall ?: return
        pendingStatsCall = null
        val payload = envelope.getJSONObject("payload")
        val ret = JSObject()
        ret.put("cpuPercent", payload.optDouble("cpuPercent", 0.0))
        ret.put("totalRamMb", payload.optLong("totalRamMb", 0))
        ret.put("usedRamMb", payload.optLong("usedRamMb", 0))
        val processes = com.getcapacitor.JSArray()
        val topProcesses = payload.optJSONArray("topProcesses")
        if (topProcesses != null) {
            for (i in 0 until topProcesses.length()) {
                val p = topProcesses.getJSONObject(i)
                val entry = JSObject()
                entry.put("name", p.getString("name"))
                entry.put("pid", p.getInt("pid"))
                entry.put("memMb", p.getLong("memMb"))
                processes.put(entry)
            }
        }
        ret.put("topProcesses", processes)

        // Additive detail: CPU identity/clock, GPU usage, disk throughput+capacity. Each is forwarded
        // only if the PC sent it, so an older PC build (or this exact plugin before this change) still
        // works fine; the web UI treats any of these as optional too.
        payload.optJSONObject("cpu")?.let { c ->
            val cpu = JSObject()
            cpu.put("name", c.optString("name", ""))
            cpu.put("cores", c.optInt("cores", 0))
            cpu.put("threads", c.optInt("threads", 0))
            cpu.put("mhz", c.optLong("mhz", 0))
            cpu.put("percent", c.optDouble("percent", 0.0))
            ret.put("cpu", cpu)
        }
        payload.optJSONObject("gpu")?.let { g ->
            val gpu = JSObject()
            gpu.put("available", g.optBoolean("available", false))
            if (g.has("name")) gpu.put("name", g.optString("name"))
            if (g.has("percent")) gpu.put("percent", g.optDouble("percent"))
            if (g.has("vramTotalMb")) gpu.put("vramTotalMb", g.optLong("vramTotalMb"))
            if (g.has("note")) gpu.put("note", g.optString("note"))
            ret.put("gpu", gpu)
        }
        payload.optJSONObject("disk")?.let { d ->
            val disk = JSObject()
            disk.put("available", d.optBoolean("available", false))
            if (d.has("percent")) disk.put("percent", d.optDouble("percent"))
            if (d.has("readBytesPerSec")) disk.put("readBytesPerSec", d.optLong("readBytesPerSec"))
            if (d.has("writeBytesPerSec")) disk.put("writeBytesPerSec", d.optLong("writeBytesPerSec"))
            val drivesIn = d.optJSONArray("drives")
            val drivesOut = com.getcapacitor.JSArray()
            if (drivesIn != null) {
                for (i in 0 until drivesIn.length()) {
                    val dr = drivesIn.getJSONObject(i)
                    val e = JSObject()
                    e.put("name", dr.optString("name", ""))
                    e.put("totalGb", dr.optDouble("totalGb", 0.0))
                    e.put("freeGb", dr.optDouble("freeGb", 0.0))
                    drivesOut.put(e)
                }
            }
            disk.put("drives", drivesOut)
            ret.put("disk", disk)
        }

        call.resolve(ret)
    }

    // ---- Remote terminal (ports TerminalPlugin.cs on the PC side) ----
    // One command in flight at a time, same pattern as screenshot/meeting/
    // stats above. The PC runs the command via cmd.exe and streams back its
    // combined stdout/stderr and exit code -- see TerminalPlugin.cs for why
    // this intentionally runs an arbitrary command rather than going
    // through an allow-list like app.launch does.

    @PluginMethod
    fun runTerminalCommand(call: PluginCall) {
        val client = liveClient()
        if (client == null) {
            call.reject("Not connected")
            return
        }
        val command = call.getString("command")
        if (command.isNullOrBlank()) {
            call.reject("command is required")
            return
        }
        pendingTerminalCall = call
        client.send("terminal.exec", JSONObject().put("command", command))
    }

    private fun handleTerminalEnvelope(envelope: JSONObject) {
        if (envelope.getString("type") != "terminal.result") return
        val call = pendingTerminalCall ?: return
        pendingTerminalCall = null
        val payload = envelope.getJSONObject("payload")
        val ret = JSObject()
        ret.put("output", payload.optString("output", ""))
        ret.put("exitCode", payload.optInt("exitCode", -1))
        call.resolve(ret)
    }
}
