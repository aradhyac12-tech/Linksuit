package com.linksuite.app.ui

import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Modifier
import androidx.compose.ui.unit.dp
import com.linksuite.app.transport.LinkSession
import kotlinx.coroutines.delay
import org.json.JSONObject

data class ProcessInfo(val name: String, val pid: Int, val memMb: Long)

class StatsActivity : ComponentActivity() {
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContent { MaterialTheme { StatsScreen() } }
    }

    @Composable
    fun StatsScreen() {
        var cpuPercent by remember { mutableStateOf(0f) }
        var totalRamMb by remember { mutableStateOf(0L) }
        var processes by remember { mutableStateOf(listOf<ProcessInfo>()) }

        val client = LinkSession.current()

        DisposableEffect(Unit) {
            client?.onMessage("stats") { envelope ->
                if (envelope.getString("type") != "stats.snapshot") return@onMessage
                val payload = envelope.getJSONObject("payload")
                cpuPercent = payload.optDouble("cpuPercent", 0.0).toFloat()
                totalRamMb = payload.optLong("totalRamMb", 0)
                val list = payload.optJSONArray("topProcesses") ?: return@onMessage
                processes = (0 until list.length()).map { i ->
                    val p = list.getJSONObject(i)
                    ProcessInfo(p.getString("name"), p.getInt("pid"), p.getLong("memMb"))
                }
            }
            onDispose { }
        }

        // Poll every 2s while this screen is open.
        LaunchedEffect(Unit) {
            while (true) {
                client?.send("stats.request", JSONObject())
                delay(2000)
            }
        }

        Column(Modifier.fillMaxSize().padding(24.dp)) {
            Text("System Stats", style = MaterialTheme.typography.headlineSmall)
            Spacer(Modifier.height(16.dp))
            Text("CPU: ${"%.1f".format(cpuPercent)}%")
            Text("Total RAM: ${totalRamMb} MB")
            Spacer(Modifier.height(16.dp))
            Text("Top processes", style = MaterialTheme.typography.titleMedium)
            LazyColumn {
                items(processes) { p ->
                    Text("${p.name} (pid ${p.pid}) — ${p.memMb} MB")
                }
            }
        }
    }
}
