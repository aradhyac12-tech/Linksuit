using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace LinkSuite.Service.Core;

/// <summary>Broadcasts this PC's presence on the LAN so the phone app can find it.</summary>
public class DiscoveryBroadcaster(DeviceCertificateManager certs) : BackgroundService
{
    public const int Port = 52121;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var udp = new UdpClient();
        udp.EnableBroadcast = true;
        var endpoint = new IPEndPoint(IPAddress.Broadcast, Port);

        while (!stoppingToken.IsCancellationRequested)
        {
            var payload = JsonSerializer.Serialize(new
            {
                id = "linksuite",
                deviceId = Environment.MachineName,
                name = Environment.MachineName,
                certFingerprint = certs.Fingerprint,
                port = LinkServerHost.Port
            });
            var bytes = Encoding.UTF8.GetBytes(payload);
            await udp.SendAsync(bytes, bytes.Length, endpoint);
            await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);
        }
    }
}
