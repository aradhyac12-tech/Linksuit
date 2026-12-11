using LinkSuite.Service.Core;

namespace LinkSuite.Service.Plugins;

/// <summary>
/// Responds with connection info (host/port) so the phone can open its RDP
/// client. Deliberately contains NO credential of any kind — Windows' own
/// login screen appears inside the RDP session and the user types their
/// PIN/password there, exactly as if sitting at the laptop.
/// </summary>
public class RdpLaunchPlugin : IPlugin
{
    public string Type => "rdp";

    public Task HandleAsync(Envelope envelope, IPeerConnection connection, CancellationToken ct)
    {
        if (envelope.Type != "rdp.info.request") return Task.CompletedTask;

        return connection.SendAsync(new Envelope("rdp.info", envelope.Id,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            new
            {
                host = Environment.MachineName, // or Tailscale IP when off-LAN
                port = 3389,
                note = "No credential included. Windows login prompt appears in the RDP session."
            }), ct);
    }
}
