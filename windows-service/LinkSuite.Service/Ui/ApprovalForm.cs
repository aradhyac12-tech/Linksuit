using System.Runtime.InteropServices;

namespace LinkSuite.Service.Ui;

internal enum ApprovalOutcome { Allowed, Denied, TimedOut }

internal sealed class ApprovalForm : Form
{
    private const int ApprovalSeconds = 120;

    private readonly System.Windows.Forms.Timer _tick = new() { Interval = 1000 };
    private readonly Label _countdown = new() { Left = 16, Top = 152, Width = 240, Height = 20 };
    private int _remaining = ApprovalSeconds;

    /// <summary>True when the dialog closed because nobody answered (as opposed to Deny).</summary>
    public bool TimedOut { get; private set; }

    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool FlashWindow(IntPtr hWnd, bool invert);

    public ApprovalForm(string deviceName, string remote)
    {
        Text = "LinkSuite - Allow this device?";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterScreen;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = true;
        TopMost = true;
        ClientSize = new Size(460, 190);

        Controls.Add(new Label
        {
            Left = 16, Top = 16, Width = 428, Height = 120,
            Text = $"\"{deviceName}\" ({remote}) wants to pair with this PC.\n\n" +
                   "Once allowed, it stays paired until you remove it from the LinkSuite tray menu. " +
                   "A paired phone can use the clipboard, files, screenshot, terminal, brightness and power controls on this PC.\n\n" +
                   "Only allow it if you just scanned the code yourself."
        });
        Controls.Add(_countdown);
        UpdateCountdown();

        var allow = new Button { Text = "Allow", DialogResult = DialogResult.OK, Left = 268, Top = 148, Width = 88, Height = 28 };
        var deny = new Button { Text = "Deny", DialogResult = DialogResult.Cancel, Left = 364, Top = 148, Width = 80, Height = 28 };
        Controls.Add(allow);
        Controls.Add(deny);
        CancelButton = deny; // Enter/Esc never approve by accident

        _tick.Tick += (_, _) =>
        {
            _remaining--;
            UpdateCountdown();
            if (_remaining > 0) return;
            _tick.Stop();
            TimedOut = true;
            DialogResult = DialogResult.Cancel;
        };
        Shown += (_, _) =>
        {
            // Windows may refuse to steal focus from another app: raise, force and flash so it can't be missed.
            Activate();
            BringToFront();
            SetForegroundWindow(Handle);
            FlashWindow(Handle, true);
            _tick.Start();
        };
        FormClosed += (_, _) => _tick.Dispose();
    }

    private void UpdateCountdown() =>
        _countdown.Text = $"Auto-declines in {_remaining / 60}:{_remaining % 60:D2}";
}
