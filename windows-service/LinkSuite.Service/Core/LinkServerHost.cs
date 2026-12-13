using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace LinkSuite.Service.Core;

/// <summary>
/// TLS TCP server. Accepts connections from paired devices, performs the
/// pairing handshake for unpaired devices (requires tray approval), and
/// dispatches plugin envelopes only once a peer is pinned.
/// </summary>
public class LinkServerHost(
    DeviceCertificateManager certs,
    PairingStore pairingStore,
    PairingCodeManager pairingCodes,
    PluginRegistry plugins,
    ILogger<LinkServerHost> logger) : BackgroundService
{
    private const int PreferredPort = 52122;

    // Mutable: PortBinder falls back to an OS-assigned port if PreferredPort
    // is unavailable (in use, or blocked by a Hyper-V/WSL port exclusion).
    // TrayIconHost (QR code) and DiscoveryBroadcaster (LAN broadcast) both
    // read this live, after the real bind has happened, so they always
    // advertise whichever port is actually listening.
    public static int Port { get; private set; } = PreferredPort;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var listener = PortBinder.StartTcp(PreferredPort, "LinkSuite control channel");
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        logger.LogInformation("LinkSuite listening on {Port}", Port);

        while (!stoppingToken.IsCancellationRequested)
        {
            var client = await listener.AcceptTcpClientAsync(stoppingToken);
            _ = HandleClientAsync(client, stoppingToken);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using var ssl = new SslStream(client.GetStream(), false);
        try
        {
            await ssl.AuthenticateAsServerAsync(certs.Certificate, clientCertificateRequired: false,
                checkCertificateRevocation: false);

            using var reader = new StreamReader(ssl, Encoding.UTF8);
            using var writer = new StreamWriter(ssl, Encoding.UTF8) { AutoFlush = true };

            var connection = new TcpPeerConnection(writer);
            var isPinned = false; // becomes true after a successful pair.request (first-ever pairing,
                                   // needs the code + tray approval) OR pair.resume (an already-paired
                                   // device reconnecting - pairing is permanent, so this needs no code,
                                   // no approval and no expiry; see PairingStore, which has none either)

            string? line;
            while ((line = await reader.ReadLineAsync(ct)) != null)
            {
                var envelope = JsonSerializer.Deserialize<Envelope>(line, WireJson.Options);
                if (envelope is null) continue;

                if (envelope.Type == "pair.request")
                {
                    isPinned = await HandlePairRequestAsync(envelope, connection, ct);
                    continue;
                }

                if (envelope.Type == "pair.resume")
                {
                    var resumePayload = (JsonElement)envelope.Payload!;
                    var deviceId = resumePayload.GetProperty("deviceId").GetString() ?? "";
                    isPinned = pairingStore.IsPaired(deviceId, certs.Fingerprint);
                    if (isPinned) connection.DeviceId = deviceId;
                    await connection.SendAsync(new Envelope("pair.resumed", envelope.Id, Now(),
                        new { ok = isPinned }), ct);
                    continue;
                }

                if (!isPinned)
                {
                    logger.LogWarning("Rejected {Type} from unpaired connection", envelope.Type);
                    await connection.SendAsync(new Envelope("error", envelope.Id,
                        Now(), new { message = "Not paired" }), ct);
                    continue;
                }

                await plugins.DispatchAsync(envelope, connection, ct);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Peer connection error");
        }
    }

    private async Task<bool> HandlePairRequestAsync(Envelope envelope, IPeerConnection connection, CancellationToken ct)
    {
        var payload = (JsonElement)envelope.Payload!;
        var code = payload.GetProperty("code").GetString() ?? "";
        var deviceName = payload.TryGetProperty("deviceName", out var dn) ? dn.GetString() ?? "Unknown device" : "Unknown device";

        if (!pairingCodes.TryBeginVerification(code, deviceName, out var approvalTcs))
        {
            await connection.SendAsync(new Envelope("pair.reject", envelope.Id, Now(),
                new { reason = "Invalid or expired code" }), ct);
            return false;
        }

        // Waits for the user to click Approve/Deny on the tray balloon (2-minute timeout).
        var approved = await Task.WhenAny(approvalTcs.Task, Task.Delay(TimeSpan.FromMinutes(2), ct))
            == approvalTcs.Task && await approvalTcs.Task;

        if (!approved)
        {
            await connection.SendAsync(new Envelope("pair.reject", envelope.Id, Now(),
                new { reason = "Not approved on PC" }), ct);
            return false;
        }

        var deviceId = Guid.NewGuid().ToString();
        pairingStore.AddPeer(new PeerDevice(deviceId, deviceName, certs.Fingerprint, DateTime.UtcNow));

        await connection.SendAsync(new Envelope("pair.accept", envelope.Id, Now(),
            new { deviceId, certFingerprint = certs.Fingerprint }), ct);
        return true;
    }

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private class TcpPeerConnection(StreamWriter writer) : IPeerConnection
    {
        public string DeviceId { get; set; } = "";
        public async Task SendAsync(Envelope envelope, CancellationToken ct)
        {
            var json = JsonSerializer.Serialize(envelope, WireJson.Options);
            await writer.WriteLineAsync(json);
        }
    }
}
