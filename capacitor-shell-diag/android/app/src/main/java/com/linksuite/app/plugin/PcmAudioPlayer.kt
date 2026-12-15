package com.linksuite.app.plugin

import android.content.Context
import android.media.AudioAttributes
import android.media.AudioFormat
import android.media.AudioManager
import android.media.AudioTrack

/**
 * Default mic-playback path: writes the PC's raw 16-bit PCM frames straight
 * to AudioTrack. No codec, no CSD header guesswork — the deliberately
 * boring, guaranteed-correct counterpart to OpusAudioPlayer (which stays
 * opt-in pending real-device verification — see that file's header).
 *
 * Bytes-arrive-but-nothing-is-heard is almost always one of two things on a real
 * device (neither of which shows up in the CI emulator, which has no real audio
 * output and so can't catch this class of bug): (1) nobody ever asked for audio
 * focus, so some OEM audio policies silently keep the output muted/ducked even
 * though AudioTrack.play() "succeeds", or (2) the track's own stream volume
 * defaults to something other than full. Both are addressed below. If sound is
 * still missing after this, the next thing to check on-device is the phone's
 * actual STREAM_MUSIC (or STREAM_VOICE_CALL, for the earpiece path) volume and
 * whether a notification/DND policy is ducking it - that's outside what this
 * class can control.
 */
class PcmAudioPlayer(
    private val sampleRate: Int,
    channels: Int,
    private var earpiece: Boolean = false,
    private val context: Context? = null,
) {
    private val channelConfig = if (channels == 1) AudioFormat.CHANNEL_OUT_MONO else AudioFormat.CHANNEL_OUT_STEREO
    private var audioTrack: AudioTrack? = null
    private var focusRequest: android.media.AudioFocusRequest? = null

    @Synchronized
    fun setEarpiece(value: Boolean) {
        if (value == earpiece) return
        earpiece = value
        stop()
        start()
    }

    @Synchronized
    fun start() {
        val attrs = AudioAttributes.Builder()
            .setUsage(if (earpiece) AudioAttributes.USAGE_VOICE_COMMUNICATION else AudioAttributes.USAGE_MEDIA)
            .setContentType(AudioAttributes.CONTENT_TYPE_SPEECH)
            .build()
        requestAudioFocus(attrs)
        raiseStreamVolumeIfLow()
        val minBufferSize = AudioTrack.getMinBufferSize(sampleRate, channelConfig, AudioFormat.ENCODING_PCM_16BIT)
        audioTrack = AudioTrack.Builder()
            .setAudioAttributes(attrs)
            .setAudioFormat(
                AudioFormat.Builder()
                    .setSampleRate(sampleRate)
                    .setChannelMask(channelConfig)
                    .setEncoding(AudioFormat.ENCODING_PCM_16BIT)
                    .build()
            )
            .setBufferSizeInBytes(minBufferSize * 2)
            .build()
        // Builder() doesn't default this to max on every OEM skin the way the plain
        // two-arg AudioTrack constructor used to - set it explicitly so a track that
        // was created at less-than-full volume (seen on some devices depending on
        // whatever stream volume was last set for this usage/content-type pairing)
        // doesn't play back silently or near-silently.
        audioTrack?.setVolume(1.0f)
        audioTrack?.play()
    }

    // AudioTrack.setVolume(1.0f) above only sets this track's OWN gain, relative to whatever the
    // phone's system stream volume already is - it cannot make sound audible if the user's actual
    // media (or in-call, for earpiece mode) volume slider is low or at zero, which is a very common
    // real-device state for a phone whose media volume has simply never been turned up. That almost
    // certainly explains "bytes arrive, still no sound" surviving the per-track volume fix: raise the
    // matching system stream to a reasonable floor so this feature is audible by default, the same way
    // a VoIP call auto-raises in-call volume rather than relying on whatever it was left at.
    private fun raiseStreamVolumeIfLow() {
        val am = context?.getSystemService(Context.AUDIO_SERVICE) as? AudioManager ?: return
        try {
            val stream = if (earpiece) AudioManager.STREAM_VOICE_CALL else AudioManager.STREAM_MUSIC
            val max = am.getStreamMaxVolume(stream)
            val current = am.getStreamVolume(stream)
            val floor = (max * 0.6f).toInt().coerceAtLeast(1)
            if (current < floor) am.setStreamVolume(stream, floor, 0) // flags=0: no volume-UI popup
        } catch (_: Exception) {
            // Never let a volume-floor nicety block actual playback.
        }
    }

    private fun requestAudioFocus(attrs: AudioAttributes) {
        val am = context?.getSystemService(Context.AUDIO_SERVICE) as? AudioManager ?: return
        try {
            val request = android.media.AudioFocusRequest.Builder(AudioManager.AUDIOFOCUS_GAIN_TRANSIENT)
                .setAudioAttributes(attrs)
                .setWillPauseWhenDucked(false)
                .build()
            am.requestAudioFocus(request)
            focusRequest = request
        } catch (_: Exception) {
            // Focus is a best-effort nicety here, not a requirement for play() to work -
            // never let a focus-request failure block actual playback.
        }
    }

    @Synchronized
    fun feed(pcm: ByteArray) {
        audioTrack?.write(pcm, 0, pcm.size)
    }

    @Synchronized
    fun stop() {
        try { audioTrack?.stop(); audioTrack?.release() } catch (_: Exception) {}
        audioTrack = null
        val am = context?.getSystemService(Context.AUDIO_SERVICE) as? AudioManager
        focusRequest?.let { runCatching { am?.abandonAudioFocusRequest(it) } }
        focusRequest = null
    }
}
