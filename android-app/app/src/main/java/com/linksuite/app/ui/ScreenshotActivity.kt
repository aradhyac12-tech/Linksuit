package com.linksuite.app.ui

import android.content.ContentValues
import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.os.Bundle
import android.os.Environment
import android.provider.MediaStore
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
import org.json.JSONObject

/** One-tap PC screenshot: request -> receive base64 PNG -> show -> optional save. */
class ScreenshotActivity : ComponentActivity() {
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContent { MaterialTheme { ScreenshotScreen() } }
    }

    @Composable
    fun ScreenshotScreen() {
        var bitmap by remember { mutableStateOf<Bitmap?>(null) }
        var status by remember { mutableStateOf("Tap to capture the PC screen.") }
        var inProgress by remember { mutableStateOf(false) }
        val client = LinkSession.current()

        DisposableEffect(Unit) {
            client?.onMessage("screenshot") { envelope ->
                if (envelope.getString("type") != "screenshot.result") return@onMessage
                inProgress = false
                val payload = envelope.getJSONObject("payload")
                if (payload.optBoolean("ok", false)) {
                    val bytes = android.util.Base64.decode(payload.getString("data"), android.util.Base64.NO_WRAP)
                    bitmap = BitmapFactory.decodeByteArray(bytes, 0, bytes.size)
                    status = "Captured ${payload.optInt("width")}x${payload.optInt("height")}."
                } else {
                    status = "Failed: ${payload.optString("error", "unknown error")}"
                }
            }
            onDispose { }
        }

        Column(Modifier.fillMaxSize().padding(24.dp), verticalArrangement = Arrangement.spacedBy(16.dp)) {
            Text("PC Screenshot", style = MaterialTheme.typography.headlineSmall)

            Button(
                enabled = !inProgress,
                onClick = {
                    inProgress = true
                    status = "Capturing…"
                    client?.send("screenshot.request", JSONObject())
                }
            ) {
                Text(if (inProgress) "Capturing…" else "Take Screenshot")
            }

            Text(status)

            bitmap?.let { bmp ->
                Image(bitmap = bmp.asImageBitmap(), contentDescription = "PC screenshot", modifier = Modifier.fillMaxWidth())
                Button(onClick = { saveToDownloads(bmp) }) { Text("Save to Downloads") }
            }
        }
    }

    private fun saveToDownloads(bitmap: Bitmap) {
        val name = "linksuite-screenshot-${System.currentTimeMillis()}.png"
        val values = ContentValues().apply {
            put(MediaStore.Downloads.DISPLAY_NAME, name)
            put(MediaStore.Downloads.MIME_TYPE, "image/png")
            put(MediaStore.Downloads.RELATIVE_PATH, Environment.DIRECTORY_DOWNLOADS + "/LinkSuite")
        }
        val uri = contentResolver.insert(MediaStore.Downloads.EXTERNAL_CONTENT_URI, values) ?: return
        contentResolver.openOutputStream(uri)?.use { out ->
            bitmap.compress(Bitmap.CompressFormat.PNG, 100, out)
        }
    }
}
