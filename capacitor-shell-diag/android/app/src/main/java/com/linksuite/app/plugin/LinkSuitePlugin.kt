package com.linksuite.app.plugin

import android.content.ClipData
import android.content.ClipboardManager
import android.content.Context
import com.getcapacitor.JSObject
import com.getcapacitor.Plugin
import com.getcapacitor.PluginCall
import com.getcapacitor.PluginMethod
import com.getcapacitor.annotation.CapacitorPlugin
import com.linksuite.app.transport.PairedPeer
import com.linksuite.app.transport.PairingClient
import com.linksuite.app.transport.PairingResult
import com.linksuite.app.transport.PairingStore
import com.linksuite.app.transport.PeerClient
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.launch
import org.json.JSONObject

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
@CapacitorPlugin(name = "LinkSuite")
class LinkSuitePlugin : Plugin() {

    private val scope = CoroutineScope(Dispatchers.Main + SupervisorJob())
    private var peerClient: PeerClient? = null

    @PluginMethod
    fun pair(call: PluginCall) {
        val host = call.getString("host")
        val port = call.getInt("port", 52122) ?: 52122
        val code = call.getString("code")
        if (host.isNullOrBlank() || code.isNullOrBlank()) {
            call.reject("host and code are required")
            return
        }

        scope.launch {
            val result = PairingClient().pair(host, port, code)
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
                    val ret = JSObject()
                    ret.put("status", "paired")
                    ret.put("deviceId", result.deviceId)
                    call.resolve(ret)
                }
                is PairingResult.Rejected -> {
                    val ret = JSObject()
                    ret.put("status", "rejected")
                    ret.put("reason", result.reason)
                    call.resolve(ret)
                }
                is PairingResult.Timeout -> {
                    val ret = JSObject()
                    ret.put("status", "timeout")
                    call.resolve(ret)
                }
            }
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
        val peer = PairingStore(context).getPairedPeer()
        if (peer == null) {
            call.reject("Not paired yet")
            return
        }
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
        client.connect()
        peerClient = client
        val ret = JSObject()
        ret.put("status", "connecting")
        call.resolve(ret)
    }

    @PluginMethod
    fun disconnect(call: PluginCall) {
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
}
