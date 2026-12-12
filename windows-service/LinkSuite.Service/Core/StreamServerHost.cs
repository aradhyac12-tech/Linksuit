using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;

namespace LinkSuite.Service.Core;

/// <summary>
/// TLS listener for the binary stream channel (webcam/mic), separate from
/// the JSON control connection on LinkServerHost. A connecting phone sends
/// a one-time token as its first line; StreamHub matches it to whichever
/// plugin registered it.
/// </summary>
public class StreamServerHost(
    DeviceCertificateManager certs,
    StreamHub streamHub,
    ILogger<StreamServerHost> logger) : BackgroundService
{
    private const int PreferredPort = 52123;

    // Mutable for the same reason as LinkServerHost.Port - MicPlugin/
    // WebcamPlugin read this live when telling the phone where to connect
    // for the binary stream, so a fallback to an OS-assigned port (see
    // PortBinder) is picked up automatically.
    public static int Port { get; private set; } = PreferredPort;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var listener = PortBinder.StartTcp(PreferredPort, "LinkSuite stream channel");
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        logger.LogInformation("LinkSuite stream channel listening on {Port}", Port);

        while (!stoppingToken.IsCancellationRequested)
        {
            var client = await listener.AcceptTcpClientAsync(stoppingToken);
            _ = HandleClientAsync(client, stoppingToken);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        var ssl = new SslStream(client.GetStream(), false);
        try
        {
            await ssl.AuthenticateAsServerAsync(certs.Certificate, clientCertificateRequired: false,
                checkCertificateRevocation: false);

            // First line is "TOKEN:<token>".
            var tokenLine = await ReadLineAsync(ssl, ct);
            var token = tokenLine?.StartsWith("TOKEN:") == true ? tokenLine["TOKEN:".Length..] : null;

            if (token is null || !streamHub.TryClaim(token, new BinaryStreamChannel(ssl)))
            {
                logger.LogWarning("Rejected stream connection: invalid or expired token");
                ssl.Dispose();
                client.Dispose();
            }
            // On success, ownership of `ssl` passes to the plugin via BinaryStreamChannel;
            // it stays open for frame writes until the plugin disposes it.
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Stream connection error");
            ssl.Dispose();
            client.Dispose();
        }
    }

    private static async Task<string?> ReadLineAsync(Stream stream, CancellationToken ct)
    {
        var buffer = new List<byte>();
        var single = new byte[1];
        while (true)
        {
            var read = await stream.ReadAsync(single, ct);
            if (read == 0) return null;
            if (single[0] == (byte)'\n') break;
            buffer.Add(single[0]);
        }
        return Encoding.UTF8.GetString(buffer.ToArray()).TrimEnd('\r');
    }
}
