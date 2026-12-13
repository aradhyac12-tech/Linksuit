using System.Text.Json;
using LinkSuite.Service.Core;
using LinkSuite.Service.Platform;
using QRCoder;

namespace LinkSuite.Service.Ui;

/// <summary>
/// Shows the QR code + one-time code. Each code lives for <see cref="PairingCoordinator.CodeLifetime"/>;
/// the window shows a countdown and swaps in a fresh code + QR automatically when it lapses
/// (or when you click "New code"). The code is only valid while this window is open.
/// </summary>
internal sealed class PairingQrForm : Form
{
    private string _code;
    private readonly PictureBox _picture = new() { Left = 20, Top = 20, Width = 300, Height = 300, SizeMode = PictureBoxSizeMode.Zoom };
    private readonly Label _codeLabel = new() { Left = 20, Top = 326, Width = 300, Height = 22 };
    private readonly Label _status = new() { Left = 20, Top = 350, Width = 300, Height = 18 };
    private readonly ComboBox _addresses = new() { Left = 120, Top = 372, Width = 200, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly Button _newCode = new() { Text = "New code", Left = 20, Top = 406, Width = 120, Height = 28 };
    private readonly System.Windows.Forms.Timer _clock = new() { Interval = 1000 };
    private readonly Action<PairedDevice> _onPaired;

    public PairingQrForm()
    {
        _code = Services.Pairing.Open();

        Text = "LinkSuite - Pair new device";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterScreen;
        MaximizeBox = false;
        MinimizeBox = false;
        ClientSize = new Size(340, 446);

        _codeLabel.Font = new Font(Font.FontFamily, 11f, FontStyle.Bold);
        Controls.Add(_picture);
        Controls.Add(_codeLabel);
        Controls.Add(_status);
        Controls.Add(new Label { Left = 20, Top = 376, Width = 96, Height = 18, Text = "PC address:" });

        var addrs = NetworkHelper.GetLanAddresses();
        if (addrs.Count == 0) addrs.Add("127.0.0.1");
        foreach (var a in addrs) _addresses.Items.Add(a);
        _addresses.SelectedIndex = 0;
        _addresses.SelectedIndexChanged += (_, _) => RenderQr();
        Controls.Add(_addresses);

        _newCode.Click += (_, _) => Rotate();
        Controls.Add(_newCode);

        RenderQr();
        UpdateStatus();

        _clock.Tick += (_, _) => OnClock();
        _clock.Start();

        // Close automatically once a phone has been approved.
        _onPaired = _ =>
        {
            if (IsHandleCreated) BeginInvoke(Close);
        };
        Services.Devices.DeviceAdded += _onPaired;
        FormClosed += (_, _) =>
        {
            _clock.Stop();
            _clock.Dispose();
            Services.Devices.DeviceAdded -= _onPaired;
            Services.Pairing.Close();
            _picture.Image?.Dispose();
        };
    }

    /// <summary>Replaces the code (and so the QR) with a brand-new one.</summary>
    private void Rotate()
    {
        if (Services.Pairing.IsBusy) return; // a phone is waiting for Allow/Deny; don't pull the code out from under it
        _code = Services.Pairing.Open();
        RenderQr();
        UpdateStatus();
    }

    private void OnClock()
    {
        // Expired, or closed by too many wrong guesses: show a fresh one without the user doing anything.
        if (!Services.Pairing.IsLive && !Services.Pairing.IsBusy) Rotate();
        else UpdateStatus();
    }

    private void UpdateStatus()
    {
        _codeLabel.Text = "Pairing code:  " + _code;
        if (Services.Pairing.IsBusy)
        {
            _status.Text = "A phone is waiting - click Allow in the dialog.";
            _newCode.Enabled = false;
            return;
        }
        _newCode.Enabled = true;
        var left = (int)Math.Ceiling((Services.Pairing.ExpiresUtc - DateTime.UtcNow).TotalSeconds);
        if (left < 0) left = 0;
        _status.Text = $"Scan with LinkSuite on your phone. New code in {left / 60}:{left % 60:D2}";
    }

    private void RenderQr()
    {
        var payload = JsonSerializer.Serialize(new
        {
            host = _addresses.SelectedItem?.ToString() ?? "127.0.0.1",
            // Every LAN address of this PC (chosen one first) so the phone can pick the one it can reach.
            hosts = _addresses.Items.Cast<object>().Select(o => o.ToString()!)
                        .OrderBy(a => a == _addresses.SelectedItem?.ToString() ? 0 : 1).ToArray(),
            port = PeerServer.Port,
            code = _code,
            rk = Services.Pairing.RelayKey // lets the phone pair through Supabase if the LAN path is blocked
        });

        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(payload, QRCodeGenerator.ECCLevel.M);
        var png = new PngByteQRCode(data).GetGraphic(8);
        using var ms = new MemoryStream(png);
        using var decoded = Image.FromStream(ms);

        var old = _picture.Image;
        _picture.Image = new Bitmap(decoded); // copy: the stream is disposed right after this
        old?.Dispose();
    }
}
