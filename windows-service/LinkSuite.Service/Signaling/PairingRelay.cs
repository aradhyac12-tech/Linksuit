using System.Text.Json.Nodes;
using LinkSuite.Service.Core;
using LinkSuite.Service.Ui;

namespace LinkSuite.Service.Signaling;

/// <summary>
/// Pairing over Supabase, for networks where the router blocks phone-to-PC traffic ("client isolation").
/// While the "Pair new device" window is open, a signaling room derived from the QR's random relay secret (rk)
/// is joined. The phone sends pair-req {rid, code, deviceName}; the PC runs the same checks and the same
/// Allow/Deny dialog as LAN pairing, then returns the new credentials encrypted (AES-GCM, key from rk).
/// Supabase never sees the credentials, and nobody without the QR can find the room or forge a request.
/// </summary>
internal sealed class PairingRelay : IDisposable
{
    private readonly object _gate = new();
    private SignalingChannel? _ch;
    private string _key = "";

    public void Start()
    {
        Services.Pairing.Opened += OnOpened;
        Services.Pairing.Closed += OnClosed;
    }

    private void OnOpened(string rk)
    {
        lock (_gate)
        {
            _ch?.Dispose();
            _key = "pair:" + rk;
            var ch = new SignalingChannel("pairing-relay", _key);
            ch.Received += (kind, data) => OnMessage(ch, kind, data);
            _ch = ch;
            ch.Start();
        }
    }

    private void OnClosed()
    {
        SignalingChannel? old;
        lock (_gate) { old = _ch; _ch = null; }
        // keep the room alive briefly so a reply that is still being sent (pair-ok) is not cut off
        if (old != null) _ = Task.Delay(4000).ContinueWith(_ => old.Dispose());
    }

    private Task OnMessage(SignalingChannel ch, string kind, JsonObject data)
    {
        if (kind == "pair-req") _ = Task.Run(() => HandleAsync(ch, data));
        return Task.CompletedTask;
    }

    private async Task HandleAsync(SignalingChannel ch, JsonObject d)
    {
        var rid = (string?)d["rid"] ?? "";
        if (rid.Length is 0 or > 32) return;
        var code = (string?)d["code"] ?? "";
        var name = Clean((string?)d["deviceName"]) ?? "Android device";
        string key;
        lock (_gate) key = _key;

        Task No(string reason) => ch.SendAsync("pair-no", new JsonObject { ["rid"] = rid, ["reason"] = reason });

        switch (Services.Pairing.Check(code))
        {
            case PairCheck.NotOpen:
                await No("Pairing isn't open on the PC. Right-click the LinkSuite tray icon and choose \"Pair new device\"."); return;
            case PairCheck.Expired:
                await No("That QR code has expired. Scan the fresh one shown in the PC's \"Pair new device\" window."); return;
            case PairCheck.Wrong:
                await No("Wrong pairing code."); return;
            case PairCheck.Busy:
                await No("Another pairing request is already waiting for approval on the PC."); return;
        }

        try
        {
            Log.Info($"Pair-relay: request from '{name}' (via Supabase)");
            var outcome = await Services.Ui.AskApprovalAsync(name, "via Supabase relay");
            if (outcome != ApprovalOutcome.Allowed)
            {
                await No(outcome == ApprovalOutcome.TimedOut
                    ? "Nobody clicked Allow on the PC in time. Scan the QR code again and click Allow right away."
                    : "Pairing was declined on the PC.");
                return;
            }

            var (device, token) = Services.Devices.AddDevice(name);
            Log.Info($"Paired '{name}' (relay) as {device.Id}");
            var secret = new JsonObject
            {
                ["deviceId"] = Services.Settings.DeviceId,
                ["authToken"] = token,
                ["pcName"] = Environment.MachineName,
                ["certFp"] = Services.CertFingerprint
            };
            var enc = SignalCrypto.RelayEncrypt(SignalCrypto.RelayKey(key, rid), rid, 2, 1,
                System.Text.Encoding.UTF8.GetBytes(secret.ToJsonString()));
            await ch.SendAsync("pair-ok", new JsonObject { ["rid"] = rid, ["enc"] = enc });
            Services.Pairing.Close();
        }
        catch (Exception ex)
        {
            Log.Warn($"Pair-relay failed: {ex.Message}");
            await No("Pairing failed on the PC. Try again.");
        }
        finally
        {
            Services.Pairing.EndApproval();
        }
    }

    private static string? Clean(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var c = new string(name.Where(ch => !char.IsControl(ch)).ToArray()).Trim();
        return c.Length == 0 ? null : (c.Length > 60 ? c[..60] : c);
    }

    public void Dispose()
    {
        Services.Pairing.Opened -= OnOpened;
        Services.Pairing.Closed -= OnClosed;
        lock (_gate) { _ch?.Dispose(); _ch = null; }
    }
}
