using LinkSuite.Service.Core;
using NAudio.Wave;

namespace LinkSuite.Service.Plugins;

/// <summary>
/// Captures the PC's microphone and streams it to the phone over the
/// dedicated binary stream channel (see docs/PROTOCOL.md). Defaults to raw
/// 16-bit PCM — simple, unambiguous, no codec-config guesswork, and the
/// phone side just writes it straight to AudioTrack. ~32KB/s at 16kHz mono,
/// fine on LAN/Wi-Fi; set UseOpus=true only after verifying OpusMicEncoder
/// (see that file's header) against whatever Concentus version you actually
/// restore, and matching OpusAudioPlayer on the Android side.
/// </summary>
public class MicPlugin(StreamHub streamHub, ILogger<MicPlugin> logger) : IPlugin, IDisposable
{
    public string Type => "audio"; // envelope types: audio.mic.start / audio.mic.stop

    /// <summary>Flip to true only once OpusMicEncoder is verified against your restored Concentus version.</summary>
    public const bool UseOpus = false;

    private const int SampleRate = 16000;
    private const int FrameSamples = SampleRate / 50; // 20ms frames = 320 samples
    private const int BytesPerFrame = FrameSamples * 2; // 16-bit samples

    private WaveInEvent? _waveIn;
    private OpusMicEncoder? _opusEncoder;
    private BinaryStreamChannel? _channel;
    private CancellationTokenSource? _cts;
    private readonly List<byte> _pcmBuffer = new();

    public async Task HandleAsync(Envelope envelope, IPeerConnection connection, CancellationToken ct)
    {
        switch (envelope.Type)
        {
            case "audio.mic.start":
            {
                _cts?.Cancel();
                _cts = new CancellationTokenSource();
                var token = streamHub.RegisterPendingStream();

                object info = UseOpus
                    ? new
                    {
                        port = StreamServerHost.Port, token, sampleRate = SampleRate, channels = 1,
                        codec = "opus", preSkip = OpusMicEncoder.GetPreSkip(SampleRate)
                    }
                    : new
                    {
                        port = StreamServerHost.Port, token, sampleRate = SampleRate, channels = 1,
                        codec = "pcm16"
                    };

                await connection.SendAsync(new Envelope("audio.mic.stream.info", envelope.Id, Now(), info), ct);
                _ = RunOnceConnectedAsync(token, connection, _cts.Token);
                break;
            }
            case "audio.mic.stop":
                StopCapture();
                _cts?.Cancel();
                break;
        }
    }

    private async Task RunOnceConnectedAsync(string token, IPeerConnection connection, CancellationToken ct)
    {
        try
        {
            _channel = await streamHub.WaitForStreamAsync(token);
        }
        catch (OperationCanceledException)
        {
            logger.LogWarning("Mic stream token expired before phone connected");
            return;
        }

        StartCapture(ct);
    }

    private void StartCapture(CancellationToken ct)
    {
        StopCapture();
        if (UseOpus) _opusEncoder = new OpusMicEncoder(SampleRate, channels: 1);
        _pcmBuffer.Clear();

        _waveIn = new WaveInEvent { WaveFormat = new WaveFormat(SampleRate, 16, 1) };
        _waveIn.DataAvailable += (_, e) => OnDataAvailable(e, ct);
        _waveIn.StartRecording();
    }

    private void OnDataAvailable(WaveInEventArgs e, CancellationToken ct)
    {
        if (_channel is null) return;

        if (!UseOpus)
        {
            // Simplest correct path: ship the captured PCM straight through.
            _ = _channel.WriteFrameAsync(StreamFrameType.MicPcm, e.Buffer.AsMemory(0, e.BytesRecorded), ct);
            return;
        }

        _pcmBuffer.AddRange(e.Buffer.AsSpan(0, e.BytesRecorded).ToArray());
        while (_pcmBuffer.Count >= BytesPerFrame)
        {
            var frameBytes = _pcmBuffer.GetRange(0, BytesPerFrame).ToArray();
            _pcmBuffer.RemoveRange(0, BytesPerFrame);

            var pcm = new short[FrameSamples];
            Buffer.BlockCopy(frameBytes, 0, pcm, 0, BytesPerFrame);

            byte[]? packet;
            try
            {
                packet = _opusEncoder!.EncodeFrame(pcm);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Opus encode failed — check OpusMicEncoder against your Concentus version");
                continue;
            }

            if (packet != null) _ = _channel.WriteFrameAsync(StreamFrameType.MicOpus, packet, ct);
        }
    }

    private void StopCapture()
    {
        if (_waveIn != null)
        {
            _waveIn.StopRecording();
            _waveIn.Dispose();
            _waveIn = null;
        }
        _opusEncoder?.Dispose();
        _opusEncoder = null;
        _channel?.Dispose();
        _channel = null;
    }

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    public void Dispose()
    {
        _cts?.Cancel();
        StopCapture();
    }
}
