package com.linksuite.app.media

import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.os.Build
import android.support.v4.media.MediaMetadataCompat
import android.support.v4.media.session.MediaSessionCompat
import android.support.v4.media.session.PlaybackStateCompat
import androidx.core.app.NotificationCompat
import androidx.core.app.NotificationManagerCompat
import androidx.media.app.NotificationCompat.MediaStyle

/**
 * Mirrors what's playing on the paired PC as a real Android media notification: lock-screen /
 * quick-settings media controls, not just an in-app row. A MediaSessionCompat is required for the
 * system to treat this as a genuine media session (that's what makes the lock screen pick it up) -
 * the transport buttons here call back into whatever LinkSuitePlugin already uses to send
 * media.control to the PC, they don't play anything locally.
 *
 * The notification's action buttons go through a small local BroadcastReceiver rather than the
 * usual MediaButtonReceiver/ACTION_MEDIA_BUTTON dance - there's no real hardware media button to
 * intercept here, just notification taps, so a plain explicit broadcast is simpler and avoids
 * needing a second manifest-registered receiver just to re-dispatch into the session callback.
 */
class NowPlayingNotifier(
    private val context: Context,
    private val onPlayPause: () -> Unit,
    private val onNext: () -> Unit,
    private val onPrevious: () -> Unit
) {
    companion object {
        private const val CHANNEL_ID = "linksuite_now_playing"
        private const val NOTIFICATION_ID = 7610
        const val ACTION_PLAY_PAUSE = "com.linksuite.app.media.ACTION_PLAY_PAUSE"
        const val ACTION_NEXT = "com.linksuite.app.media.ACTION_NEXT"
        const val ACTION_PREVIOUS = "com.linksuite.app.media.ACTION_PREVIOUS"
    }

    private val session = MediaSessionCompat(context, "LinkSuiteNowPlaying").apply {
        setCallback(object : MediaSessionCompat.Callback() {
            override fun onPlay() = onPlayPause()
            override fun onPause() = onPlayPause()
            override fun onSkipToNext() = onNext()
            override fun onSkipToPrevious() = onPrevious()
        })
        isActive = true
    }

    private val receiver = object : BroadcastReceiver() {
        override fun onReceive(ctx: Context?, intent: Intent?) {
            when (intent?.action) {
                ACTION_PLAY_PAUSE -> onPlayPause()
                ACTION_NEXT -> onNext()
                ACTION_PREVIOUS -> onPrevious()
            }
        }
    }

    init {
        ensureChannel()
        val filter = IntentFilter().apply {
            addAction(ACTION_PLAY_PAUSE); addAction(ACTION_NEXT); addAction(ACTION_PREVIOUS)
        }
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            context.registerReceiver(receiver, filter, Context.RECEIVER_NOT_EXPORTED)
        } else {
            context.registerReceiver(receiver, filter)
        }
    }

    /** available=false (nothing playing / PC didn't report anything) clears the notification entirely. */
    fun update(available: Boolean, title: String, artist: String, playing: Boolean) {
        if (!available || (title.isBlank() && artist.isBlank())) {
            clear()
            return
        }

        session.setMetadata(
            MediaMetadataCompat.Builder()
                .putString(MediaMetadataCompat.METADATA_KEY_TITLE, title)
                .putString(MediaMetadataCompat.METADATA_KEY_ARTIST, artist)
                .build()
        )
        val state = if (playing) PlaybackStateCompat.STATE_PLAYING else PlaybackStateCompat.STATE_PAUSED
        session.setPlaybackState(
            PlaybackStateCompat.Builder()
                .setActions(
                    PlaybackStateCompat.ACTION_PLAY_PAUSE or
                        PlaybackStateCompat.ACTION_SKIP_TO_NEXT or
                        PlaybackStateCompat.ACTION_SKIP_TO_PREVIOUS
                )
                .setState(state, PlaybackStateCompat.PLAYBACK_POSITION_UNKNOWN, 1f)
                .build()
        )

        val playPauseIcon = if (playing) android.R.drawable.ic_media_pause else android.R.drawable.ic_media_play
        val notification = NotificationCompat.Builder(context, CHANNEL_ID)
            .setContentTitle(title.ifBlank { "Playing on PC" })
            .setContentText(artist)
            .setSmallIcon(android.R.drawable.ic_media_play)
            .setOngoing(playing)
            .setOnlyAlertOnce(true)
            .setPriority(NotificationCompat.PRIORITY_LOW)
            .addAction(android.R.drawable.ic_media_previous, "Previous", pendingIntentFor(ACTION_PREVIOUS))
            .addAction(playPauseIcon, "Play/Pause", pendingIntentFor(ACTION_PLAY_PAUSE))
            .addAction(android.R.drawable.ic_media_next, "Next", pendingIntentFor(ACTION_NEXT))
            .setStyle(
                MediaStyle()
                    .setMediaSession(session.sessionToken)
                    .setShowActionsInCompactView(0, 1, 2)
            )
            .build()

        NotificationManagerCompat.from(context).notify(NOTIFICATION_ID, notification)
    }

    private fun pendingIntentFor(action: String): PendingIntent {
        val intent = Intent(action).setPackage(context.packageName)
        val flags = PendingIntent.FLAG_UPDATE_CURRENT or
            (if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) PendingIntent.FLAG_IMMUTABLE else 0)
        return PendingIntent.getBroadcast(context, action.hashCode(), intent, flags)
    }

    fun clear() {
        NotificationManagerCompat.from(context).cancel(NOTIFICATION_ID)
    }

    fun release() {
        clear()
        try { context.unregisterReceiver(receiver) } catch (_: Exception) {}
        session.isActive = false
        session.release()
    }

    private fun ensureChannel() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            val nm = context.getSystemService(Context.NOTIFICATION_SERVICE) as NotificationManager
            nm.createNotificationChannel(
                NotificationChannel(CHANNEL_ID, "Now playing (from PC)", NotificationManager.IMPORTANCE_LOW)
            )
        }
    }
}
