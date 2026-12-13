namespace LinkSuite.Service.Ui;

/// <summary>
/// Lightweight window that shows the phone's screen while it's being shared - the reverse direction
/// of the PC's own webcam/screenshot features (phone -> PC instead of PC -> phone). Just displays
/// whatever JPEG frame arrives; resizes to the frame's aspect ratio on first frame.
/// </summary>
internal sealed class ScreenShareViewerForm : Form
{
    private readonly PictureBox _picture;

    public ScreenShareViewerForm(string deviceName)
    {
        Text = $"LinkSuite - {deviceName}'s screen";
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(360, 640);
        MinimumSize = new Size(200, 300);
        _picture = new PictureBox { Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.Zoom };
        Controls.Add(_picture);
    }

    public void ShowFrame(byte[] jpegBytes)
    {
        using var ms = new MemoryStream(jpegBytes);
        var image = Image.FromStream(ms);
        var old = _picture.Image;
        _picture.Image = image;
        old?.Dispose();

        if (!_firstFrameSized)
        {
            _firstFrameSized = true;
            var aspect = (double)image.Height / image.Width;
            var width = Math.Min(400, Screen.PrimaryScreen?.WorkingArea.Width / 3 ?? 400);
            ClientSize = new Size(width, (int)(width * aspect));
        }
    }

    private bool _firstFrameSized;
}
