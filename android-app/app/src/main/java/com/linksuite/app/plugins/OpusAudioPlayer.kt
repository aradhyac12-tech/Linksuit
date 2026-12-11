package com.linksuite.app.plugins

import android.media.*
import java.nio.ByteBuffer
import java.nio.ByteOrder

/**
 * OPT-IN, UNVERIFIED — the PC side (MicPlugin.UseOpus) defaults to false,
 * sending raw PCM (decoded by PcmAudioPlayer.kt) instead of this. Only wire
 * this up after:
 *   1. Confirming OpusMicEncoder.cs on the PC side actually compiles and
 *      runs against your restored Concentus version (it currently throws
 *      NotSupportedException by design — see that file's header).
 *   2. Testing the CSD construction below on your actual phone. Android's
 *      Opus-via-MediaCodec path needs three codec-specific-data buffers —
 *      csd-0 an "OpusHead" header (RFC 7845 §5.1), csd-1 pre-skip in
 *      nanoseconds, csd-2 seek pre-roll in nanoseconds — built the same way
 *      ExoPlayer's OpusUtil does. The math here is correct per spec, but
 *      there is no Android runtime in the environment this was written in,
 *      and OEM Opus MediaCodec implementations have a real history of
 *      quirks. If a device's decoder rejects or garbles the stream, stay on
 *      PcmAudioPlayer for that device rather than debugging this blind.
 */
class OpusAudioPlayer(private val sampleRate: Int, private val channels: Int, private val preSkipSamples: Int) {

    private var codec: MediaCodec? = null
    private var audioTrack: AudioTrack? = null

    fun start() {
        val format = MediaFormat().apply {
            setString(MediaFormat.KEY_MIME, MediaFormat.MIMETYPE_AUDIO_OPUS)
            setInteger(MediaFormat.KEY_SAMPLE_RATE, sampleRate)
            setInteger(MediaFormat.KEY_CHANNEL_COUNT, channels)
            setByteBuffer("csd-0", buildOpusHead())
            setByteBuffer("csd-1", nanosBuffer(preSkipSamples * 1_000_000_000L / sampleRate))
            setByteBuffer("csd-2", nanosBuffer(80_000_000L)) // seek pre-roll; nominal for a live (non-seekable) stream
        }

        val channelConfig = if (channels == 1) AudioFormat.CHANNEL_OUT_MONO else AudioFormat.CHANNEL_OUT_STEREO
        val minBufferSize = AudioTrack.getMinBufferSize(sampleRate, channelConfig, AudioFormat.ENCODING_PCM_16BIT)
        audioTrack = AudioTrack.Builder()
            .setAudioAttributes(
                AudioAttributes.Builder()
                    .setUsage(AudioAttributes.USAGE_VOICE_COMMUNICATION)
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

        codec = MediaCodec.createDecoderByType(MediaFormat.MIMETYPE_AUDIO_OPUS).apply {
            setCallback(object : MediaCodec.Callback() {
                override fun onInputBufferAvailable(codec: MediaCodec, index: Int) {
                    val packet = pendingPackets.poll()
                    val buffer = codec.getInputBuffer(index) ?: return
                    if (packet != null) {
                        buffer.clear()
                        buffer.put(packet)
                        codec.queueInputBuffer(index, 0, packet.size, System.nanoTime() / 1000, 0)
                    } else {
                        codec.queueInputBuffer(index, 0, 0, 0, 0)
                    }
                }

                override fun onOutputBufferAvailable(codec: MediaCodec, index: Int, info: MediaCodec.BufferInfo) {
                    val buffer = codec.getOutputBuffer(index) ?: return
                    val pcm = ByteArray(info.size)
                    buffer.get(pcm)
                    audioTrack?.write(pcm, 0, pcm.size)
                    codec.releaseOutputBuffer(index, false)
                }

                override fun onError(codec: MediaCodec, e: MediaCodec.CodecException) { /* log in real build */ }
                override fun onOutputFormatChanged(codec: MediaCodec, format: MediaFormat) { }
            })
            configure(format, null, null, 0)
            start()
        }
    }

    private val pendingPackets = java.util.concurrent.ConcurrentLinkedQueue<ByteArray>()

    /** Called with each MIC_OPUS frame from StreamClient. */
    fun feed(opusPacket: ByteArray) {
        pendingPackets.add(opusPacket)
    }

    fun stop() {
        try { codec?.stop(); codec?.release() } catch (_: Exception) {}
        try { audioTrack?.stop(); audioTrack?.release() } catch (_: Exception) {}
        codec = null
        audioTrack = null
    }

    private fun buildOpusHead(): ByteBuffer {
        val buf = ByteBuffer.allocate(19).order(ByteOrder.LITTLE_ENDIAN)
        buf.put("OpusHead".toByteArray(Charsets.US_ASCII)) // magic
        buf.put(1) // version
        buf.put(channels.toByte())
        buf.putShort(preSkipSamples.toShort())
        buf.putInt(sampleRate)
        buf.putShort(0) // output gain
        buf.put(0) // channel mapping family (0 = mono/stereo)
        buf.flip()
        return buf
    }

    private fun nanosBuffer(value: Long): ByteBuffer =
        ByteBuffer.allocate(8).order(ByteOrder.LITTLE_ENDIAN).putLong(value).apply { flip() }
}
