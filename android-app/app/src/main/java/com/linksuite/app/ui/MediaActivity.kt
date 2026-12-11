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

data class OutputDevice(val id: String, val name: String, val isDefault: Boolean)

class MediaActivity : ComponentActivity() {
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContent { MaterialTheme { MediaScreen() } }
    }

    @Composable
    fun MediaScreen() {
        var volume by remember { mutableStateOf(50f) }
        var devices by remember { mutableStateOf(listOf<OutputDevice>()) }
        val client = LinkSession.current()

        DisposableEffect(Unit) {
            client?.onMessage("media") { envelope ->
                when (envelope.getString("type")) {
                    "media.volume.result" -> volume = envelope.getJSONObject("payload").getInt("level").toFloat()
                    "media.device.list.result" -> {
                        val arr = envelope.getJSONObject("payload").getJSONArray("devices")
                        devices = (0 until arr.length()).map { i ->
                            val d = arr.getJSONObject(i)
                            OutputDevice(d.getString("id"), d.getString("name"), d.optBoolean("isDefault"))
                        }
                    }
                }
            }
            client?.send("media.volume.get", JSONObject())
            client?.send("media.device.list", JSONObject())
            onDispose { }
        }

        Column(Modifier.fillMaxSize().padding(24.dp), verticalArrangement = Arrangement.spacedBy(16.dp)) {
            Text("Media & Volume", style = MaterialTheme.typography.headlineSmall)

            Text("Volume: ${volume.toInt()}%")
            Slider(
                value = volume,
                onValueChange = { volume = it },
                onValueChangeFinished = {
                    client?.send("media.volume.set", JSONObject().put("level", volume.toInt()))
                },
                valueRange = 0f..100f
            )

            Text("Output device", style = MaterialTheme.typography.titleMedium)
            devices.forEach { d ->
                Row(verticalAlignment = androidx.compose.ui.Alignment.CenterVertically) {
                    RadioButton(
                        selected = d.isDefault,
                        onClick = { client?.send("media.device.select", JSONObject().put("deviceId", d.id)) }
                    )
                    Text(d.name)
                }
            }
        }
    }
}
