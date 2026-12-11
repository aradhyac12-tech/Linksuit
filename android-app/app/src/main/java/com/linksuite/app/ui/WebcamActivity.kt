package com.linksuite.app.ui

import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.compose.foundation.Image
import androidx.compose.foundation.layout.*
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.asImageBitmap
import androidx.compose.ui.unit.dp
import com.linksuite.app.transport.LinkSession
import com.linksuite.app.transport.PairingStore
import com.linksuite.app.transport.StreamClient
import com.linksuite.app.transport.StreamFrameType
import org.json.JSONObject

class WebcamActivity : ComponentActivity() {
    private var streamClient: StreamClient? = null

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContent { MaterialTheme { WebcamScreen() } }
    }

    override fun onDestroy() {
        streamClient?.stop()
        LinkSession.current()?.send("webcam.stop", JSONObject())
        super.onDestroy()
    }

    @Composable
    fun WebcamScreen() {
        var frame by remember { mutableStateOf<Bitmap?>(null) }
        var error by remember { mutableStateOf<String?>(null) }
        val client = LinkSession.current()
        val peer = remember { PairingStore(this@WebcamActivity).getPairedPeer() }

        DisposableEffect(Unit) {
            client?.onMessage("webcam") { envelope ->
                when (envelope.getString("type")) {
                    "webcam.stream.info" -> {
                        val payload = envelope.getJSONObject("payload")
                        val port = payload.getInt("port")
                        val token = payload.getString("token")
                        if (peer != null) {
                            streamClient = StreamClient(
                                host = peer.host, port = port, token = token,
                                expectedFingerprint = peer.certFingerprint
                            ) { type, data ->
                                if (type == StreamFrameType.WEBCAM_JPEG) {
                                    frame = BitmapFactory.decodeByteArray(data, 0, data.size)
                                }
                            }.also { it.start() }
                        }
                    }
                    "webcam.error" -> error = envelope.getJSONObject("payload").optString("message")
                }
            }
            client?.send("webcam.start", JSONObject())
            onDispose {
                streamClient?.stop()
                client?.send("webcam.stop", JSONObject())
            }
        }

        Column(Modifier.fillMaxSize().padding(24.dp)) {
            Text("PC Camera", style = MaterialTheme.typography.headlineSmall)
            Spacer(Modifier.height(16.dp))
            error?.let { Text(it, color = MaterialTheme.colorScheme.error) }
            frame?.let {
                Image(bitmap = it.asImageBitmap(), contentDescription = "PC webcam feed", modifier = Modifier.fillMaxWidth())
            } ?: Text("Waiting for frames…")
        }
    }
}
