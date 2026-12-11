package com.linksuite.app.transport

import android.content.ContentValues
import android.content.Context
import android.os.Environment
import android.provider.MediaStore
import org.json.JSONObject
import java.io.OutputStream

/**
 * Handles PC -> phone file sends (docs/PROTOCOL.md offer/chunk/ack flow).
 * Writes into the public Download/LinkSuite collection via MediaStore —
 * no broad storage permission needed on modern Android, and nothing is
 * written outside that one sandboxed folder.
 */
class IncomingFileReceiver(private val context: Context, private val onReceived: (String) -> Unit) {

    private data class InTransfer(val name: String, var stream: OutputStream?, var uri: android.net.Uri?)
    private val inProgress = mutableMapOf<String, InTransfer>()

    fun handle(client: PeerClient?, envelope: JSONObject) {
        val type = envelope.getString("type")
        val payload = envelope.getJSONObject("payload")
        val transferId = envelope.getString("id")

        when (type) {
            "file.offer" -> {
                val name = payload.getString("name")
                val (stream, uri) = openDownloadStream(name)
                inProgress[transferId] = InTransfer(name, stream, uri)
                // Tell the PC this is an accept *for a PC-initiated send* (forSend=true),
                // distinct from the phone's own file.ack replies to its outbound offers.
                client?.send("file.ack", JSONObject().put("accepted", true).put("forSend", true), id = transferId)
            }
            "file.chunk" -> {
                val id = payload.getString("transferId")
                val t = inProgress[id] ?: return
                val bytes = android.util.Base64.decode(payload.getString("data"), android.util.Base64.NO_WRAP)
                t.stream?.write(bytes)
                if (payload.getBoolean("final")) {
                    t.stream?.close()
                    inProgress.remove(id)
                    onReceived(t.name)
                }
            }
        }
    }

    private fun openDownloadStream(name: String): Pair<OutputStream?, android.net.Uri?> {
        val values = ContentValues().apply {
            put(MediaStore.Downloads.DISPLAY_NAME, name)
            put(MediaStore.Downloads.RELATIVE_PATH, Environment.DIRECTORY_DOWNLOADS + "/LinkSuite")
        }
        val uri = context.contentResolver.insert(MediaStore.Downloads.EXTERNAL_CONTENT_URI, values)
        val stream = uri?.let { context.contentResolver.openOutputStream(it) }
        return stream to uri
    }
}
