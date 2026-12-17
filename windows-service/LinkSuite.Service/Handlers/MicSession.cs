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

    // "Audio arrives at the phone and plays fine, but there's still no sound" is exactly the gap the
    // existing phone-side diagnostic (PcmAudioPlayer.diagnose()) can't see: it can only tell you frames
    // are arriving and the track is playing, not whether what's actually *in* those frames is real
    // sound or silence. A WASAPI capture that's muted, has its input level at 0%, or is listening to
    // the wrong/disconnected device all produce a perfectly healthy-looking stream of all-zero PCM
    // buffers - no exception, no error, frames flowing the whole time. This flag is the other half of
    // the picture: true the moment any buffer actually contains a sample above the noise floor.
    private volatile bool _everSawNonSilentAudio;
    private long _framesSeen;

    public int SampleRate { get; }

    private MicSession(MMDevice device, WasapiCapture capture)
    {
        _device = device;
        _capture = capture;
        SampleRate = PcmConvert.Standard(capture.WaveFormat).SampleRate;
        _capture.DataAvailable += (_, e) =>
        {
            if (e.BytesRecorded > 0)
            {
                var mono16 = PcmConvert.ToMono16(e.Buffer, e.BytesRecorded, _capture.WaveFormat);
                Interlocked.Increment(ref _framesSeen);
                if (!_everSawNonSilentAudio && HasAudibleSample(mono16))
                    _everSawNonSilentAudio = true;
                _queue.Writer.TryWrite(mono16);
            }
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

    // 16-bit mono PCM, little-endian (PcmConvert.ToMono16's output format). A threshold well above
    // single-bit quantization/electrical noise (~1% of full scale) so a genuinely silent/muted
    // capture - which still carries a little hiss on some hardware - doesn't register as "audible".
    private const short SilenceThreshold = 350;
    private static bool HasAudibleSample(byte[] mono16)
    {
        for (var i = 0; i + 1 < mono16.Length; i += 2)
        {
            var sample = (short)(mono16[i] | (mono16[i + 1] << 8));
            if (Math.Abs((int)sample) > SilenceThreshold) return true;
        }
        return false;
    }

    /// <summary>Everything the "why is there no sound" diagnostic needs from the PC side - the
    /// counterpart to the phone's own PcmAudioPlayer.diagnose(), covering what that one structurally
    /// can't see: whether the PC's input is muted/at zero volume, and whether it has captured any real
    /// (non-silent) audio at all since this session started.</summary>
    public System.Text.Json.Nodes.JsonObject Diagnose()
    {
        string deviceName = _device.FriendlyName;
        bool muted = false;
        int volumePercent = -1;
        try
        {
            muted = _device.AudioEndpointVolume.Mute;
            volumePercent = (int)Math.Round(_device.AudioEndpointVolume.MasterVolumeLevelScalar * 100);
        }
        catch (Exception ex)
        {
            Log.Warn($"Couldn't read microphone endpoint volume for diagnostics: {ex.Message}");
        }
        return new System.Text.Json.Nodes.JsonObject
        {
            ["running"] = true,
            ["deviceName"] = deviceName,
            ["muted"] = muted,
            ["volumePercent"] = volumePercent,
            ["everSawNonSilentAudio"] = _everSawNonSilentAudio,
            ["framesSeen"] = _framesSeen
        };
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
