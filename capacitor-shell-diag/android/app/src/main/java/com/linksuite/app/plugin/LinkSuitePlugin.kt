package com.linksuite.app.plugin

import android.content.ClipData
import android.content.ClipboardManager
import android.content.ContentValues
import android.content.Context
import android.content.Intent
import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.net.Uri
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
 * V1 scope: the connection lives as long as this plugin/Activity does (it is
 * not yet wrapped in a foreground Service), so clipboard sync works while
 * LinkSuite Companion is open, matching "PC pairing + clipboard sync" as the
 * first slice. Backgrounding it persistently is the natural next step once
 * this is verified working.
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
        Permission(strings = [Manifest.permission.CAMERA], alias = "camera")
    ]
)
class LinkSuitePlugin : Plugin() {

    private val scope = CoroutineScope(Dispatchers.Main + SupervisorJob())
    private var peerClient: PeerClient? = null

    // Incoming PC -> phone file transfers in progress, keyed by transferId.
    private data class InTransfer(val name: String, var stream: OutputStream?)
    private val incomingTransfers = mutableMapOf<String, InTransfer>()

    // Outbound phone -> PC sends awaiting the PC's file.ack before chunking starts.
    private val pendingOutboundAcks = mutableMapOf<String, () -> Unit>()

    // One screenshot request in flight at a time (matches the native app's UX).
    private var pendingScreenshotCall: PluginCall? = null

    // One meeting-open request, and one stats request, in flight at a time.
    private var pendingMeetingCall: PluginCall? = null
    private var pendingStatsCall: PluginCall? = null
    private var pendingTerminalCall: PluginCall? = null
    private var pendingBrightnessCall: PluginCall? = null
    private var pendingPowerCall: PluginCall? = null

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
    private suspend fun performPair(host: String, port: Int, code: String): JSObject {
        val result = PairingClient().pair(host, port, code)
        val ret = JSObject()
        when (result) {
            is PairingResult.Success -> {
                PairingStore(context).savePeer(
                    PairedPeer(
                        deviceId = result.deviceId,
                        host = host,
                        port = port,
                        certFingerprint = result.certFingerprint
                    )
                )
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
        try {
            val json = JSONObject(raw)
            host = json.getString("host")
            port = json.optInt("port", 52122)
            code = json.getString("code")
        } catch (e: Exception) {
            call.reject("Unrecognized QR code")
            return
        }
        scope.launch {
            val pairRet = performPair(host, port, code)
            if (pairRet.getString("status") != "paired") {
                call.resolve(pairRet)
                return@launch
            }
            beginConnect()
            val ret = JSObject()
            ret.put("status", "paired-and-connected")
            ret.put("deviceId", pairRet.getString("deviceId"))
            ret.put("host", host)
            ret.put("port", port)
            call.resolve(ret)
        }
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
        val client = PeerClient(context)
        client.onMessage("clipboard") { envelope ->
            if (envelope.getString("type") == "clipboard.push") {
                val text = envelope.getJSONObject("payload").optString("text", "")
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
        client.onMessage("stats") { envelope -> handleStatsEnvelope(envelope) }
        client.onMessage("terminal") { envelope -> handleTerminalEnvelope(envelope) }
        client.onMessage("brightness") { envelope -> handleBrightnessEnvelope(envelope) }
        client.onMessage("power") { envelope -> handlePowerEnvelope(envelope) }
        client.connect()
        peerClient = client
        return true
    }

    @PluginMethod
    fun disconnect(call: PluginCall) {
        stopWebcamInternal()
        stopMicInternal()
        callStateReporter?.stop()
        callStateReporter = null
        pendingMeetingCall = null
        pendingStatsCall = null
        pendingTerminalCall = null
        pendingBrightnessCall = null
        pendingPowerCall = null
        peerClient?.disconnect()
        peerClient = null
        call.resolve()
    }

    @PluginMethod
    fun pushClipboard(call: PluginCall) {
        val client = peerClient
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
        val client = peerClient
        if (client == null) {
            call.reject("Not connected")
            return
        }
        val transferId = UUID.randomUUID().toString()
        pendingOutboundAcks[transferId] = {
            sendFileChunks(client, transferId, bytes)
            val ret = JSObject()
            ret.put("status", "sent")
            ret.put("name", name)
            ret.put("bytes", bytes.size)
            call.resolve(ret)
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

    private fun sendFileChunks(client: PeerClient, transferId: String, bytes: ByteArray) {
        val chunkSize = 64 * 1024
        var offset = 0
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
        }
    }

    private fun handleFileEnvelope(client: PeerClient, envelope: JSONObject) {
        when (envelope.getString("type")) {
            "file.ack" -> {
                pendingOutboundAcks.remove(envelope.getString("id"))?.invoke()
            }
            "file.offer" -> {
                val payload = envelope.getJSONObject("payload")
                val name = payload.getString("name")
                val transferId = envelope.getString("id")
                val stream = openDownloadStream(name)
                incomingTransfers[transferId] = InTransfer(name, stream)
                client.send("file.ack", JSONObject().put("accepted", true).put("forSend", true), id = transferId)
            }
            "file.chunk" -> {
                val payload = envelope.getJSONObject("payload")
                val id = payload.getString("transferId")
                val t = incomingTransfers[id] ?: return
                val bytes = android.util.Base64.decode(payload.getString("data"), android.util.Base64.NO_WRAP)
                t.stream?.write(bytes)
                if (payload.getBoolean("final")) {
                    t.stream?.close()
                    incomingTransfers.remove(id)
                    val data = JSObject()
                    data.put("name", t.name)
                    notifyListeners("fileReceived", data)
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
        val client = peerClient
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
        val bytes = android.util.Base64.decode(base64, android.util.Base64.NO_WRAP)
        val bitmap = BitmapFactory.decodeByteArray(bytes, 0, bytes.size)
        val name = "linksuite-screenshot-${System.currentTimeMillis()}.png"
        val values = ContentValues().apply {
            put(MediaStore.Downloads.DISPLAY_NAME, name)
            put(MediaStore.Downloads.MIME_TYPE, "image/png")
            put(MediaStore.Downloads.RELATIVE_PATH, Environment.DIRECTORY_DOWNLOADS + "/LinkSuite")
        }
        val uri = context.contentResolver.insert(MediaStore.Downloads.EXTERNAL_CONTENT_URI, values)
        if (uri == null) {
            call.reject("Could not create download entry")
            return
        }
        context.contentResolver.openOutputStream(uri)?.use { out -> bitmap.compress(Bitmap.CompressFormat.PNG, 100, out) }
        val ret = JSObject()
        ret.put("status", "saved")
        ret.put("name", name)
        call.resolve(ret)
    }

    // ---- Webcam viewer (ports WebcamActivity's stream-open flow) ----

    @PluginMethod
    fun requestWebcamStream(call: PluginCall) {
        val client = peerClient
        if (client == null) {
            call.reject("Not connected")
            return
        }
        stopWebcamInternal() // only one webcam stream at a time, matching the native UX
        client.send("webcam.start", JSONObject())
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

    // ---- PC microphone playback (ports MicActivity's stream-open flow) ----

    @PluginMethod
    fun requestMicStream(call: PluginCall) {
        val client = peerClient
        if (client == null) {
            call.reject("Not connected")
            return
        }
        stopMicInternal() // only one mic stream at a time, matching the native UX
        client.send("audio.mic.start", JSONObject())
        call.resolve()
    }

    @PluginMethod
    fun stopMicStream(call: PluginCall) {
        stopMicInternal()
        peerClient?.send("audio.mic.stop", JSONObject())
        call.resolve()
    }

    private fun stopMicInternal() {
        micStreamClient?.stop()
        micStreamClient = null
        pcmPlayer?.stop()
        pcmPlayer = null
        opusPlayer?.stop()
        opusPlayer = null
    }

    private fun handleAudioEnvelope(peer: PairedPeer, envelope: JSONObject) {
        if (envelope.getString("type") != "audio.mic.stream.info") return
        val payload = envelope.getJSONObject("payload")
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
            val player = PcmAudioPlayer(sampleRate, channels).also { it.start() }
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
        val client = peerClient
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
        val client = peerClient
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
        val client = peerClient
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

    // ---- PC system stats (ports StatsActivity.kt) ----
    // One-shot per call; the web UI polls by calling this repeatedly
    // (StatsActivity.kt polled every 2s while its screen was open -- same
    // idea, just driven from JS with setInterval instead of a Compose
    // LaunchedEffect loop).

    @PluginMethod
    fun requestStats(call: PluginCall) {
        val client = peerClient
        if (client == null) {
            call.reject("Not connected")
            return
        }
        pendingStatsCall = call
        client.send("stats.request", JSONObject())
    }

    // Brightness: the PC side only controls a WMI-visible display (the
    // built-in panel on a laptop, typically) - a desktop with only external
    // monitors has nothing WMI can reach, so `ok:false` with an explanatory
    // `error` is an expected, non-exceptional outcome here, not a bug.
    @PluginMethod
    fun getBrightness(call: PluginCall) {
        val client = peerClient
        if (client == null) {
            call.reject("Not connected")
            return
        }
        pendingBrightnessCall = call
        client.send("brightness.get", JSONObject())
    }

    @PluginMethod
    fun setBrightness(call: PluginCall) {
        val client = peerClient
        if (client == null) {
            call.reject("Not connected")
            return
        }
        val level = call.getInt("level")
        if (level == null) {
            call.reject("level (0-100) is required")
            return
        }
        pendingBrightnessCall = call
        client.send("brightness.set", JSONObject().put("level", level.coerceIn(0, 100)))
    }

    private fun handleBrightnessEnvelope(envelope: JSONObject) {
        if (envelope.getString("type") != "brightness.result") return
        val call = pendingBrightnessCall ?: return
        pendingBrightnessCall = null
        val payload = envelope.getJSONObject("payload")
        val ret = JSObject()
        ret.put("ok", payload.optBoolean("ok", false))
        ret.put("level", payload.optInt("level", 0))
        if (!payload.isNull("error")) ret.put("error", payload.optString("error"))
        call.resolve(ret)
    }

    // Power: sleep/hibernate/restart/shutdown. The PC acks BEFORE acting on
    // restart/shutdown (it has to - the process and its TCP connection are
    // about to go away), so a resolved call here means "the PC accepted the
    // command", not "the PC has finished doing it".
    private fun sendPowerCommand(call: PluginCall, type: String) {
        val client = peerClient
        if (client == null) {
            call.reject("Not connected")
            return
        }
        pendingPowerCall = call
        client.send(type, JSONObject())
    }

    @PluginMethod fun sleepPc(call: PluginCall) = sendPowerCommand(call, "power.sleep")
    @PluginMethod fun hibernatePc(call: PluginCall) = sendPowerCommand(call, "power.hibernate")
    @PluginMethod fun restartPc(call: PluginCall) = sendPowerCommand(call, "power.restart")
    @PluginMethod fun shutdownPc(call: PluginCall) = sendPowerCommand(call, "power.shutdown")
    @PluginMethod fun cancelPcShutdown(call: PluginCall) = sendPowerCommand(call, "power.cancel")

    private fun handlePowerEnvelope(envelope: JSONObject) {
        if (envelope.getString("type") != "power.result") return
        val call = pendingPowerCall ?: return
        pendingPowerCall = null
        val payload = envelope.getJSONObject("payload")
        val ret = JSObject()
        ret.put("ok", payload.optBoolean("ok", false))
        call.resolve(ret)
    }

    private fun handleStatsEnvelope(envelope: JSONObject) {
        if (envelope.getString("type") != "stats.snapshot") return
        val call = pendingStatsCall ?: return
        pendingStatsCall = null
        val payload = envelope.getJSONObject("payload")
        val ret = JSObject()
        ret.put("cpuPercent", payload.optDouble("cpuPercent", 0.0))
        ret.put("totalRamMb", payload.optLong("totalRamMb", 0))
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
        val client = peerClient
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
