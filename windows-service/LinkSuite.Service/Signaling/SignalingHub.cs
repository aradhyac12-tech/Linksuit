using System.Text.Json.Nodes;
using LinkSuite.Service.Core;

namespace LinkSuite.Service.Signaling;

/// <summary>
/// Keeps one <see cref="SignalingChannel"/> (+ <see cref="RemoteLink"/>) per paired phone, following the
/// device list (pair/remove). Answers "hello" (remote reachability test) and WebRTC "offer"/"ice".
/// Purely additive: the LAN server (PeerServer) keeps working exactly as before.
/// </summary>
internal sealed class SignalingHub : IDisposable
{
    private sealed record Entry(string Key, SignalingChannel Ch, RemoteLink Link);

    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _entries = new();

    public void Start()
    {
        Services.Devices.DevicesChanged += Reconcile;
        Services.Devices.DeviceAdded += _ => Reconcile();
        Reconcile();
    }

    private void Reconcile()
    {
        try
        {
            var devices = Services.Devices.List();
            lock (_gate)
            {
                foreach (var id in _entries.Keys.Where(k => devices.All(d => d.Id != k)).ToList())
                {
                    Drop(id);
                }
                foreach (var d in devices)
                {
                    if (_entries.TryGetValue(d.Id, out var existing))
                    {
                        if (existing.Key == d.TokenHash) continue;
                        Drop(d.Id);
                    }
                    var ch = new SignalingChannel(d.Id, d.TokenHash);
                    var link = new RemoteLink(d.Name, ch, d.TokenHash);
                    var deviceId = d.Id;
                    ch.Received += (kind, data) => OnMessageAsync(deviceId, ch, link, kind, data);
                    _entries[d.Id] = new Entry(d.TokenHash, ch, link);
                    ch.Start();
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"Signaling reconcile failed: {ex.Message}");
        }
    }

    private void Drop(string id)
    {
        if (!_entries.Remove(id, out var e)) return;
        e.Link.Dispose();
        e.Ch.Dispose();
    }

    private static async Task OnMessageAsync(string deviceId, SignalingChannel ch, RemoteLink link, string kind, JsonObject data)
    {
        try
        {
            switch (kind)
            {
                case "hello":
                    // echo the phone's nonce so it can match the reply and measure round-trip time
                    await ch.SendAsync("hello-ack", new JsonObject { ["nonce"] = data["nonce"]?.DeepClone() });
                    Log.Info($"Signaling: answered remote hello from device {deviceId[..8]}");
                    break;
                case "offer":
                    Log.Info($"Signaling: WebRTC offer from device {deviceId[..8]}");
                    await link.HandleOfferAsync((string?)data["rid"] ?? "", (string?)data["sdp"] ?? "");
                    break;
                case "ice":
                    link.HandleIce(data);
                    break;
                case "relay-open":
                    link.OpenRelay((string?)data["rid"] ?? "");
                    break;
                case "rly":
                    link.RelayData(data);
                    break;
                case "rly-close":
                    link.RelayClose((string?)data["rid"] ?? "");
                    break;
                default:
                    Log.Info($"Signaling: ignoring '{kind}'");
                    break;
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"Signaling: handling '{kind}' failed: {ex.Message}");
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            foreach (var id in _entries.Keys.ToList()) Drop(id);
        }
    }
}
