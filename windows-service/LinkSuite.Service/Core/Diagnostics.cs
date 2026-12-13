using System.Net.Sockets;
using LinkSuite.Service.Platform;
using LinkSuite.Service.Signaling;

namespace LinkSuite.Service.Core;

internal static class Diagnostics
{
    public static async Task<string> RunAsync()
    {
        var lines = new List<string>();
        var ips = NetworkHelper.GetLanAddresses();
        lines.Add(ips.Count == 0 ? "FAIL: no LAN address" : $"PC addresses: {string.Join(", ", ips)}");
        foreach (var port in new[] { PeerServer.Port, 52123 })
            foreach (var ip in ips)
                lines.Add($"{(await CanConnect(ip, port) ? "OK" : "FAIL")}: {ip}:{port} (tested from this PC, does not test the firewall)");
        var relay = new Uri(SignalingConfig.Url).Host;
        lines.Add(await CanConnect(relay, 443) ? "OK: relay server reachable" : "FAIL: relay server unreachable");
        lines.Add($"Paired phones: {Services.Devices.Count}");
        lines.Add("For firewall and network profile checks, run Diagnose-PC.bat.");
        var report = string.Join(Environment.NewLine, lines);
        Log.Info("Diagnostic:" + Environment.NewLine + report);
        try { Clipboard.SetText(report); } catch { }
        return report;
    }

    private static async Task<bool> CanConnect(string host, int port)
    {
        try
        {
            using var client = new TcpClient();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            await client.ConnectAsync(host, port, timeout.Token);
            return true;
        }
        catch { return false; }
    }
}
