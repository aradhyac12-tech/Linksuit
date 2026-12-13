using System.Diagnostics;
using LinkSuite.Service.Core;
using OpenCvSharp;

namespace LinkSuite.Service.Handlers;

/// <summary>One live webcam capture, streamed as JPEG frames over the stream channel.</summary>
internal sealed class WebcamSession : IDisposable
{
    private const int MaxWidth = 960;
    private const int Fps = 15;
    private const int JpegQuality = 70;

    private readonly VideoCapture _cap;
    private readonly CancellationTokenSource _cts = new();
    private Stream? _stream;
    private int _disposed;

    private WebcamSession(VideoCapture cap) => _cap = cap;

    /// <summary>Opens the first webcam. Returns null and an explanation if none can be used.</summary>
    public static (WebcamSession? Session, string Error) TryOpen()
    {
        foreach (var api in new[] { VideoCaptureAPIs.DSHOW, VideoCaptureAPIs.MSMF, VideoCaptureAPIs.ANY })
        {
            VideoCapture? cap = null;
            try
            {
                cap = new VideoCapture(0, api);
                if (!cap.IsOpened()) { cap.Dispose(); continue; }
                cap.Set(VideoCaptureProperties.FrameWidth, 1280);
                cap.Set(VideoCaptureProperties.FrameHeight, 720);

                using var probe = new Mat();
                var ok = false;
                for (var i = 0; i < 10 && !ok; i++)
                {
                    ok = cap.Read(probe) && !probe.Empty();
                    if (!ok) Thread.Sleep(100);
                }
                if (ok)
                {
                    Log.Info($"Webcam opened via {api} ({probe.Width}x{probe.Height})");
                    return (new WebcamSession(cap), "");
                }
                cap.Dispose();
            }
            catch (Exception ex)
            {
                Log.Warn($"Webcam open via {api} failed: {ex.Message}");
                try { cap?.Dispose(); } catch { }
            }
        }
        return (null, "No webcam found on the PC, or another app is using it.");
    }

    public async Task RunAsync(Stream stream, CancellationToken serverToken)
    {
        _stream = stream;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, serverToken);
        try
        {
            await Task.Run(() => Pump(stream, linked.Token));
        }
        catch (Exception ex)
        {
            Log.Info($"Webcam pump ended ({ex.GetType().Name}: {ex.Message})");
        }
        finally
        {
            Dispose();
        }
    }

    private void Pump(Stream stream, CancellationToken ct)
    {
        using var frame = new Mat();
        using var small = new Mat();
        var encode = new[] { new ImageEncodingParam(ImwriteFlags.JpegQuality, JpegQuality) };
        var clock = Stopwatch.StartNew();
        var misses = 0;

        while (!ct.IsCancellationRequested)
        {
            var started = clock.ElapsedMilliseconds;
            if (!_cap.Read(frame) || frame.Empty())
            {
                if (++misses > 50) break; // camera went away (unplugged / taken by another app)
                Thread.Sleep(40);
                continue;
            }
            misses = 0;

            var source = frame;
            if (frame.Width > MaxWidth)
            {
                var scale = (double)MaxWidth / frame.Width;
                Cv2.Resize(frame, small, new OpenCvSharp.Size(MaxWidth, (int)(frame.Height * scale)));
                source = small;
            }

            Cv2.ImEncode(".jpg", source, out var jpeg, encode);
            StreamServer.WriteFrame(stream, StreamServer.TypeWebcamJpeg, jpeg);

            var wait = 1000 / Fps - (int)(clock.ElapsedMilliseconds - started);
            if (wait > 0) Thread.Sleep(wait);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _cts.Cancel(); } catch { }
        try { _stream?.Dispose(); } catch { }
        try { _cap.Release(); _cap.Dispose(); } catch { }
        Log.Info("Webcam released");
    }
}
