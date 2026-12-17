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
    // Separate from focusRequest itself: am.requestAudioFocus(...) can fail (another app holds
    // exclusive focus, a call is active, etc.) while still returning a request object that looks
    // perfectly fine to hold onto - so "focusRequest != null" alone was never actually telling us
    // whether focus was granted, only whether a request was *attempted*. On a real device this is
    // exactly the kind of silent failure that leaves bytes arriving and AudioTrack "playing" while
    // the OS keeps the stream ducked/muted underneath it - and the diagnostic couldn't see it.
    @Volatile private var focusGranted = false
    @Volatile private var framesFed = 0
    @Volatile private var bytesFed = 0L
    // write() return value was previously discarded entirely, so framesFed/bytesFed only ever proved
    // bytes reached this class - never that AudioTrack actually accepted them. write() can keep
    // returning a negative error (most notably ERROR_DEAD_OBJECT, a known real-device failure where
    // the underlying audio HAL/media server connection dies - e.g. after a Bluetooth device connects
    // or disconnects, or the OS reclaims the audio resource under memory pressure) indefinitely with
    // no exception and no change to play()/playState, which is exactly "bytes keep arriving, nothing
    // is ever heard" with everything upstream of this looking perfectly healthy.
    @Volatile private var lastWriteResult = 0
    @Volatile private var consecutiveWriteErrors = 0

    /// Everything the "why is there no audio" diagnostic (LinkSuitePlugin.micDiagnose) needs to tell
    /// an actual cause apart from "unknown, try again": whether a track exists and is really in
    /// PLAYSTATE_PLAYING (not just that .play() was called without throwing), the system stream
    /// volume LinkSuite doesn't control by itself, whether do-not-disturb is likely muting it, and how
    /// much data has actually reached this player - so "frames=0" vs "frames=1400, still silent"
    /// point at completely different problems (nothing arriving vs. a device/routing issue).
    @Synchronized
    fun diagnose(): org.json.JSONObject {
        val am = context?.getSystemService(Context.AUDIO_SERVICE) as? AudioManager
        val stream = if (earpiece) AudioManager.STREAM_VOICE_CALL else AudioManager.STREAM_MUSIC
        val result = org.json.JSONObject()
        result.put("trackExists", audioTrack != null)
        result.put("trackPlaying", audioTrack?.playState == AudioTrack.PLAYSTATE_PLAYING)
        result.put("trackState", audioTrack?.state) // STATE_INITIALIZED (1) vs STATE_UNINITIALIZED (0) - the latter means construction itself silently failed
        result.put("hasAudioFocus", focusGranted)
        result.put("systemStreamVolume", am?.getStreamVolume(stream) ?: -1)
        result.put("systemStreamMaxVolume", am?.getStreamMaxVolume(stream) ?: -1)
        result.put("ringerMode", am?.ringerMode) // RINGER_MODE_SILENT (0) commonly ducks media too on some OEM skins
        if (android.os.Build.VERSION.SDK_INT >= android.os.Build.VERSION_CODES.M) {
            // The do-not-disturb interruption filter lives on NotificationManager, not AudioManager -
            // this previously referenced a nonexistent AudioManager.currentInterruptionFilter, which
            // is a Kotlin compile error (caught by actually building this, not just balance-checking
            // braces - fixed here to use the correct API).
            val nm = context?.getSystemService(Context.NOTIFICATION_SERVICE) as? android.app.NotificationManager
            result.put("doNotDisturbActive", nm?.currentInterruptionFilter != android.app.NotificationManager.INTERRUPTION_FILTER_ALL)
        }
        result.put("usingEarpiece", earpiece)
        result.put("framesFed", framesFed)
        result.put("bytesFed", bytesFed)
        result.put("lastWriteResult", lastWriteResult)
        result.put("writeFailing", lastWriteResult < 0 && consecutiveWriteErrors >= 3)
        // The track can be genuinely PLAYSTATE_PLAYING and still be inaudible if Android has routed
        // its output to a device nobody can hear - most commonly a Bluetooth device the phone still
        // considers "connected" after it was actually turned off/walked away from. getRoutedDevice()
        // only reports a device once audio has actually started flowing (API 24+; null before the
        // first feed() or on older devices, which this surfaces as "unknown" rather than a false "ok").
        if (android.os.Build.VERSION.SDK_INT >= 24) {
            val routed = audioTrack?.routedDevice
            result.put("routedDeviceType", routed?.type ?: -1)
            result.put("routedDeviceIsSuspect", routed != null && routed.type in SUSPECT_ROUTED_DEVICE_TYPES)
        }
        return result
    }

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
            // requestAudioFocus()'s return value is the actual grant/deny result - AUDIOFOCUS_REQUEST_FAILED
            // means some other app or system state (an active call, another app holding exclusive
            // focus) kept us from getting it, and feed()/play() will still "succeed" while the OS
            // keeps the output ducked or muted underneath. Previously this result was discarded, so
            // focusRequest was set (and "hasAudioFocus" reported true) regardless of whether the
            // request was actually granted.
            val result = am.requestAudioFocus(request)
            focusRequest = request
            focusGranted = result == AudioManager.AUDIOFOCUS_REQUEST_GRANTED
        } catch (_: Exception) {
            // Focus is a best-effort nicety here, not a requirement for play() to work -
            // never let a focus-request failure block actual playback.
        }
    }

    private companion object {
        // Bluetooth and "remote submix"/digital devices the phone can believe are still the active
        // route even after they've actually gone away or gone idle - a common real-device cause of
        // "everything reports fine, still silent" that volume/focus checks alone can't catch.
        val SUSPECT_ROUTED_DEVICE_TYPES = setOf(
            android.media.AudioDeviceInfo.TYPE_BLUETOOTH_A2DP,
            android.media.AudioDeviceInfo.TYPE_BLUETOOTH_SCO,
            android.media.AudioDeviceInfo.TYPE_REMOTE_SUBMIX,
        )
    }

    @Synchronized
    fun feed(pcm: ByteArray) {
        val result = audioTrack?.write(pcm, 0, pcm.size) ?: AudioTrack.ERROR_INVALID_OPERATION
        lastWriteResult = result
        framesFed++
        bytesFed += pcm.size
        if (result < 0) {
            consecutiveWriteErrors++
            // A handful of consecutive negative results (as opposed to one-off, which can happen
            // harmlessly e.g. right at start/stop) means the track is stuck rejecting every write -
            // most commonly ERROR_DEAD_OBJECT once the underlying audio HAL connection has died.
            // There's no way to recover a dead AudioTrack in place; tearing it down and building a
            // fresh one (same approach as setEarpiece() already uses) is the only fix, and doing it
            // automatically here means a transient real-device audio-server hiccup doesn't just
            // silently end playback for the rest of the session with no recourse but restarting the
            // whole feature.
            if (consecutiveWriteErrors == 3) {
                android.util.Log.w("PcmAudioPlayer", "AudioTrack.write failing repeatedly (last result=$result) - recreating the track")
                stop()
                start()
                consecutiveWriteErrors = 0
            }
        } else {
            consecutiveWriteErrors = 0
        }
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
