using LinkSuite.Service.Core;
using LinkSuite.Service.Plugins;
using Microsoft.Extensions.Hosting.WindowsServices;
using System.Text.Json;
using System.Diagnostics;

// Run with --self-test to verify, against the REAL compiled serializer (not
// a hand-written mock), that outgoing wire protocol JSON uses the lowercase
// keys docs/PROTOCOL.md and every client (Android, the CI mock PC service)
// expect. This exact mismatch - the real service silently sending
// PascalCase ("Type") instead of "type" - broke every real pairing attempt
// undetected, because CI only ever exercised a Python mock that already
// used the correct lowercase keys, never this actual serializer. Checked
// here, at the one real build artifact that matters, instead of only in a
// mock.
if (args.Contains("--self-test"))
{
    // This is a WinExe (GUI subsystem) app, so Console.WriteLine output is
    // silently lost when run from a shell - it never gets an attached
    // console. Write the result to a file next to the exe instead, so a CI
    // step (or anyone else) can actually read it.
    var sample = new Envelope("pair.accept", "test-id", 0, new { deviceId = "x" });
    var json = JsonSerializer.Serialize(sample, WireJson.Options);
    var pass = json.Contains("\"type\":") && json.Contains("\"id\":") && !json.Contains("\"Type\":");
    var resultPath = Path.Combine(AppContext.BaseDirectory, "self-test-result.txt");
    File.WriteAllText(resultPath, (pass ? "SELF-TEST PASSED" : "SELF-TEST FAILED") + "\n" + json + "\n");
    Environment.Exit(pass ? 0 : 1);
}

// This app is a WinExe with no console window. Before this fix, any startup
// exception (a missing native DLL, a port already in use, a cert-write
// failure, etc.) killed the process immediately with nothing visible -
// exactly "it just closes" with zero clue why. Everything below exists
// solely to make that failure visible instead of silent.
static void ReportFatal(Exception ex)
{
    try
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "LinkSuite");
        Directory.CreateDirectory(dir);
        var logPath = Path.Combine(dir, "crash-log.txt");
        File.AppendAllText(logPath,
            $"--- {DateTime.Now:yyyy-MM-dd HH:mm:ss} ---{Environment.NewLine}{ex}{Environment.NewLine}{Environment.NewLine}");
        System.Windows.Forms.MessageBox.Show(
            $"LinkSuite Companion Service failed to start:\n\n{ex.GetType().Name}: {ex.Message}\n\n" +
            $"Full details were written to:\n{logPath}",
            "LinkSuite Companion Service - startup failed",
            System.Windows.Forms.MessageBoxButtons.OK,
            System.Windows.Forms.MessageBoxIcon.Error);
    }
    catch
    {
        // If even crash reporting fails, there's nothing left to do but let
        // the process exit - but we never want a reporting failure itself
        // to mask the original exception from whatever caller is watching
        // the exit code / Event Log.
    }
}

AppDomain.CurrentDomain.UnhandledException += (_, e) =>
{
    if (e.ExceptionObject is Exception ex) ReportFatal(ex);
};

// Catches exactly the failure reported during testing: launching a second
// copy while one is already running raced both for the same TCP ports and
// surfaced as a bare "Only one usage of each socket address..."
// SocketException with no indication that's what happened. A named mutex
// lets us say so outright, before even touching a socket.
using var singleInstanceMutex = new Mutex(initiallyOwned: true, name: "Global\\LinkSuiteCompanionService", out var createdNew);
if (!createdNew)
{
    System.Windows.Forms.MessageBox.Show(
        "LinkSuite Companion Service is already running - check your system tray.\n\n" +
        "If you don't see it there, open Task Manager and end any existing " +
        "LinkSuite.Service.exe process, then try again.",
        "LinkSuite Companion Service - already running",
        System.Windows.Forms.MessageBoxButtons.OK,
        System.Windows.Forms.MessageBoxIcon.Information);
    return;
}

// Registers this exe to relaunch at the user's next login, the same
// mechanism ordinary tray apps (Discord, Dropbox, etc.) use - a value under
// HKCU\...\Run pointing at this exe's own current path. This is
// per-user and requires no elevation, unlike a true "run before any login,
// as SYSTEM" boot service would. It's re-written on every launch so a
// moved/renamed exe (e.g. after an update) keeps the entry accurate rather
// than pointing at a stale path.
try
{
    using var runKey = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(
        @"Software\Microsoft\Windows\CurrentVersion\Run");
    var exePath = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName;
    if (exePath != null)
    {
        runKey?.SetValue("LinkSuiteCompanionService", $"\"{exePath}\"");
    }
}
catch
{
    // Non-fatal - the app still runs fine this session even if the
    // registry write fails (e.g. a locked-down policy); it just won't
    // auto-start next time.
}

var builder = Host.CreateApplicationBuilder(args);

// Without this, an exception thrown inside a BackgroundService's
// ExecuteAsync (TrayIconHost, DiscoveryBroadcaster, LinkServerHost,
// StreamServerHost all run as BackgroundServices) is swallowed and that one
// service just quietly stops - the rest of the app, and the process, keeps
// running with no indication anything failed. Force it to actually surface.
builder.Services.Configure<HostOptions>(o =>
    o.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.StopHost);

// Runs as a normal, visible Windows service — shows in services.msc and
// Task Manager > Services under the name below. No hidden/stealth mode.
builder.Services.AddWindowsService(options =>
{
    options.ServiceName = "LinkSuite Companion Service";
});

builder.Services.AddSingleton<PairingStore>();
builder.Services.AddSingleton<DeviceCertificateManager>();
builder.Services.AddSingleton<PairingCodeManager>();
builder.Services.AddSingleton<StreamHub>();
builder.Services.AddSingleton<PluginRegistry>();
builder.Services.AddSingleton<ClipboardPlugin>();
builder.Services.AddSingleton<MediaPlugin>();
builder.Services.AddSingleton<FileTransferPlugin>();
builder.Services.AddSingleton<AppLaunchPlugin>();
builder.Services.AddSingleton<StatsPlugin>();
builder.Services.AddSingleton<WebcamPlugin>();
builder.Services.AddSingleton<MicPlugin>();
builder.Services.AddSingleton<RdpLaunchPlugin>();
builder.Services.AddSingleton<ScreenshotPlugin>();
builder.Services.AddSingleton<MeetingLinkPlugin>();
builder.Services.AddSingleton<TerminalPlugin>();
builder.Services.AddSingleton<PowerPlugin>();
builder.Services.AddSingleton<BrightnessPlugin>();
builder.Services.AddHostedService<TrayIconHost>();      // visible tray icon + "Approve device" UI
builder.Services.AddHostedService<DiscoveryBroadcaster>(); // LAN UDP advertise
builder.Services.AddHostedService<LinkServerHost>();     // TLS TCP server + plugin dispatch
builder.Services.AddHostedService<StreamServerHost>();   // TLS binary stream server (webcam/mic)

var host = builder.Build();

var registry = host.Services.GetRequiredService<PluginRegistry>();
registry.Register(host.Services.GetRequiredService<ClipboardPlugin>());
registry.Register(host.Services.GetRequiredService<MediaPlugin>());
registry.Register(host.Services.GetRequiredService<FileTransferPlugin>());
registry.Register(host.Services.GetRequiredService<AppLaunchPlugin>());
registry.Register(host.Services.GetRequiredService<StatsPlugin>());
registry.Register(host.Services.GetRequiredService<WebcamPlugin>());
registry.Register(host.Services.GetRequiredService<MicPlugin>());
registry.Register(host.Services.GetRequiredService<RdpLaunchPlugin>());
registry.Register(host.Services.GetRequiredService<ScreenshotPlugin>());
registry.Register(host.Services.GetRequiredService<MeetingLinkPlugin>());
registry.Register(host.Services.GetRequiredService<TerminalPlugin>());
registry.Register(host.Services.GetRequiredService<PowerPlugin>());
registry.Register(host.Services.GetRequiredService<BrightnessPlugin>());

try
{
    host.Run();
}
catch (Exception ex)
{
    ReportFatal(ex);
    throw;
}
