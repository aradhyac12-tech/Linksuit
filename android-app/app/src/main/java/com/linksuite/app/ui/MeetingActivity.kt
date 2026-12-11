package com.linksuite.app.ui

import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.compose.foundation.layout.*
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Modifier
import androidx.compose.ui.unit.dp
import com.linksuite.app.transport.LinkSession
import org.json.JSONObject

/**
 * Opens a meeting link on the PC the moment you tap the button — manual and
 * one-shot, same as double-clicking the link yourself at the PC. There is
 * no scheduling, no unattended join, and no muting of mic/camera from this
 * app; use Zoom's own "always turn off my video/mic when joining" setting
 * on the PC if you want that handled automatically every time.
 */
class MeetingActivity : ComponentActivity() {
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContent { MaterialTheme { MeetingScreen() } }
    }

    @Composable
    fun MeetingScreen() {
        var url by remember { mutableStateOf("") }
        var status by remember { mutableStateOf<String?>(null) }
        var inProgress by remember { mutableStateOf(false) }
        val client = LinkSession.current()

        DisposableEffect(Unit) {
            client?.onMessage("meeting") { envelope ->
                if (envelope.getString("type") != "meeting.open.result") return@onMessage
                inProgress = false
                val payload = envelope.getJSONObject("payload")
                status = if (payload.optBoolean("ok", false)) "Opened on PC."
                    else "Failed: ${payload.optString("error", "unknown error")}"
            }
            onDispose { }
        }

        Column(Modifier.fillMaxSize().padding(24.dp), verticalArrangement = Arrangement.spacedBy(16.dp)) {
            Text("Open Meeting on PC", style = MaterialTheme.typography.headlineSmall)
            Text(
                "Paste a Zoom/Teams/Meet link and tap Open — this launches it on " +
                    "the PC right now, same as clicking it there yourself. For muted " +
                    "mic/camera on join, set that once in Zoom's own settings on the PC.",
                style = MaterialTheme.typography.bodySmall
            )

            OutlinedTextField(value = url, onValueChange = { url = it }, label = { Text("Meeting link") })

            Button(
                enabled = !inProgress && url.isNotBlank(),
                onClick = {
                    inProgress = true
                    status = "Opening…"
                    client?.send("meeting.open", JSONObject().put("url", url))
                }
            ) {
                Text(if (inProgress) "Opening…" else "Open on PC")
            }

            status?.let { Text(it) }
        }
    }
}
