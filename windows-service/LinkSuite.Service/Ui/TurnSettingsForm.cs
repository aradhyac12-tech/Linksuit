using LinkSuite.Service.Core;

namespace LinkSuite.Service.Ui;

/// <summary>
/// Lets the user configure a TURN relay for the remote (off-LAN) WebRTC path. Without one, WebRTC only has
/// Google's public STUN server, which can tell the two sides their public IP but cannot relay traffic -
/// so on a restrictive network (symmetric NAT, which is how most mobile carriers' CGNAT behaves) the direct
/// connection attempt will simply time out. LinkSuite still works in that case (it falls back to a slower
/// Supabase-tunnelled relay - see RelayLink.kt/RelayStream.cs), but a configured TURN server is what lets
/// the "remote" path actually behave like real peer-to-peer instead of always falling back to the slow path.
/// This was previously only settable by hand-editing settings.json or an environment variable; this dialog
/// is the first UI for it.
/// </summary>
internal sealed class TurnSettingsForm : Form
{
    private readonly TextBox _urls = new() { Dock = DockStyle.Top };
    private readonly TextBox _user = new() { Dock = DockStyle.Top };
    private readonly TextBox _cred = new() { Dock = DockStyle.Top, UseSystemPasswordChar = true };

    public TurnSettingsForm()
    {
        Text = "LinkSuite — remote connection (TURN server)";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(440, 300);
        Padding = new Padding(16);

        var intro = new Label
        {
            Dock = DockStyle.Top,
            AutoSize = false,
            Height = 95,
            Text = "Without a TURN server, remote (off-Wi-Fi) connections only work on networks that allow " +
                   "direct peer-to-peer traffic. Most mobile data connections do not, and LinkSuite falls back " +
                   "to a slower relay in that case. Enter a TURN server below to fix that. Leave blank to keep " +
                   "using the slower fallback only.\n\nLinkSuite does not run a TURN server itself — you need " +
                   "your own (e.g. coturn) or a hosted one (Twilio, Metered, Cloudflare, etc.)."
        };
        Controls.Add(intro);

        AddField("TURN URL(s), comma-separated (turn:host:3478 or turns:host:5349)", _urls);
        AddField("Username", _user);
        AddField("Credential / password", _cred);

        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, Height = 40 };
        var save = new Button { Text = "Save", DialogResult = DialogResult.OK, Width = 90 };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Width = 90 };
        save.Click += (_, _) => Save();
        buttons.Controls.Add(save);
        buttons.Controls.Add(cancel);
        Controls.Add(buttons);
        AcceptButton = save;
        CancelButton = cancel;

        Load += (_, _) =>
        {
            _urls.Text = string.Join(", ", Services.Settings.TurnUrls ?? new List<string>());
            _user.Text = Services.Settings.TurnUsername ?? "";
            _cred.Text = Services.Settings.TurnCredential ?? "";
        };
    }

    private void AddField(string label, TextBox box)
    {
        var lbl = new Label { Dock = DockStyle.Top, AutoSize = false, Height = 20, Text = label, Margin = new Padding(0, 8, 0, 2) };
        // Top-docked controls stack in reverse add order, so add the box first, then its label above it.
        Controls.Add(box);
        Controls.Add(lbl);
    }

    private void Save()
    {
        var urls = _urls.Text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(u => u.StartsWith("turn:", StringComparison.OrdinalIgnoreCase) || u.StartsWith("turns:", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (_urls.Text.Trim().Length > 0 && urls.Count == 0)
        {
            MessageBox.Show(this, "Each URL must start with \"turn:\" or \"turns:\" (e.g. turn:myserver.example.com:3478).",
                "LinkSuite", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            DialogResult = DialogResult.None;
            return;
        }
        Services.Settings.TurnUrls = urls;
        Services.Settings.TurnUsername = _user.Text.Trim();
        Services.Settings.TurnCredential = _cred.Text;
        Services.Settings.Save();
        // The new list is handed to each phone inside auth.ok on its *next* connection (IceConfig.ToJson()
        // reads Services.Settings live) - no restart needed, but an already-connected phone keeps using
        // whatever list it was given until it reconnects.
    }
}
