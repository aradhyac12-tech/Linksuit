using System.Diagnostics;
using System.Runtime.InteropServices;
using LinkSuite.Service.Core;
using LinkSuite.Service.Platform;

namespace LinkSuite.Service.Ui;

internal sealed class TrayHost : IDisposable
{
    private readonly NotifyIcon _icon;
    private readonly ContextMenuStrip _menu = new();
    private readonly Icon _appIcon = CreateIcon();
    private PairingQrForm? _pairForm;

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);

    public TrayHost()
    {
        _icon = new NotifyIcon
        {
            Icon = _appIcon,
            Text = "LinkSuite",
            ContextMenuStrip = _menu,
            Visible = true
        };
        _menu.Opening += (_, _) => RebuildMenu();
        _icon.DoubleClick += (_, _) => ShowPairingForm();
        Services.Devices.DevicesChanged += () =>
        {
            if (Services.Ui.IsHandleCreated) Services.Ui.BeginInvoke(UpdateTooltip);
        };
        Services.Devices.DeviceAdded += d =>
        {
            if (Services.Ui.IsHandleCreated) Services.Ui.BeginInvoke(() => ShowBalloon("Phone paired", $"\"{d.Name}\" is now paired with this PC."));
        };
        UpdateTooltip();
    }

    public void ShowBalloon(string title, string text) => _icon.ShowBalloonTip(4000, title, text, ToolTipIcon.Info);

    private void UpdateTooltip()
    {
        var n = Services.Devices.Count;
        _icon.Text = n == 0 ? "LinkSuite - no phone paired" : $"LinkSuite - {n} phone{(n == 1 ? "" : "s")} paired";
    }

    public void ShowPairingForm()
    {
        if (_pairForm is { IsDisposed: false })
        {
            _pairForm.Activate();
            return;
        }
        _pairForm = new PairingQrForm();
        _pairForm.FormClosed += (_, _) => _pairForm = null;
        _pairForm.Show();
        _pairForm.Activate();
    }

    private void RebuildMenu()
    {
        _menu.Items.Clear();

        var header = new ToolStripMenuItem("LinkSuite is running") { Enabled = false };
        _menu.Items.Add(header);
        _menu.Items.Add(new ToolStripSeparator());

        _menu.Items.Add("Pair new device...", null, (_, _) => ShowPairingForm());
        _menu.Items.Add("Run connection diagnostic", null, async (_, _) =>
            MessageBox.Show(await Diagnostics.RunAsync(), "LinkSuite diagnostic (copied to clipboard)"));
        _menu.Items.Add("Remote connection (TURN server)...", null, (_, _) =>
        {
            using var form = new TurnSettingsForm();
            form.ShowDialog();
        });
        _menu.Items.Add(PcUnlockStore.HasCredential ? "Change phone-unlock password..." : "Set up phone unlock...", null, (_, _) =>
        {
            var captured = CredentialCapture.Prompt(IntPtr.Zero);
            if (captured == null) return; // cancelled
            var (domain, username, password) = captured.Value;
            PcUnlockStore.SaveCredential(domain, username, password);
            var hasKey = Services.Devices.List().Any(d => d.UnlockPublicKeyDer != null);
            MessageBox.Show(hasKey
                    ? "Saved. Phone unlock is ready to use at the lock screen."
                    : "Saved. Now open LinkSuite on your phone and tap \"Set up phone unlock\" there too " +
                      "so it can register its fingerprint/face key with this PC.",
                "LinkSuite");
        });

        var devices = Services.Devices.List();
        var paired = new ToolStripMenuItem($"Paired devices ({devices.Count})");
        if (devices.Count == 0)
        {
            paired.DropDownItems.Add(new ToolStripMenuItem("None yet") { Enabled = false });
        }
        else
        {
            foreach (var d in devices)
            {
                var last = d.LastSeen?.ToLocalTime().ToString("g") ?? "never connected";
                var item = new ToolStripMenuItem($"Remove \"{d.Name}\"  (last seen {last})");
                var id = d.Id;
                var name = d.Name;
                item.Click += (_, _) =>
                {
                    if (MessageBox.Show($"Remove \"{name}\"? It will have to be paired again to reconnect.",
                            "LinkSuite", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
                    Services.Devices.Remove(id);
                    Services.Server.Disconnect(id);
                };
                paired.DropDownItems.Add(item);
            }
            paired.DropDownItems.Add(new ToolStripSeparator());
            paired.DropDownItems.Add("Remove all devices", null, (_, _) =>
            {
                if (MessageBox.Show("Remove every paired device? Each phone will have to be paired again.",
                        "LinkSuite", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
                Services.Devices.RemoveAll();
                Services.Server.DisconnectAll();
            });
        }
        _menu.Items.Add(paired);
        _menu.Items.Add(new ToolStripSeparator());

        _menu.Items.Add(Toggle("Start with Windows", Autostart.IsEnabled(), on =>
        {
            Services.Settings.Autostart = on;
            Services.Settings.Save();
            if (on) Autostart.Enable(); else Autostart.Disable();
        }));
        _menu.Items.Add(Toggle("Share PC clipboard with phone", Services.Settings.ShareClipboard, on =>
        {
            Services.Settings.ShareClipboard = on;
            Services.Settings.Save();
        }));
        _menu.Items.Add(Toggle("Allow remote terminal", Services.Settings.AllowTerminal, on =>
        {
            Services.Settings.AllowTerminal = on;
            Services.Settings.Save();
        }));
        _menu.Items.Add(new ToolStripSeparator());

        _menu.Items.Add("Open received files", null, (_, _) =>
            Process.Start(new ProcessStartInfo(AppPaths.ReceivedFilesDir) { UseShellExecute = true }));
        _menu.Items.Add("Open log", null, (_, _) =>
            Process.Start(new ProcessStartInfo(AppPaths.LogFile) { UseShellExecute = true }));
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add("Exit", null, (_, _) => Application.Exit());
    }

    private static ToolStripMenuItem Toggle(string text, bool isOn, Action<bool> onChange)
    {
        var item = new ToolStripMenuItem(text) { Checked = isOn, CheckOnClick = true };
        item.CheckedChanged += (_, _) => onChange(item.Checked);
        return item;
    }

    private static Icon CreateIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using var bg = new SolidBrush(Color.FromArgb(0x2F, 0x6F, 0xED));
            g.FillEllipse(bg, 1, 1, 30, 30);
            using var pen = new Pen(Color.White, 3f);
            g.DrawEllipse(pen, 6, 11, 12, 10);
            g.DrawEllipse(pen, 14, 11, 12, 10);
        }
        var handle = bmp.GetHicon();
        try
        {
            using var temp = Icon.FromHandle(handle);
            return (Icon)temp.Clone();
        }
        finally
        {
            DestroyIcon(handle);
        }
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
        _menu.Dispose();
        _appIcon.Dispose();
    }
}
