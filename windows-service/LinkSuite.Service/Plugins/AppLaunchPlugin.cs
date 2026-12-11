using System.Diagnostics;
using System.Text.Json;
using LinkSuite.Service.Core;

namespace LinkSuite.Service.Plugins;

/// <summary>
/// Launches PC applications from the phone. Restricted to an explicit
/// allow-list configured via the tray "Permissions" dialog — arbitrary
/// paths from the phone are never executed.
/// </summary>
public class AppLaunchPlugin : IPlugin
{
    public string Type => "app";

    // TODO: load from %APPDATA%/LinkSuite/allowlist.json, edited via tray UI.
    private readonly HashSet<string> _allowList = new(StringComparer.OrdinalIgnoreCase)
    {
        // Example entries — populate via settings UI, not hardcoded in production.
        // @"C:\Program Files\Mozilla Firefox\firefox.exe",
    };

    public Task HandleAsync(Envelope envelope, IPeerConnection connection, CancellationToken ct)
    {
        if (envelope.Type != "app.launch") return Task.CompletedTask;
        var path = ((JsonElement)envelope.Payload!).GetProperty("path").GetString() ?? "";

        if (!_allowList.Contains(path))
        {
            return connection.SendAsync(new Envelope("app.launch.result", envelope.Id,
                Now(), new { ok = false, error = "Path not in allow-list" }), ct);
        }

        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        return connection.SendAsync(new Envelope("app.launch.result", envelope.Id, Now(), new { ok = true }), ct);
    }

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}
