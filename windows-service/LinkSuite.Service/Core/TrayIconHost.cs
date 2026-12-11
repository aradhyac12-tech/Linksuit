using System.Windows.Forms;

namespace LinkSuite.Service.Core;

/// <summary>
/// Always-visible tray icon. This is intentional: the service never hides
/// itself from the user, and new-device pairing requires an explicit click
/// here, not a silent background approval.
/// </summary>
public class TrayIconHost(
    PairingStore pairingStore,
    DeviceCertificateManager certs,
    PairingCodeManager pairingCodes,
    LinkSuite.Service.Plugins.FileTransferPlugin fileTransfer) : BackgroundService
{
    private NotifyIcon? _icon;

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        pairingCodes.ApprovalRequested += OnApprovalRequested;

        var thread = new Thread(() =>
        {
            var menu = new ContextMenuStrip();
            menu.Items.Add("LinkSuite Companion — running", null, (_, _) => { }).Enabled = false;
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Pair new device…", null, (_, _) => ShowPairingCode());
            menu.Items.Add("Manage paired devices…", null, (_, _) => ShowPairedDevices());
            menu.Items.Add("Send file to phone…", null, (_, _) => SendFileToPhone());
            menu.Items.Add("Permissions / allow-listed apps…", null, (_, _) => { /* settings dialog */ });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Open logs folder", null, (_, _) => { /* open %APPDATA%/LinkSuite */ });
            menu.Items.Add("Exit", null, (_, _) => Application.Exit());

            _icon = new NotifyIcon
            {
                Icon = System.Drawing.SystemIcons.Application, // replace with branded .ico
                Text = "LinkSuite Companion",
                Visible = true,
                ContextMenuStrip = menu
            };

            Application.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();

        return Task.CompletedTask;
    }

    private void ShowPairingCode()
    {
        var code = pairingCodes.GenerateCode();
        PairingQrForm.ShowFor(code, LinkServerHost.Port);
    }

    /// <summary>
    /// Called from the network thread when a device supplies a valid code.
    /// Marshals onto the UI thread to show a blocking Approve/Deny dialog —
    /// pairing never completes silently.
    /// </summary>
    private void OnApprovalRequested(string deviceName, Action approve, Action deny)
    {
        var context = System.Threading.SynchronizationContext.Current;
        void ShowDialog()
        {
            var result = MessageBox.Show(
                $"\"{deviceName}\" wants to pair with this PC.\n\nApprove?",
                "LinkSuite — Approve device",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (result == DialogResult.Yes) approve(); else deny();
        }

        if (_icon?.ContextMenuStrip?.InvokeRequired == true)
            _icon.ContextMenuStrip.Invoke(ShowDialog);
        else
            ShowDialog();
    }

    private void SendFileToPhone()
    {
        using var dialog = new OpenFileDialog { Title = "Choose a file to send to your phone" };
        if (dialog.ShowDialog() == DialogResult.OK)
        {
            _ = fileTransfer.SendFileToPhoneAsync(dialog.FileName);
        }
    }

    private void ShowPairedDevices()
    {
        var peers = pairingStore.ListPeers();
        var text = peers.Count == 0 ? "No devices paired yet." :
            string.Join("\n", peers.Select(p => $"{p.Name} (paired {p.PairedAtUtc:g})"));
        MessageBox.Show(text, "Paired devices");
    }

    public override Task StopAsync(CancellationToken cancellationToken)
    {
        pairingCodes.ApprovalRequested -= OnApprovalRequested;
        _icon!.Visible = false;
        return base.StopAsync(cancellationToken);
    }
}
