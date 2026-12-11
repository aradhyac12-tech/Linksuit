using LinkSuite.Service.Core;
using OpenCvSharp;

namespace LinkSuite.Service.Plugins;

/// <summary>
/// Streams the PC's webcam to the phone over the dedicated binary stream
/// channel (see docs/PROTOCOL.md) instead of base64-in-JSON — JPEG frames
/// at 15fps would otherwise both bloat ~33% from base64 and stall clipboard/
/// file messages queued behind them on the control socket.
/// </summary>
public class WebcamPlugin(StreamHub streamHub, ILogger<WebcamPlugin> logger) : IPlugin, IDisposable
{
    public string Type => "webcam";
    private CancellationTokenSource? _streamCts;
    private VideoCapture? _capture;

    public async Task HandleAsync(Envelope envelope, IPeerConnection connection, CancellationToken ct)
    {
        switch (envelope.Type)
        {
            case "webcam.start":
            {
                _streamCts?.Cancel();
                _streamCts = new CancellationTokenSource();
                var token = streamHub.RegisterPendingStream();

                await connection.SendAsync(new Envelope("webcam.stream.info", envelope.Id,
                    Now(), new { port = StreamServerHost.Port, token }), ct);

                _ = RunOnceConnectedAsync(token, connection, _streamCts.Token);
                break;
            }
            case "webcam.stop":
                StopCapture();
                _streamCts?.Cancel();
                break;
        }
    }

    private async Task RunOnceConnectedAsync(string token, IPeerConnection connection, CancellationToken ct)
    {
        BinaryStreamChannel channel;
        try
        {
            channel = await streamHub.WaitForStreamAsync(token);
        }
        catch (OperationCanceledException)
        {
            logger.LogWarning("Webcam stream token expired before phone connected");
            return;
        }

        using (channel)
        {
            await StreamLoopAsync(channel, connection, ct);
        }
    }

    private async Task StreamLoopAsync(BinaryStreamChannel channel, IPeerConnection connection, CancellationToken ct)
    {
        _capture = new VideoCapture(0); // default webcam
        if (!_capture.IsOpened())
        {
            await connection.SendAsync(new Envelope("webcam.error", Guid.NewGuid().ToString(),
                Now(), new { message = "Could not open webcam (index 0)" }), ct);
            return;
        }

        using var frame = new Mat();
        const int targetFps = 15;
        var frameDelayMs = 1000 / targetFps;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (!_capture.Read(frame) || frame.Empty())
                {
                    await Task.Delay(frameDelayMs, ct);
                    continue;
                }

                Cv2.ImEncode(".jpg", frame, out var jpegBytes, new[] { (int)ImwriteFlags.JpegQuality, 70 });
                await channel.WriteFrameAsync(StreamFrameType.WebcamJpeg, jpegBytes, ct);

                await Task.Delay(frameDelayMs, ct);
            }
        }
        catch (OperationCanceledException) { /* normal stop */ }
        catch (IOException) { /* phone disconnected the stream socket */ }
        finally
        {
            StopCapture();
        }
    }

    private void StopCapture()
    {
        _capture?.Release();
        _capture?.Dispose();
        _capture = null;
    }

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    public void Dispose()
    {
        _streamCts?.Cancel();
        StopCapture();
    }
}
