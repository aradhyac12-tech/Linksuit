package com.linksuite.app.ui

import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.compose.foundation.layout.*
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Modifier
import androidx.compose.ui.unit.dp
import com.linksuite.app.plugins.OpusAudioPlayer
import com.linksuite.app.plugins.PcmAudioPlayer
import com.linksuite.app.transport.LinkSession
import com.linksuite.app.transport.PairingStore
import com.linksuite.app.transport.StreamClient
import com.linksuite.app.transport.StreamFrameType
import org.json.JSONObject

/**
 * Listens to the PC's microphone. Defaults to PcmAudioPlayer (guaranteed
 * correct, no codec guesswork); only uses the opt-in OpusAudioPlayer if the
 * PC explicitly reports codec:"opus" (i.e. MicPlugin.UseOpus was turned on
 * and verified — see that file's header).
 */
class MicActivity : ComponentActivity() {
    private var streamClient: StreamClient? = null
    private var pcmPlayer: PcmAudioPlayer? = null
    private var opusPlayer: OpusAudioPlayer? = null

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContent { MaterialTheme { MicScreen() } }
    }

    override fun onDestroy() {
        streamClient?.stop()
        pcmPlayer?.stop()
        opusPlayer?.stop()
        LinkSession.current()?.send("audio.mic.stop", JSONObject())
        super.onDestroy()
    }

    @Composable
    fun MicScreen() {
        var status by remember { mutableStateOf("Connecting…") }
        val client = LinkSession.current()
        val peer = remember { PairingStore(this@MicActivity).getPairedPeer() }

        DisposableEffect(Unit) {
            client?.onMessage("audio") { envelope ->
                if (envelope.getString("type") != "audio.mic.stream.info") return@onMessage
                val payload = envelope.getJSONObject("payload")
                val port = payload.getInt("port")
                val token = payload.getString("token")
                val sampleRate = payload.getInt("sampleRate")
                val channels = payload.getInt("channels")
                val codec = payload.optString("codec", "pcm16")

                if (peer == null) { status = "Not paired"; return@onMessage }

                val expectFrame: StreamFrameType
                if (codec == "opus") {
                    val preSkip = payload.optInt("preSkip", 0)
                    val player = OpusAudioPlayer(sampleRate, channels, preSkip).also { it.start() }
                    opusPlayer = player
                    expectFrame = StreamFrameType.MIC_OPUS
                    status = "Listening (Opus)…"
                    streamClient = StreamClient(peer.host, port, token, peer.certFingerprint) { type, data ->
                        if (type == expectFrame) player.feed(data)
                    }.also { it.start() }
                } else {
                    val player = PcmAudioPlayer(sampleRate, channels).also { it.start() }
                    pcmPlayer = player
                    expectFrame = StreamFrameType.MIC_PCM
                    status = "Listening (PCM)…"
                    streamClient = StreamClient(peer.host, port, token, peer.certFingerprint) { type, data ->
                        if (type == expectFrame) player.feed(data)
                    }.also { it.start() }
                }
            }
            client?.send("audio.mic.start", JSONObject())
            onDispose {
                streamClient?.stop()
                pcmPlayer?.stop()
                opusPlayer?.stop()
                client?.send("audio.mic.stop", JSONObject())
            }
        }

        Column(Modifier.fillMaxSize().padding(24.dp)) {
            Text("PC Microphone", style = MaterialTheme.typography.headlineSmall)
            Spacer(Modifier.height(16.dp))
            Text(status)
        }
    }
}
