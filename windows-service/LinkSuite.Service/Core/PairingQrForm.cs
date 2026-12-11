using System.Text.Json;
using System.Windows.Forms;
using QRCoder;

namespace LinkSuite.Service.Core;

/// <summary>
/// Small popup shown from the tray's "Pair new device" action: renders a QR
/// encoding {host, port, code} so the phone can skip manual entry. The code
/// itself still goes through PairingCodeManager's normal single-use/2-minute
/// validation — the QR is just a convenience for typing, not a separate
/// trust mechanism.
/// </summary>
public static class PairingQrForm
{
    public static void ShowFor(string code, int port)
    {
        var payload = JsonSerializer.Serialize(new { host = GetLocalIpAddress(), port, code });

        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(payload, QRCodeGenerator.ECCLevel.Q);
        using var qrCode = new PngByteQRCode(data);
        var bytes = qrCode.GetGraphic(10);

        using var ms = new MemoryStream(bytes);
        var image = System.Drawing.Image.FromStream(ms);

        var form = new Form
        {
            Text = "LinkSuite Pairing",
            Width = 360,
            Height = 440,
            StartPosition = FormStartPosition.CenterScreen,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false
        };
        var pictureBox = new PictureBox
        {
            Image = image,
            SizeMode = PictureBoxSizeMode.Zoom,
            Dock = DockStyle.Top,
            Height = 300
        };
        var label = new Label
        {
            Text = $"Code: {code}\nExpires in 2 minutes.",
            Dock = DockStyle.Bottom,
            Height = 60,
            TextAlign = System.Drawing.ContentAlignment.MiddleCenter,
            Font = new System.Drawing.Font("Segoe UI", 12)
        };
        form.Controls.Add(pictureBox);
        form.Controls.Add(label);
        form.Show();
    }

    private static string GetLocalIpAddress()
    {
        foreach (var ip in System.Net.Dns.GetHostEntry(System.Net.Dns.GetHostName()).AddressList)
        {
            if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                return ip.ToString();
        }
        return "127.0.0.1";
    }
}
