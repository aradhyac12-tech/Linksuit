using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;
using LinkSuite.Service.Ui;

namespace LinkSuite.Service.Core;

/// <summary>
/// TLS server on port 52122. The first line on every connection decides what it is:
///   pair.request -> one-shot pairing handshake (needs the on-screen code + PC approval)
///   auth.hello   -> a returning, already-paired phone presenting its permanent token
/// Paired phones never time out: they stay valid until removed from the tray menu, and a phone
/// that drops (sleep, Wi-Fi change, reboot) simply reconnects with the same token.
/// </summary>
internal sealed class PeerServer
{
    public const int Port = 52122;

    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(60);

    private readonly TcpListener _listener = new(IPAddress.Any, Port);
    private readonly CancellationTokenSource _cts = new();
    private readonly X509Certificate2 _cert;
    private readonly ConcurrentDictionary<string, PeerConnection> _active = new();

    public PeerServer(X509Certificate2 cert) => _cert = cert;

    public int ConnectedCount => _active.Count;

    /// <summary>A snapshot of the currently-connected phones - used by the PC-unlock flow to find
    /// which connected device(s) have an unlock key registered, without exposing the live dictionary.</summary>
    public IReadOnlyList<PeerConnection> ActiveConnections => _active.Values.ToList();

    public void Start()
    {
        _listener.Start();
        _ = Task.Run(AcceptLoopAsync);
        Log.Info($"Listening on port {Port}");
    }

    public void Stop()
    {
        _cts.Cancel();
        try { _listener.Stop(); } catch { }
        foreach (var c in _active.Values) c.Close();
    }

    public void Disconnect(string deviceId)
    {
        if (_active.TryGetValue(deviceId, out var c)) c.Close();
    }

    public void DisconnectAll()
    {
        foreach (var c in _active.Values) c.Close();
    }

    public async Task BroadcastAsync(string type, JsonObject payload)
    {
        foreach (var c in _active.Values.ToList())
            await c.TrySendAsync(type, payload.DeepClone() as JsonObject);
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_cts.Token);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (Exception ex)
            {
                Log.Warn($"Accept failed: {ex.Message}");
                await Task.Delay(500);
                continue;
            }
            _ = Task.Run(() => HandleClientAsync(client));
        }
    }

    private async Task HandleClientAsync(TcpClient client)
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

            var reader = new LineReader(ssl);
            string? line;
            do
            {
                line = await reader.ReadLineAsync(8192, TimeSpan.FromSeconds(15), _cts.Token);
            } while (line != null && line.Length == 0);
            if (line == null) return;

            var first = Envelope.TryParse(line);
            if (first == null) return;

            switch (first.Type)
            {
                case "pair.request":
                    await HandlePairAsync(ssl, first, remote);
                    break;
                case "auth.hello":
                    await RunSessionAsync(ssl, reader, first, remote);
                    break;
                default:
                    Log.Warn($"{remote}: unexpected first message '{first.Type}'");
                    break;
            }
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or OperationCanceledException
                                      or ObjectDisposedException or InvalidDataException
                                      or System.Security.Authentication.AuthenticationException)
        {
            Log.Info($"{remote}: connection ended ({ex.GetType().Name}: {ex.Message})");
        }
        catch (Exception ex)
        {
            Log.Error($"{remote}: {ex}");
        }
        finally
        {
            client.Dispose();
        }
    }

    /// <summary>
    /// Runs a session over an already-secured stream that did not come from the LAN listener (the WebRTC
    /// data channel). Only a returning, already-paired phone is accepted (auth.hello + token); pairing a
    /// new phone is deliberately LAN-only.
    /// </summary>
    public async Task RunRemoteAsync(Stream stream, string remote)
    {
        try
        {
            var reader = new LineReader(stream);
            string? line;
            do
            {
                line = await reader.ReadLineAsync(8192, TimeSpan.FromSeconds(15), _cts.Token);
            } while (line != null && line.Length == 0);
            if (line == null) return;

            var first = Envelope.TryParse(line);
            if (first == null || first.Type != "auth.hello")
            {
                Log.Warn($"{remote}: remote link sent '{first?.Type}' instead of auth.hello; closing");
                return;
            }
            await RunSessionAsync(stream, reader, first, remote);
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or OperationCanceledException
                                      or ObjectDisposedException or InvalidDataException)
        {
            Log.Info($"{remote}: remote connection ended ({ex.GetType().Name}: {ex.Message})");
        }
        catch (Exception ex)
        {
            Log.Error($"{remote}: {ex}");
        }
        finally
        {
            try { stream.Dispose(); } catch { }
        }
    }

    // ---------------------------------------------------------------- pairing

    private async Task HandlePairAsync(SslStream ssl, Envelope request, string remote)
    {
        var code = request.Payload.GetString("code") ?? "";
        var deviceName = CleanName(request.Payload.GetString("deviceName")) ?? "Android device";

        Task Reject(string reason) => Wire.WriteAsync(ssl, "pair.reject", new JsonObject { ["reason"] = reason });

        switch (Services.Pairing.Check(code))
        {
            case PairCheck.NotOpen:
                Log.Warn($"{remote}: pair attempt while pairing is closed");
                await Reject("Pairing isn't open on the PC. Right-click the LinkSuite tray icon and choose \"Pair new device\".");
                return;
            case PairCheck.Expired:
                Log.Warn($"{remote}: pair attempt with an expired code");
                await Reject("That QR code / pairing code has expired. On the PC, look at the \"Pair new device\" window (it shows a fresh code every 2 minutes, or click \"New code\") and scan again.");
                return;
            case PairCheck.Wrong:
                Log.Warn($"{remote}: wrong pairing code");
                await Reject("Wrong pairing code.");
                return;
            case PairCheck.Busy:
                await Reject("Another pairing request is already waiting for approval on the PC.");
                return;
        }

        try
        {
            var outcome = await Services.Ui.AskApprovalAsync(deviceName, remote);
            if (outcome != ApprovalOutcome.Allowed)
            {
                Log.Info($"{remote}: pairing of '{deviceName}' {(outcome == ApprovalOutcome.TimedOut ? "timed out waiting for approval" : "was declined")}");
                await Reject(outcome == ApprovalOutcome.TimedOut
                    ? "Nobody clicked Allow on the PC in time. Scan the QR code again and click Allow on the PC right away."
                    : "Pairing was declined on the PC.");
                return;
            }

            var (device, token) = Services.Devices.AddDevice(deviceName);
            Services.Pairing.Close();
            Log.Info($"Paired '{deviceName}' ({remote}) as {device.Id}");
            await Wire.WriteAsync(ssl, "pair.accept", new JsonObject
            {
                ["deviceId"] = Services.Settings.DeviceId,
                ["authToken"] = token,
                ["pcName"] = Environment.MachineName
            });
        }
        finally
        {
            Services.Pairing.EndApproval();
        }
    }

    // ---------------------------------------------------------------- session

    private async Task RunSessionAsync(Stream ssl, LineReader reader, Envelope hello, string remote)
    {
        var token = hello.Payload.GetString("token");
        var device = string.IsNullOrEmpty(token) ? null : Services.Devices.FindByToken(token);
        if (device == null)
        {
            Log.Warn($"{remote}: auth rejected (unknown or removed device)");
            await Wire.WriteAsync(ssl, "auth.reject", new JsonObject { ["reason"] = "unknown-device" });
            return;
        }

        using var conn = new PeerConnection(ssl, device, remote);
        if (_active.TryGetValue(device.Id, out var stale)) stale.Close(); // phone reconnected; drop the zombie
        _active[device.Id] = conn;
        Services.Devices.Touch(device.Id);
        Log.Info($"'{device.Name}' connected from {remote}");

        try
        {
            await conn.SendAsync("auth.ok", new JsonObject
            {
                ["deviceId"] = Services.Settings.DeviceId,
                ["iceServers"] = IceConfig.ToJson() // phone caches this for its remote (WebRTC) path
            });

            while (!conn.Cts.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(4 * 1024 * 1024, IdleTimeout, conn.Cts.Token);
                if (line == null) break;
                if (line.Length == 0) continue;

                var env = Envelope.TryParse(line);
                if (env == null) continue;

                if (env.Type == "ping")
                {
                    await conn.TrySendAsync("pong");
                    continue;
                }

                if (env.Type.StartsWith("file.", StringComparison.Ordinal))
                    await Services.Router.HandleAsync(conn, env);           // chunks must stay in order
                else
                    _ = Task.Run(() => Services.Router.HandleAsync(conn, env));
            }
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or OperationCanceledException
                                      or ObjectDisposedException or InvalidDataException)
        {
            Log.Info($"'{device.Name}' session ended ({ex.GetType().Name}: {ex.Message})");
        }
        finally
        {
            if (_active.TryGetValue(device.Id, out var current) && ReferenceEquals(current, conn))
                _active.TryRemove(device.Id, out _);
            Services.Router.OnDisconnected(conn);
            Log.Info($"'{device.Name}' disconnected");
        }
    }

    private static string? CleanName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var cleaned = new string(name.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return cleaned.Length == 0 ? null : (cleaned.Length > 60 ? cleaned[..60] : cleaned);
    }
}
