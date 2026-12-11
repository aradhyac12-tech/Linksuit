package com.linksuite.app.ui

import android.Manifest
import android.content.Intent
import android.os.Build
import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.layout.*
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Modifier
import androidx.compose.ui.unit.dp
import androidx.core.content.ContextCompat
import com.linksuite.app.transport.LinkForegroundService
import com.linksuite.app.transport.PairingStore

class MainActivity : ComponentActivity() {

    private val requestPermissions = registerForActivityResult(
        ActivityResultContracts.RequestMultiplePermissions()
    ) {
        // Whatever was granted or denied, start the service either way —
        // CallStateReporter and the camera/mic screens each check their own
        // permission before using it, so a denial just disables that one
        // feature instead of crashing the service.
        startLinkService()
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)

        // READ_PHONE_STATE (call-aware auto-mute) and CAMERA (webcam) are
        // dangerous permissions that need a runtime prompt, not just the
        // manifest declaration; POST_NOTIFICATIONS needs one on API 33+ for
        // the persistent service notification to actually show.
        val needed = buildList {
            add(Manifest.permission.READ_PHONE_STATE)
            add(Manifest.permission.CAMERA)
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                add(Manifest.permission.POST_NOTIFICATIONS)
            }
        }.filter {
            ContextCompat.checkSelfPermission(this, it) != android.content.pm.PackageManager.PERMISSION_GRANTED
        }

        if (needed.isEmpty()) {
            startLinkService()
        } else {
            requestPermissions.launch(needed.toTypedArray())
        }

        setContent {
            MaterialTheme { HomeScreen() }
        }
    }

    private fun startLinkService() {
        ContextCompat.startForegroundService(this, Intent(this, LinkForegroundService::class.java))
    }

    @Composable
    fun HomeScreen() {
        val paired = remember { PairingStore(this).getPairedPeer() != null }

        Column(Modifier.fillMaxSize().padding(24.dp), verticalArrangement = Arrangement.spacedBy(16.dp)) {
            Text("LinkSuite", style = MaterialTheme.typography.headlineMedium)

            if (!paired) {
                Button(onClick = { startActivity(Intent(this@MainActivity, PairingActivity::class.java)) }) {
                    Text("Pair with PC")
                }
            } else {
                Text("Paired. Service is running (see persistent notification).")

                Button(onClick = { openRemoteDesktop() }) {
                    Text("Open Remote Desktop")
                }
                Text(
                    "This opens an RDP connection shortcut. Your PC's own login " +
                        "screen appears — type your PIN there as usual. Nothing is " +
                        "stored or auto-entered by this app.",
                    style = MaterialTheme.typography.bodySmall
                )

                Button(onClick = { startActivity(Intent(this@MainActivity, StatsActivity::class.java)) }) { Text("System Stats") }
                Button(onClick = { startActivity(Intent(this@MainActivity, MediaActivity::class.java)) }) { Text("Media & Volume") }
                Button(onClick = { startActivity(Intent(this@MainActivity, FilesActivity::class.java)) }) { Text("Files") }
                Button(onClick = { startActivity(Intent(this@MainActivity, WebcamActivity::class.java)) }) { Text("PC Camera") }
                Button(onClick = { startActivity(Intent(this@MainActivity, MicActivity::class.java)) }) { Text("PC Microphone") }
                Button(onClick = { startActivity(Intent(this@MainActivity, ScreenshotActivity::class.java)) }) { Text("PC Screenshot") }
                Button(onClick = { startActivity(Intent(this@MainActivity, MeetingActivity::class.java)) }) { Text("Open Meeting Link") }
            }
        }
    }

    private fun openRemoteDesktop() {
        // Generates a plain .rdp connection file (host/port only, no saved
        // credential) and opens it with whatever RDP client is installed.
        // See docs/PROTOCOL.md "rdp.launch" and transport/RdpLauncher.kt.
        val peer = PairingStore(this).getPairedPeer() ?: return
        com.linksuite.app.transport.RdpLauncher.launch(this, peer.host)
    }
}
