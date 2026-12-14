using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace LinkSuite.Service.Core;

/// <summary>
/// Binary stream channel (port 52123, same pinned certificate as the control port). The control
/// connection asks for a stream (webcam.start); the PC answers with {port, token}. The phone then
/// opens a second TLS connection here, sends "TOKEN:&lt;token&gt;\n", and receives length-prefixed
/// frames: [len:4 big-endian][type:1][payload] where len = payload bytes + 1.
/// Tokens are single use and expire after 20 s if the phone never connects.
/// </summary>
internal sealed class StreamServer
{
    public const int Port = 52123;
    public const byte TypeWebcamJpeg = 1;
    public const byte TypeScreenJpeg = 4; // 2 is reserved by the phone-side StreamFrameType.MIC_OPUS enum value (never actually sent by this PC service, but kept reserved to avoid any future collision)
    public const byte TypeMicPcm = 3;

    private static readonly TimeSpan OfferTtl = TimeSpan.FromSeconds(20);

    private sealed record Offer(Func<Stream, CancellationToken, Task> Producer, Action Expired);

    private readonly TcpListener _listener = new(IPAddress.Any, Port);
    private readonly CancellationTokenSource _cts = new();
    private readonly X509Certificate2 _cert;
    private readonly ConcurrentDictionary<string, Offer> _offers = new();

    public StreamServer(X509Certificate2 cert) => _cert = cert;

    public bool Running { get; private set; }

    public bool Start()
    {
        try
        {
            _listener.Start();
            Running = true;
            _ = Task.Run(AcceptLoopAsync);
            Log.Info($"Stream channel listening on port {Port}");
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn($"Stream channel could not start on port {Port} (webcam unavailable): {ex.Message}");
            return false;
        }
    }

    public void Stop()
    {
        Running = false;
        _cts.Cancel();
        try { _listener.Stop(); } catch { }
    }

    /// <summary>Registers a producer that runs when the phone connects with the returned token.</summary>
    public string CreateOffer(Func<Stream, CancellationToken, Task> producer, Action expired)
    {
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        _offers[token] = new Offer(producer, expired);
        _ = Task.Delay(OfferTtl).ContinueWith(_ =>
        {
            if (_offers.TryRemove(token, out var o)) { try { o.Expired(); } catch { } }
        });
        return token;
    }

    public static void WriteFrame(Stream stream, byte type, byte[] payload)
    {
        var buf = new byte[5 + payload.Length];
        var len = payload.Length + 1;
        buf[0] = (byte)(len >> 24);
        buf[1] = (byte)(len >> 16);
        buf[2] = (byte)(len >> 8);
        buf[3] = (byte)len;
        buf[4] = type;
        Buffer.BlockCopy(payload, 0, buf, 5, payload.Length);
        stream.Write(buf, 0, buf.Length);
        stream.Flush();
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (Exception ex)
            {
                Log.Warn($"Stream accept failed: {ex.Message}");
                await Task.Delay(500);
                continue;
            }
            _ = Task.Run(() => HandleAsync(client));
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        var remote = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "unknown";
        try
        {
            client.NoDelay = true;
            client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);

            using var ssl = new SslStream(client.GetStream(), false);
            using (var handshake = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
            {
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = _cert,
                    ClientCertificateRequired = false
                }, handshake.Token);
            }

            var line = await ReadLineAsync(ssl);
            if (line == null || !line.StartsWith("TOKEN:", StringComparison.Ordinal)) return;

            if (!_offers.TryRemove(line.Substring(6).Trim(), out var offer))
            {
                Log.Warn($"{remote}: stream connection with unknown or expired token");
                return;
            }
            Log.Info($"{remote}: stream started");
            await offer.Producer(ssl, _cts.Token);
            Log.Info($"{remote}: stream ended");
        }
        catch (Exception ex)
        {
            Log.Info($"{remote}: stream connection ended ({ex.GetType().Name}: {ex.Message})");
        }
        finally
        {
            client.Dispose();
        }
    }

    private static async Task<string?> ReadLineAsync(Stream s)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var sb = new StringBuilder();
        var one = new byte[1];
        while (sb.Length < 128)
        {
            if (await s.ReadAsync(one, timeout.Token) == 0) return null;
            if (one[0] == (byte)'\n') return sb.ToString();
            sb.Append((char)one[0]);
        }
        return null;
    }
}
