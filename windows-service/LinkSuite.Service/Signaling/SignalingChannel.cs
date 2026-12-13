using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LinkSuite.Service.Core;

namespace LinkSuite.Service.Signaling;

/// <summary>
/// One signed signaling room (= one paired phone) on Supabase Realtime Broadcast. Reconnects forever.
/// Message envelope (inside the broadcast payload): { v, from, kind, sid, seq, ts, d, mac } where d is a
/// JSON string and mac = HMAC(key, "v1|from|kind|sid|seq|ts|d"). Unsigned, stale (>2 min) or replayed
/// messages are dropped.
/// </summary>
internal sealed class SignalingChannel : IDisposable
{
    private const string Me = "pc";
    private readonly string _key;
    private readonly string _topic;
    private readonly string _sid = Guid.NewGuid().ToString("N")[..12];
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly HashSet<string> _seen = new();
    private readonly Queue<string> _seenOrder = new();
    private ClientWebSocket? _ws;
    private long _seq;
    private int _ref;

    public string DeviceId { get; }

    /// <summary>Raised for each verified message from the phone: (kind, data).</summary>
    public event Func<string, JsonObject, Task>? Received;

    public SignalingChannel(string deviceId, string signingKey)
    {
        DeviceId = deviceId;
        _key = signingKey;
        _topic = "realtime:" + SignalCrypto.RoomFor(signingKey);
    }

    public void Start() => _ = Task.Run(RunAsync);

    public void Dispose()
    {
        _cts.Cancel();
        try { _ws?.Abort(); } catch { }
        _cts.Dispose();
    }

    private async Task RunAsync()
    {
        var backoff = TimeSpan.FromSeconds(2);
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                using var ws = new ClientWebSocket();
                _ws = ws;
                await ws.ConnectAsync(SignalingConfig.WebSocketUri, _cts.Token);
                await SendRawAsync(new JsonObject
                {
                    ["topic"] = _topic,
                    ["event"] = "phx_join",
                    ["payload"] = new JsonObject
                    {
                        ["config"] = new JsonObject
                        {
                            ["broadcast"] = new JsonObject { ["self"] = false, ["ack"] = false },
                            ["presence"] = new JsonObject { ["key"] = "" },
                            ["private"] = false
                        }
                    },
                    ["ref"] = NextRef(),
                    ["join_ref"] = "1"
                });
                Log.Info($"Signaling: joined room for device {DeviceId[..8]}");
                backoff = TimeSpan.FromSeconds(2);

                using var hb = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                _ = Task.Run(() => HeartbeatAsync(ws, hb.Token));
                try { await ReceiveLoopAsync(ws); }
                finally { hb.Cancel(); }
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                Log.Info($"Signaling: connection ended ({ex.GetType().Name}: {ex.Message})");
            }

            try { await Task.Delay(backoff, _cts.Token); } catch { break; }
            backoff = TimeSpan.FromSeconds(Math.Min(backoff.TotalSeconds * 2, 60));
        }
    }

    private async Task HeartbeatAsync(ClientWebSocket ws, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                await Task.Delay(TimeSpan.FromSeconds(25), ct);
                await SendRawAsync(new JsonObject
                {
                    ["topic"] = "phoenix", ["event"] = "heartbeat", ["payload"] = new JsonObject(), ["ref"] = NextRef()
                });
            }
        }
        catch { /* the receive loop notices a dead socket and reconnects */ }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket ws)
    {
        var buffer = new byte[16 * 1024];
        while (ws.State == WebSocketState.Open && !_cts.IsCancellationRequested)
        {
            using var ms = new MemoryStream();
            WebSocketReceiveResult r;
            do
            {
                r = await ws.ReceiveAsync(buffer, _cts.Token);
                if (r.MessageType == WebSocketMessageType.Close) return;
                ms.Write(buffer, 0, r.Count);
                if (ms.Length > 256 * 1024) return; // absurd size: drop the connection
            } while (!r.EndOfMessage);

            try { await HandleFrameAsync(Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length)); }
            catch (Exception ex) { Log.Info($"Signaling: bad frame ignored ({ex.Message})"); }
        }
    }

    private async Task HandleFrameAsync(string text)
    {
        var frame = JsonNode.Parse(text)?.AsObject();
        if (frame == null || (string?)frame["event"] != "broadcast" || (string?)frame["topic"] != _topic) return;
        var outer = frame["payload"]?.AsObject();
        if (outer == null || (string?)outer["event"] != "sig") return;
        var m = outer["payload"]?.AsObject();
        if (m == null) return;

        var from = (string?)m["from"] ?? "";
        var kind = (string?)m["kind"] ?? "";
        var sid = (string?)m["sid"] ?? "";
        var d = (string?)m["d"] ?? "";
        var mac = (string?)m["mac"] ?? "";
        if (from != "phone" || kind.Length == 0 || sid.Length == 0 || mac.Length == 0) return;
        long seq, ts;
        try { seq = (long)m["seq"]!; ts = (long)m["ts"]!; } catch { return; }

        var expected = SignalCrypto.Mac(_key, from, kind, sid, seq, ts, d);
        if (!SignalCrypto.MacEquals(expected, mac)) { Log.Warn("Signaling: dropped message with a bad signature"); return; }
        if (Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - ts) > 120_000) return;
        if (!Remember($"{sid}:{seq}")) return; // replay

        var data = string.IsNullOrEmpty(d) ? new JsonObject() : (JsonNode.Parse(d) as JsonObject ?? new JsonObject());
        var handler = Received;
        if (handler != null) await handler(kind, data);
    }

    private bool Remember(string id)
    {
        lock (_seen)
        {
            if (!_seen.Add(id)) return false;
            _seenOrder.Enqueue(id);
            while (_seenOrder.Count > 500) _seen.Remove(_seenOrder.Dequeue());
            return true;
        }
    }

    public async Task SendAsync(string kind, JsonObject data)
    {
        var seq = Interlocked.Increment(ref _seq);
        var ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var d = data.ToJsonString();
        await SendRawAsync(new JsonObject
        {
            ["topic"] = _topic,
            ["event"] = "broadcast",
            ["payload"] = new JsonObject
            {
                ["type"] = "broadcast",
                ["event"] = "sig",
                ["payload"] = new JsonObject
                {
                    ["v"] = 1, ["from"] = Me, ["kind"] = kind, ["sid"] = _sid, ["seq"] = seq, ["ts"] = ts, ["d"] = d,
                    ["mac"] = SignalCrypto.Mac(_key, Me, kind, _sid, seq, ts, d)
                }
            },
            ["ref"] = NextRef()
        });
    }

    private string NextRef() => Interlocked.Increment(ref _ref).ToString();

    private async Task SendRawAsync(JsonObject frame)
    {
        var ws = _ws;
        if (ws is not { State: WebSocketState.Open }) return;
        var bytes = Encoding.UTF8.GetBytes(frame.ToJsonString());
        await _sendLock.WaitAsync(_cts.Token);
        try { await ws.SendAsync(bytes, WebSocketMessageType.Text, true, _cts.Token); }
        finally { _sendLock.Release(); }
    }
}
