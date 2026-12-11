package com.linksuite.app.transport

import android.content.Context
import android.content.Intent
import android.net.Uri
import androidx.core.content.FileProvider
import java.io.File

/**
 * Launches an RDP session to the paired PC. There is no universally
 * registered `rdp://` URI scheme across RDP clients, so this writes a
 * standard `.rdp` connection file (just host/port — no credential, no
 * saved password) and hands it to Android via ACTION_VIEW. Any installed
 * RDP client that registers for the .rdp file type (Microsoft Remote
 * Desktop / "Windows App" included) will offer to open it; the user still
 * types their PIN inside that app's own session, same as sitting at the PC.
 */
object RdpLauncher {

    fun launch(context: Context, host: String, port: Int = 3389): Boolean {
        val rdpContent = buildString {
            appendLine("full address:s:$host:$port")
            appendLine("prompt for credentials:i:1") // always show Windows' own login prompt
            appendLine("authentication level:i:2")
        }

        val dir = File(context.cacheDir, "rdp").apply { mkdirs() }
        val file = File(dir, "linksuite-${System.currentTimeMillis()}.rdp")
        file.writeText(rdpContent)

        val uri: Uri = FileProvider.getUriForFile(context, "${context.packageName}.fileprovider", file)
        val intent = Intent(Intent.ACTION_VIEW).apply {
            setDataAndType(uri, "application/rdp")
            addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_ACTIVITY_NEW_TASK)
        }

        return if (intent.resolveActivity(context.packageManager) != null) {
            context.startActivity(intent)
            true
        } else {
            // No RDP client installed — send the user to get one rather than failing silently.
            val marketIntent = Intent(Intent.ACTION_VIEW,
                Uri.parse("market://details?id=com.microsoft.rdc.androidx"))
                .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
            if (marketIntent.resolveActivity(context.packageManager) != null) {
                context.startActivity(marketIntent)
            }
            false
        }
    }
}
