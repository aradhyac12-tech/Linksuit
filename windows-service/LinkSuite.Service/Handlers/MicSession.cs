using System.Threading.Channels;
using LinkSuite.Service.Core;
using LinkSuite.Service.Platform;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace LinkSuite.Service.Handlers;

/// <summary>Captures the PC's default microphone and streams mono 16-bit PCM over the stream channel.</summary>
internal sealed class MicSession : IDisposable
{
    private readonly MMDevice _device;
    private readonly WasapiCapture _capture;
    private readonly Channel<byte[]> _queue = Channel.CreateBounded<byte[]>(
        new BoundedChannelOptions(200) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    private readonly CancellationTokenSource _cts = new();
    private Stream? _stream;
    private int _disposed;

    public int SampleRate { get; }

    private MicSession(MMDevice device, WasapiCapture capture)
    {
        _device = device;
        _capture = capture;
        SampleRate = PcmConvert.Standard(capture.WaveFormat).SampleRate;
        _capture.DataAvailable += (_, e) =>
        {
            if (e.BytesRecorded > 0)
                _queue.Writer.TryWrite(PcmConvert.ToMono16(e.Buffer, e.BytesRecorded, _capture.WaveFormat));
        };
        _capture.RecordingStopped += (_, e) =>
        {
            if (e.Exception != null) Log.Warn($"Microphone capture stopped: {e.Exception.Message}");
            _queue.Writer.TryComplete();
        };
    }

    public static (MicSession? Session, string Error) TryOpen()
    {
        MMDevice? device = null;
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            if (!enumerator.HasDefaultAudioEndpoint(DataFlow.Capture, Role.Console))
                return (null, "No microphone found on the PC.");
            device = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console);
            var capture = new WasapiCapture(device);
            if (!PcmConvert.IsSupported(capture.WaveFormat))
            {
                var fmt = capture.WaveFormat.ToString();
                capture.Dispose(); device.Dispose();
                return (null, $"The PC microphone uses an unsupported audio format ({fmt}).");
            }
            Log.Info($"Microphone opened: {device.FriendlyName} ({capture.WaveFormat})");
            return (new MicSession(device, capture), "");
        }
        catch (Exception ex)
        {
            Log.Warn($"Microphone open failed: {ex.Message}");
            try { device?.Dispose(); } catch { }
            return (null, "The PC microphone could not be opened (it may be in use or blocked by Windows privacy settings).");
        }
    }

    public async Task RunAsync(Stream stream, CancellationToken serverToken)
    {
        _stream = stream;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, serverToken);
        try
        {
            _capture.StartRecording();
            await foreach (var chunk in _queue.Reader.ReadAllAsync(linked.Token))
                StreamServer.WriteFrame(stream, StreamServer.TypeMicPcm, chunk);
        }
        catch (Exception ex)
        {
            Log.Info($"Microphone stream ended ({ex.GetType().Name}: {ex.Message})");
        }
        finally
        {
            Dispose();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _cts.Cancel(); } catch { }
        try { _stream?.Dispose(); } catch { }
        try { _capture.StopRecording(); } catch { }
        try { _capture.Dispose(); } catch { }
        try { _device.Dispose(); } catch { }
        _queue.Writer.TryComplete();
        Log.Info("Microphone released");
    }
}
