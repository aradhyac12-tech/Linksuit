package com.linksuite.app.ui

import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.compose.foundation.layout.*
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Modifier
import androidx.compose.ui.unit.dp
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.lifecycle.lifecycleScope
import com.journeyapps.barcodescanner.ScanContract
import com.journeyapps.barcodescanner.ScanOptions
import com.linksuite.app.transport.PairedPeer
import com.linksuite.app.transport.PairingClient
import com.linksuite.app.transport.PairingResult
import com.linksuite.app.transport.PairingStore
import kotlinx.coroutines.launch
import org.json.JSONObject

/**
 * Pairing flow: scan the PC tray icon's QR (host/port/code) or type the
 * 6-digit code manually when the PC is discovered on the LAN. Stores only
 * the device identity + the certificate fingerprint captured during the
 * handshake — never a Windows credential. See PairingClient for the TOFU
 * (trust-on-first-pairing) logic and docs/PROTOCOL.md for the full flow.
 */
class PairingActivity : ComponentActivity() {
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContent {
            MaterialTheme { PairingScreen() }
        }
    }

    @Composable
    fun PairingScreen() {
        var host by remember { mutableStateOf("") }
        var port by remember { mutableStateOf("52122") }
        var code by remember { mutableStateOf("") }
        var status by remember { mutableStateOf<String?>(null) }
        var inProgress by remember { mutableStateOf(false) }

        // The PC tray's QR encodes {"host":..,"port":..,"code":..} — see
        // TrayIconHost.ShowPairingCode. A successful scan just fills the
        // same fields the manual-entry path uses; pairing itself is identical.
        val scanLauncher = rememberLauncherForActivityResult(ScanContract()) { result ->
            val raw = result.contents ?: return@rememberLauncherForActivityResult
            try {
                val json = JSONObject(raw)
                host = json.getString("host")
                port = json.optInt("port", 52122).toString()
                code = json.getString("code")
            } catch (e: Exception) {
                status = "Unrecognized QR code"
            }
        }

        Column(Modifier.fillMaxSize().padding(24.dp), verticalArrangement = Arrangement.spacedBy(12.dp)) {
            Text("Pair with your PC", style = MaterialTheme.typography.headlineSmall)
            Text("On the PC, open the LinkSuite tray icon and choose \"Pair new device\", " +
                "then enter its address and the code shown here.")

            OutlinedTextField(value = host, onValueChange = { host = it }, label = { Text("PC address (IP or hostname)") })
            OutlinedTextField(value = port, onValueChange = { port = it }, label = { Text("Port") })
            OutlinedTextField(value = code, onValueChange = { code = it }, label = { Text("6-digit code") })

            Button(
                enabled = !inProgress && host.isNotBlank() && code.length == 6,
                onClick = {
                    inProgress = true
                    status = "Waiting for approval on the PC…"
                    lifecycleScope.launch {
                        val result = PairingClient().pair(host, port.toIntOrNull() ?: 52122, code)
                        inProgress = false
                        when (result) {
                            is PairingResult.Success -> {
                                PairingStore(this@PairingActivity).savePeer(
                                    PairedPeer(
                                        deviceId = result.deviceId,
                                        host = host,
                                        port = port.toIntOrNull() ?: 52122,
                                        certFingerprint = result.certFingerprint
                                    )
                                )
                                status = "Paired!"
                                finish()
                            }
                            is PairingResult.Rejected -> status = "Rejected: ${result.reason}"
                            PairingResult.Timeout -> status = "Timed out waiting for the PC."
                        }
                    }
                }
            ) {
                Text(if (inProgress) "Pairing…" else "Pair")
            }

            Button(onClick = {
                scanLauncher.launch(ScanOptions().setOrientationLocked(false).setBeepEnabled(false))
            }) {
                Text("Scan QR instead")
            }

            status?.let { Text(it, style = MaterialTheme.typography.bodyMedium) }
        }
    }
}
