using System.Drawing;
using System.Drawing.Imaging;
using LinkSuite.Service.Core;

namespace LinkSuite.Service.Plugins;

/// <summary>
/// Takes a single on-demand screenshot of the PC's primary screen and sends
/// it to the phone. This is a one-shot request/response, not a stream, so
/// it stays on the JSON control channel — one base64 PNG per tap is
/// negligible overhead next to a continuous webcam/mic feed.
/// </summary>
public class ScreenshotPlugin(ILogger<ScreenshotPlugin> logger) : IPlugin
{
    public string Type => "screenshot";

    public async Task HandleAsync(Envelope envelope, IPeerConnection connection, CancellationToken ct)
    {
        if (envelope.Type != "screenshot.request") return;

        try
        {
            var bounds = GetVirtualScreenBounds();
            using var bitmap = new Bitmap(bounds.Width, bounds.Height);
            using (var g = Graphics.FromImage(bitmap))
            {
                g.CopyFromScreen(bounds.Left, bounds.Top, 0, 0, bounds.Size);
            }

            using var ms = new MemoryStream();
            bitmap.Save(ms, ImageFormat.Png);
            var base64 = Convert.ToBase64String(ms.ToArray());

            await connection.SendAsync(new Envelope("screenshot.result", envelope.Id, Now(),
                new { ok = true, format = "png", width = bounds.Width, height = bounds.Height, data = base64 }), ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Screenshot capture failed");
            await connection.SendAsync(new Envelope("screenshot.result", envelope.Id, Now(),
                new { ok = false, error = ex.Message }), ct);
        }
    }

    /// <summary>Covers all monitors, not just the primary one.</summary>
    private static Rectangle GetVirtualScreenBounds() => System.Windows.Forms.SystemInformation.VirtualScreen;

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}
