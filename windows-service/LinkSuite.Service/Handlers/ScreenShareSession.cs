using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using LinkSuite.Service.Core;
using LinkSuite.Service.Platform;

namespace LinkSuite.Service.Handlers;

/// <summary>
/// One live capture of the PC's primary display, streamed to the phone as JPEG frames - the reverse
/// direction of "screenshare.*" (phone's screen -> PC, in Services.Ui). Mirrors WebcamSession's
/// lifecycle/streaming pattern exactly, swapping the camera read for a GDI screen grab.
/// </summary>
internal sealed class ScreenShareSession : IDisposable
{
    // A desktop frame compresses far worse than a webcam frame (sharp text/UI edges, not a soft, noisy
    // camera image), so this keeps a noticeably smaller max width and lower quality than WebcamSession's
    // to stay bandwidth-reasonable - this is meant to feel like watching the PC, not gaming on it.
    private const int MaxWidth = 1280;
    private const int Fps = 10;
    // Starting point only now - JpegQuality used to be a fixed 55 regardless of whether the PC could
    // keep up; AdaptiveQuality below raises this when frames are comfortably meeting the frame-rate
    // budget and drops it immediately if they start running behind, so quality only goes up when it
    // genuinely doesn't cost any speed. Range chosen so the floor still looks like a usable screen
    // share (40) and the ceiling (80) is clearly sharper than the old fixed value without turning a
    // desktop frame's file size unreasonably large.
    private static readonly AdaptiveQuality Quality = new(min: 40, max: 80, start: 55);

    private static readonly ImageCodecInfo JpegEncoder =
        ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);

    private readonly Rectangle _bounds;
    private readonly CancellationTokenSource _cts = new();
    private Stream? _stream;
    private int _disposed;

    private ScreenShareSession(Rectangle bounds) => _bounds = bounds;

    /// <summary>Caller passes the screen's size back to the phone so touch/click coordinates can be mapped.</summary>
    public int Width => _bounds.Width;
    public int Height => _bounds.Height;

    public static (ScreenShareSession? Session, string Error) TryOpen()
    {
        try
        {
            var bounds = Screen.PrimaryScreen?.Bounds
                ?? throw new InvalidOperationException("No display found.");
            // Fail fast with the same "is the PC locked?" message ScreenCapture.CapturePrimaryPng
            // already uses, rather than starting a pump that will immediately error out on every frame.
            using var probe = new Bitmap(1, 1, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(probe)) g.CopyFromScreen(bounds.Left, bounds.Top, 0, 0, new Size(1, 1));
            return (new ScreenShareSession(bounds), "");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return (null, "Couldn't capture the PC's screen (is the PC locked?).");
        }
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
            Log.Info($"Screen share pump ended ({ex.GetType().Name}: {ex.Message})");
        }
        finally
        {
            Dispose();
        }
    }

    private void Pump(Stream stream, CancellationToken ct)
    {
        var scale = _bounds.Width > MaxWidth ? (double)MaxWidth / _bounds.Width : 1.0;
        var outW = (int)Math.Round(_bounds.Width * scale);
        var outH = (int)Math.Round(_bounds.Height * scale);
        using var full = new Bitmap(_bounds.Width, _bounds.Height, PixelFormat.Format32bppArgb);
        using var small = scale < 1.0 ? new Bitmap(outW, outH, PixelFormat.Format32bppArgb) : null;
        var clock = Stopwatch.StartNew();
        var misses = 0;

        while (!ct.IsCancellationRequested)
        {
            var started = clock.ElapsedMilliseconds;
            try
            {
                using (var g = Graphics.FromImage(full))
                    g.CopyFromScreen(_bounds.Left, _bounds.Top, 0, 0, _bounds.Size, CopyPixelOperation.SourceCopy);
                misses = 0;
            }
            catch (System.ComponentModel.Win32Exception)
            {
                // Transient - happens on some PC lock/unlock or display-mode-change races. A real,
                // persistent failure (camera-equivalent of "unplugged") gives up after repeated misses,
                // same threshold WebcamSession uses.
                if (++misses > 50) break;
                Thread.Sleep(100);
                continue;
            }

            var source = full;
            if (small != null)
            {
                using var g = Graphics.FromImage(small);
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;
                g.DrawImage(full, 0, 0, outW, outH);
                source = small;
            }

            // Rebuilt every frame because Quality.Current can change frame to frame - this is a tiny
            // allocation next to a full screen grab + JPEG encode, not worth caching.
            using (var encodeParams = new EncoderParameters(1))
            {
                encodeParams.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)Quality.Current);
                using var ms = new MemoryStream();
                source.Save(ms, JpegEncoder, encodeParams);
                StreamServer.WriteFrame(stream, StreamServer.TypeScreenJpeg, ms.ToArray());
            }

            var wait = 1000 / Fps - (int)(clock.ElapsedMilliseconds - started);
            Quality.Report(wait);
            if (wait > 0) Thread.Sleep(wait);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _cts.Cancel(); } catch { }
        try { _stream?.Dispose(); } catch { }
        Log.Info("Screen share capture released");
    }
}
