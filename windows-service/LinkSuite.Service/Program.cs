using LinkSuite.Service.Core;
using LinkSuite.Service.Plugins;
using Microsoft.Extensions.Hosting.WindowsServices;

var builder = Host.CreateApplicationBuilder(args);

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

host.Run();
