using System.Diagnostics;
using System.Text.Json;
using LinkSuite.Service.Core;

namespace LinkSuite.Service.Plugins;

/// <summary>
/// Opens a meeting link (Zoom/Teams/Meet/etc.) on the PC the moment the
/// phone taps "Open now" — a manual, one-shot action, not a scheduled or
/// unattended join. This deliberately does NOT: wait for the meeting
/// window to appear, simulate keystrokes to mute mic/camera, or run with
/// no one watching. If you want the PC to join muted, use Zoom's own
/// persistent "always turn off my video/mic when joining" setting in the
/// Zoom client — that's a one-time, officially supported config, not
/// something this service should be simulating input to achieve.
/// </summary>
public class MeetingLinkPlugin(ILogger<MeetingLinkPlugin> logger) : IPlugin
{
    public string Type => "meeting";

    private static readonly string[] AllowedSchemes =
    {
        "https://", "http://", "zoommtg://", "zoomus://", "msteams://", "https://teams.microsoft.com"
    };

    public async Task HandleAsync(Envelope envelope, IPeerConnection connection, CancellationToken ct)
    {
        if (envelope.Type != "meeting.open") return;

        var url = ((JsonElement)envelope.Payload!).GetProperty("url").GetString() ?? "";

        if (!AllowedSchemes.Any(s => url.StartsWith(s, StringComparison.OrdinalIgnoreCase)))
        {
            await connection.SendAsync(new Envelope("meeting.open.result", envelope.Id, Now(),
                new { ok = false, error = "Unrecognized link scheme — only meeting links (Zoom/Teams/web) are allowed" }), ct);
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            await connection.SendAsync(new Envelope("meeting.open.result", envelope.Id, Now(),
                new { ok = true }), ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to open meeting link");
            await connection.SendAsync(new Envelope("meeting.open.result", envelope.Id, Now(),
                new { ok = false, error = ex.Message }), ct);
        }
    }

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}
