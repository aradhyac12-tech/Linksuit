package com.linksuite.app.plugin

import android.media.AudioAttributes
import android.media.AudioFormat
import android.media.AudioTrack

/**
 * Default mic-playback path: writes the PC's raw 16-bit PCM frames straight
 * to AudioTrack. No codec, no CSD header guesswork — the deliberately
 * boring, guaranteed-correct counterpart to OpusAudioPlayer (which stays
 * opt-in pending real-device verification — see that file's header).
 */
class PcmAudioPlayer(private val sampleRate: Int, channels: Int, private var earpiece: Boolean = false) {
    private val channelConfig = if (channels == 1) AudioFormat.CHANNEL_OUT_MONO else AudioFormat.CHANNEL_OUT_STEREO
    private var audioTrack: AudioTrack? = null

    @Synchronized
    fun setEarpiece(value: Boolean) {
        if (value == earpiece) return
        earpiece = value
        stop()
        start()
    }

    @Synchronized
    fun start() {
        val minBufferSize = AudioTrack.getMinBufferSize(sampleRate, channelConfig, AudioFormat.ENCODING_PCM_16BIT)
        audioTrack = AudioTrack.Builder()
            .setAudioAttributes(
                AudioAttributes.Builder()
                    .setUsage(if (earpiece) AudioAttributes.USAGE_VOICE_COMMUNICATION else AudioAttributes.USAGE_MEDIA)
                    .setContentType(AudioAttributes.CONTENT_TYPE_SPEECH)
                    .build()
            )
            .setAudioFormat(
                AudioFormat.Builder()
                    .setSampleRate(sampleRate)
                    .setChannelMask(channelConfig)
                    .setEncoding(AudioFormat.ENCODING_PCM_16BIT)
                    .build()
            )
            .setBufferSizeInBytes(minBufferSize * 2)
            .build()
        audioTrack?.play()
    }

    @Synchronized
    fun feed(pcm: ByteArray) {
        audioTrack?.write(pcm, 0, pcm.size)
    }

    @Synchronized
    fun stop() {
        try { audioTrack?.stop(); audioTrack?.release() } catch (_: Exception) {}
        audioTrack = null
    }
}
