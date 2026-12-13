using NAudio.Wave;

namespace LinkSuite.Service.Platform;

/// <summary>Converts captured audio (any channel count; float32, PCM 16/24/32) to mono 16-bit PCM.</summary>
internal static class PcmConvert
{
    public static bool IsSupported(WaveFormat wf)
    {
        var std = Standard(wf);
        return std.Channels >= 1 && std.SampleRate > 0 &&
               (std.Encoding == WaveFormatEncoding.IeeeFloat ? std.BitsPerSample == 32
                : std.Encoding == WaveFormatEncoding.Pcm && std.BitsPerSample is 16 or 24 or 32);
    }

    public static WaveFormat Standard(WaveFormat wf) =>
        wf is WaveFormatExtensible ext ? ext.ToStandardWaveFormat() : wf;

    public static byte[] ToMono16(byte[] buffer, int count, WaveFormat wf)
    {
        var std = Standard(wf);
        var channels = std.Channels;
        var bytesPer = std.BitsPerSample / 8;
        var frameSize = bytesPer * channels;
        var frames = count / frameSize;
        var output = new byte[frames * 2];
        var isFloat = std.Encoding == WaveFormatEncoding.IeeeFloat;

        for (var f = 0; f < frames; f++)
        {
            double sum = 0;
            var pos = f * frameSize;
            for (var c = 0; c < channels; c++)
            {
                var o = pos + c * bytesPer;
                double v;
                if (isFloat) v = BitConverter.ToSingle(buffer, o);
                else if (bytesPer == 2) v = BitConverter.ToInt16(buffer, o) / 32768.0;
                else if (bytesPer == 3) v = ((buffer[o] << 8 | buffer[o + 1] << 16 | buffer[o + 2] << 24) >> 8) / 8388608.0;
                else v = BitConverter.ToInt32(buffer, o) / 2147483648.0;
                sum += v;
            }
            var mono = sum / channels;
            if (mono > 1.0) mono = 1.0; else if (mono < -1.0) mono = -1.0;
            var s = (short)Math.Round(mono * 32767.0);
            output[f * 2] = (byte)(s & 0xFF);
            output[f * 2 + 1] = (byte)((s >> 8) & 0xFF);
        }
        return output;
    }
}
