package com.linksuite.app.ui

import android.net.Uri
import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.compose.setContent
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.layout.*
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Modifier
import androidx.compose.ui.unit.dp
import com.linksuite.app.transport.IncomingFileReceiver
import com.linksuite.app.transport.LinkSession
import com.linksuite.app.transport.PeerClient
import org.json.JSONObject
import java.io.ByteArrayOutputStream

/**
 * Bidirectional file transfer screen (docs/PROTOCOL.md offer/chunk/ack flow).
 * Only one handler can be registered per envelope-type prefix on PeerClient,
 * so outbound-send ack matching and inbound-receive handling are combined
 * into a single dispatcher below rather than two separate onMessage("file")
 * calls (the second would silently replace the first).
 */
class FilesActivity : ComponentActivity() {
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContent { MaterialTheme { FilesScreen() } }
    }

    // transferId -> callback to resume once the PC acks our outbound offer
    private val pendingOutboundAcks = mutableMapOf<String, (JSONObject) -> Unit>()

    @Composable
    fun FilesScreen() {
        var status by remember { mutableStateOf("No file sent yet.") }
        var received by remember { mutableStateOf(listOf<String>()) }
        val client = LinkSession.current()

        DisposableEffect(Unit) {
            val incoming = IncomingFileReceiver(this@FilesActivity) { name -> received = received + name }
            client?.onMessage("file") { envelope ->
                val type = envelope.getString("type")
                if (type == "file.ack") {
                    val id = envelope.getString("id")
                    val payload = envelope.getJSONObject("payload")
                    // Only our own outbound sends have a pending callback keyed by id;
                    // an ack for a PC-initiated offer (forSend handling) has none here
                    // and is routed to IncomingFileReceiver instead via file.offer below.
                    pendingOutboundAcks.remove(id)?.invoke(payload)
                } else {
                    incoming.handle(client, envelope)
                }
            }
            onDispose { }
        }

        val pickFile = rememberLauncherForActivityResult(ActivityResultContracts.GetContent()) { uri: Uri? ->
            if (uri == null) return@rememberLauncherForActivityResult
            status = "Sending…"
            sendFile(uri, client, onDone = { ok, msg -> status = if (ok) "Sent." else "Failed: $msg" })
        }

        Column(Modifier.fillMaxSize().padding(24.dp), verticalArrangement = Arrangement.spacedBy(16.dp)) {
            Text("Files", style = MaterialTheme.typography.headlineSmall)
            Button(onClick = { pickFile.launch("*/*") }) { Text("Send file to PC") }
            Text(status)
            Text(
                "Files sent from the PC (tray → \"Send file to phone…\") are saved to " +
                    "Download/LinkSuite on this phone.",
                style = MaterialTheme.typography.bodySmall
            )
            if (received.isNotEmpty()) {
                Text("Received:", style = MaterialTheme.typography.titleMedium)
                received.forEach { Text(it) }
            }
        }
    }

    private fun sendFile(uri: Uri, client: PeerClient?, onDone: (Boolean, String) -> Unit) {
        if (client == null) { onDone(false, "Not connected"); return }
        try {
            val name = queryDisplayName(uri) ?: "file"
            val bytes = contentResolver.openInputStream(uri)?.use { it.readBytesCompat() } ?: ByteArray(0)
            val transferId = java.util.UUID.randomUUID().toString()

            pendingOutboundAcks[transferId] = { sendChunks(client, transferId, bytes, onDone) }

            // Pass transferId explicitly as the envelope id so the PC's file.offer
            // handler keys its in-progress transfer on the same id referenced
            // in subsequent file.chunk messages (and the ack matched above).
            client.send("file.offer", JSONObject().put("name", name).put("size", bytes.size), id = transferId)
        } catch (e: Exception) {
            onDone(false, e.message ?: "unknown error")
        }
    }

    private fun sendChunks(client: PeerClient, transferId: String, bytes: ByteArray, onDone: (Boolean, String) -> Unit) {
        val chunkSize = 64 * 1024
        var offset = 0
        while (offset < bytes.size) {
            val end = minOf(offset + chunkSize, bytes.size)
            val chunk = bytes.copyOfRange(offset, end)
            val isFinal = end >= bytes.size
            client.send(
                "file.chunk",
                JSONObject()
                    .put("transferId", transferId)
                    .put("data", android.util.Base64.encodeToString(chunk, android.util.Base64.NO_WRAP))
                    .put("final", isFinal)
            )
            offset = end
        }
        onDone(true, "")
    }

    private fun queryDisplayName(uri: Uri): String? {
        contentResolver.query(uri, null, null, null, null)?.use { cursor ->
            val nameIndex = cursor.getColumnIndex(android.provider.OpenableColumns.DISPLAY_NAME)
            if (cursor.moveToFirst() && nameIndex >= 0) return cursor.getString(nameIndex)
        }
        return null
    }

    private fun java.io.InputStream.readBytesCompat(): ByteArray {
        val buffer = ByteArrayOutputStream()
        copyTo(buffer)
        return buffer.toByteArray()
    }
}
