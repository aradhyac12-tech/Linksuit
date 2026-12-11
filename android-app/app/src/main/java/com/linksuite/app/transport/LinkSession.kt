package com.linksuite.app.transport

import android.content.Context

/**
 * App-wide holder for the single PeerClient instance, so UI screens and the
 * foreground service share one live connection instead of each opening
 * their own socket to the PC.
 */
object LinkSession {
    @Volatile
    private var client: PeerClient? = null

    fun getOrCreate(context: Context): PeerClient =
        client ?: synchronized(this) {
            client ?: PeerClient(context.applicationContext).also { client = it }
        }

    fun current(): PeerClient? = client

    fun reset() {
        client?.disconnect()
        client = null
    }
}
