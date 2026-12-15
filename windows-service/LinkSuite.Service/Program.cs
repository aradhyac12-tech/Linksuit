using LinkSuite.Service.Core;
using LinkSuite.Service.Handlers;
using LinkSuite.Service.Platform;
using LinkSuite.Service.Ui;

namespace LinkSuite.Service;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        // Command-line helpers (also handy for installers): no UI, no single-instance check.
        if (args.Contains("--install-autostart", StringComparer.OrdinalIgnoreCase)) { Autostart.Enable(); return 0; }
        if (args.Contains("--uninstall-autostart", StringComparer.OrdinalIgnoreCase)) { Autostart.Disable(); return 0; }

        using var singleInstance = new Mutex(true, @"Local\LinkSuite.Service.SingleInstance", out var isFirst);
        if (!isFirst) return 0;

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        Application.ThreadException += (_, e) => Log.Error($"UI thread exception: {e.Exception}");
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Error($"Unhandled exception: {e.ExceptionObject}");
        TaskScheduler.UnobservedTaskException += (_, e) => { Log.Error($"Unobserved task exception: {e.Exception}"); e.SetObserved(); };

        Log.Info($"LinkSuite service {typeof(Program).Assembly.GetName().Version} starting");

        Services.Settings = AppSettings.Load();
        if (Services.Settings.Autostart) Autostart.Enable(); // re-registered every launch, so it survives moves/updates

        Services.Devices = new DeviceStore();
        Services.Pairing = new PairingCoordinator();
        Services.Router = new CommandRouter();
        Services.Ui = new UiHost();
        Services.PcUnlock = new PcUnlockService();
        Services.PcUnlock.Start();
        Services.Zoom = new ZoomAutomationService();
        Services.Zoom.Start();

        try
        {
            var cert = CertificateStore.LoadOrCreate();
            Services.CertFingerprint = Convert.ToHexString(cert.GetCertHash(System.Security.Cryptography.HashAlgorithmName.SHA256));
            FirewallSetup.EnsureOnce(); // before listening, so Windows doesn't show its own prompt first
            Services.Server = StartControlServer(cert);

            // Binary stream channel for webcam/mic. If its port is taken, everything else still works.
            var streams = new StreamServer(cert);
            if (streams.Start()) Services.Streams = streams;

            LockState.Start();
            LockState.Changed += locked => _ = Services.Server.BroadcastAsync("lock.state", new System.Text.Json.Nodes.JsonObject { ["locked"] = locked });

            _ = MediaSessionInfo.StartAsync();
            MediaSessionInfo.Changed += () => _ = Task.Run(async () =>
                await Services.Server.BroadcastAsync("media.nowplaying", await MediaSessionInfo.SnapshotAsync()));
        }
        catch (Exception ex)
        {
            Log.Error($"Could not start the server: {ex}");
            var owner = PortConflict.IsAddressInUse(ex) ? PortConflict.FindListener(PeerServer.Port) : null;
            var who = owner is { } o ? $"\n\nPort {PeerServer.Port} is held by: {o.Name} (process {o.Pid}). Close it (Task Manager > Details) and start LinkSuite again." : "";
            MessageBox.Show(
                $"LinkSuite couldn't start listening on port {PeerServer.Port}.\n\n{ex.Message}{who}\n\n" +
                "Another program may be using that port.",
                "LinkSuite", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }

        Services.Tray = new TrayHost();

        // Remote (off-LAN) rendezvous. Best-effort and isolated: if it fails, LAN pairing/control is unaffected.
        try
        {
            Services.Signaling = new LinkSuite.Service.Signaling.SignalingHub();
            Services.Signaling.Start();
            // Lets a phone pair through Supabase when the router blocks phone<->PC traffic on the LAN.
            Services.PairingRelay = new LinkSuite.Service.Signaling.PairingRelay();
            Services.PairingRelay.Start();
        }
        catch (Exception ex)
        {
            Log.Warn($"Remote signaling could not start: {ex.Message}");
        }

        var background = args.Contains("--background", StringComparer.OrdinalIgnoreCase);
        if (!background && Services.Devices.Count == 0)
            Services.Tray.ShowPairingForm(); // first run by hand: go straight to pairing

        Application.Run(); // message loop; exits via the tray menu's "Exit"

        Services.Server.Stop();
        Services.Streams?.Stop();
        Services.Signaling?.Dispose();
        Services.PairingRelay?.Dispose();
        Services.Tray.Dispose();
        Log.Info("LinkSuite service stopped");
        return 0;
    }

    /// <summary>
    /// Starts the control server. If the port is busy because an older LinkSuite.Service is still
    /// running, offers to close it and retries.
    /// </summary>
    private static PeerServer StartControlServer(System.Security.Cryptography.X509Certificates.X509Certificate2 cert)
    {
        var offered = false;
        for (var attempt = 0; ; attempt++)
        {
            var server = new PeerServer(cert);
            try
            {
                server.Start();
                return server;
            }
            catch (Exception ex) when (PortConflict.IsAddressInUse(ex) && attempt < 4)
            {
                var owner = PortConflict.FindListener(PeerServer.Port);
                Log.Warn($"Port {PeerServer.Port} is busy (held by {owner?.Name ?? "unknown"} {owner?.Pid})");

                if (!offered && owner is { } o && o.Name.Equals("LinkSuite.Service", StringComparison.OrdinalIgnoreCase))
                {
                    offered = true;
                    var answer = MessageBox.Show(
                        "An older copy of LinkSuite is still running in the background and is using the connection port.\n\n" +
                        "Close it and continue with this version?",
                        "LinkSuite", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                    if (answer != DialogResult.Yes) throw;
                    PortConflict.CloseOtherInstances();
                }
                Thread.Sleep(1000); // give the old process a moment to release the socket (or a TIME_WAIT to clear)
            }
        }
    }
}
