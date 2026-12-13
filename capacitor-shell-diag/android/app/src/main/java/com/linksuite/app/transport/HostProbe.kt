package com.linksuite.app.transport

import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.async
import kotlinx.coroutines.coroutineScope
import java.net.InetSocketAddress
import java.net.Socket

/**
 * LAN reachability check. The PC advertises every LAN address it has (Wi-Fi, Ethernet, virtual
 * adapters...) and only some of them are reachable from the phone, so we probe them all in
 * parallel and use the first (in the PC's preference order) that answers.
 */
object HostProbe {
    /** @return the first host in [hosts] order that accepts a TCP connection within [timeoutMs], or null. */
    suspend fun firstReachable(hosts: List<String>, port: Int, timeoutMs: Int = 3_000): String? = coroutineScope {
        val probes = hosts.distinct().map { h -> async(Dispatchers.IO) { if (canConnect(h, port, timeoutMs)) h else null } }
        probes.map { it.await() }.firstOrNull { it != null }
    }

    private fun canConnect(host: String, port: Int, timeoutMs: Int): Boolean = try {
        Socket().use { it.connect(InetSocketAddress(host, port), timeoutMs); true }
    } catch (_: Exception) {
        false
    }
}
