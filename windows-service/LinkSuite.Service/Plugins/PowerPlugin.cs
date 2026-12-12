using System.Diagnostics;
using System.Runtime.InteropServices;
using LinkSuite.Service.Core;

namespace LinkSuite.Service.Plugins;

/// <summary>
/// Remote power control: sleep, hibernate, restart, shutdown. Every action
/// sends power.result back BEFORE acting, since restart/shutdown tear down
/// this process (and the TCP connection) before a post-action reply could
/// ever be sent.
/// </summary>
public class PowerPlugin : IPlugin
{
    public string Type => "power";

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern bool SetSuspendState(bool hibernate, bool forceCritical, bool disableWakeEvent);

    public async Task HandleAsync(Envelope envelope, IPeerConnection connection, CancellationToken ct)
    {
        switch (envelope.Type)
        {
            case "power.sleep":
                await Ack(connection, envelope, ct);
                SetSuspendState(hibernate: false, forceCritical: true, disableWakeEvent: true);
                break;

            case "power.hibernate":
                await Ack(connection, envelope, ct);
                SetSuspendState(hibernate: true, forceCritical: true, disableWakeEvent: true);
                break;

            case "power.restart":
                await Ack(connection, envelope, ct);
                // /t 5 gives the ack a moment to actually leave the socket
                // before Windows starts tearing the network stack down.
                Process.Start(new ProcessStartInfo("shutdown", "/r /t 5") { CreateNoWindow = true, UseShellExecute = false });
                break;

            case "power.shutdown":
                await Ack(connection, envelope, ct);
                Process.Start(new ProcessStartInfo("shutdown", "/s /t 5") { CreateNoWindow = true, UseShellExecute = false });
                break;

            case "power.cancel":
                // Cancels a pending shutdown/restart scheduled by /t above,
                // in case the phone sent one by mistake.
                Process.Start(new ProcessStartInfo("shutdown", "/a") { CreateNoWindow = true, UseShellExecute = false });
                await Ack(connection, envelope, ct);
                break;
        }
    }

    private static Task Ack(IPeerConnection connection, Envelope envelope, CancellationToken ct) =>
        connection.SendAsync(new Envelope("power.result", envelope.Id, Now(), new { ok = true }), ct);

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}
