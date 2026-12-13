using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace LinkSuite.Service.Platform;

internal static class ScreenCapture
{
    private const int MaxWidth = 1920;

    public static (string Base64Png, int Width, int Height) CapturePrimaryPng()
    {
        var bounds = Screen.PrimaryScreen?.Bounds ?? throw new InvalidOperationException("No display found.");
        using var full = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppArgb);
        try
        {
            using var g = Graphics.FromImage(full);
            g.CopyFromScreen(bounds.Left, bounds.Top, 0, 0, bounds.Size, CopyPixelOperation.SourceCopy);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            throw new InvalidOperationException("Couldn't capture the screen (is the PC locked?).");
        }

        Bitmap output = full;
        Bitmap? scaled = null;
        try
        {
            if (full.Width > MaxWidth)
            {
                var h = (int)Math.Round(full.Height * (MaxWidth / (double)full.Width));
                scaled = new Bitmap(MaxWidth, h, PixelFormat.Format32bppArgb);
                using var g = Graphics.FromImage(scaled);
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.DrawImage(full, 0, 0, MaxWidth, h);
                output = scaled;
            }

            using var ms = new MemoryStream();
            output.Save(ms, ImageFormat.Png);
            return (Convert.ToBase64String(ms.ToArray()), output.Width, output.Height);
        }
        finally
        {
            scaled?.Dispose();
        }
    }
}
