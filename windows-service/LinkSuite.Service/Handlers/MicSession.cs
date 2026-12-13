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
        // Windows' per-app microphone privacy setting is the single most common cause of "it says the
        // mic is in use, but there's no sound": when access for desktop apps is turned off, WASAPI's
        // capture device still opens successfully and StartRecording() doesn't throw - it just hands
        // back a stream of silent (all-zero) buffers forever, with no error anywhere. Checking this
        // consent flag up front turns that into an error the phone actually shows, instead of a
        // capture session that looks healthy end to end but carries nothing.
        if (MicrophonePrivacyBlocked())
            return (null, "Windows is blocking microphone access for desktop apps. Open Settings > " +
                          "Privacy & security > Microphone and turn on \"Let desktop apps access your microphone\".");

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

    // Registry flag Windows itself maintains for the "classic apps" (Win32) bucket of the microphone
    // privacy toggle. "Deny" (or the key being absent, which some Windows builds use to mean the same
    // thing) blocks every non-UWP app, this one included; anything else (notably "Allow") is fine.
    private static bool MicrophonePrivacyBlocked()
    {
        try
        {
            const string root = @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone";
            // "Let desktop apps access your microphone" - the toggle that actually governs this app.
            using (var nonPackaged = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(root + @"\NonPackaged"))
            {
                if (nonPackaged?.GetValue("Value") is string v)
                    return v.Equals("Deny", StringComparison.OrdinalIgnoreCase);
            }
            // Older Windows builds, or this one without the NonPackaged split: fall back to the
            // device-wide "Allow apps to access your microphone" master switch.
            using var master = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(root);
            return master?.GetValue("Value") is string mv && mv.Equals("Deny", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false; // can't tell; let WasapiCapture try rather than block on an inconclusive check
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
