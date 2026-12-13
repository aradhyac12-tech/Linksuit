using System.Text.Json.Nodes;
using LinkSuite.Service.Core;
using SIPSorcery.Net;

namespace LinkSuite.Service.Signaling;

/// <summary>
/// Answers a phone's WebRTC offer (received over the signed signaling room) and, once the data channel
/// opens, hands it to the normal session code. The phone always initiates; the PC only answers.
/// Pairing is never accepted over this path - only an already-paired phone presenting its token (auth.hello).
/// </summary>
internal sealed class RemoteLink : IDisposable
{
    private readonly string _deviceName;
    private readonly SignalingChannel _sig;
    private readonly object _gate = new();
    private readonly List<JsonObject> _pendingIce = new();
    private RTCPeerConnection? _pc;
    private DataChannelStream? _stream;
    private string _rid = "";
    private bool _remoteSet;

    private readonly string _signingKey;
    private readonly HashSet<string> _usedRids = new();
    private RelayStream? _relay;

    public RemoteLink(string deviceName, SignalingChannel sig, string signingKey)
    {
        _deviceName = deviceName;
        _sig = sig;
        _signingKey = signingKey;
    }

    /// <summary>
    /// Last-resort transport for networks where WebRTC cannot connect (no TURN): the same protocol tunnelled
    /// through the Supabase Broadcast room, end-to-end encrypted. Slower, so best for clipboard/commands.
    /// </summary>
    public void OpenRelay(string rid)
    {
        if (rid.Length is 0 or > 32) return;
        RelayStream rs;
        lock (_gate)
        {
            if (_usedRids.Count > 200) _usedRids.Clear();
            if (!_usedRids.Add(rid)) { Log.Warn($"Relay: ignored reuse of session id for '{_deviceName}'"); return; }
            _relay?.Dispose();
            rs = new RelayStream(_sig, _signingKey, rid);
            _relay = rs;
        }
        Log.Info($"Relay: session opened for '{_deviceName}' (via Supabase)");
        _ = _sig.SendAsync("relay-ready", new JsonObject { ["rid"] = rid });
        _ = Task.Run(() => Services.Server.RunRemoteAsync(rs, "relay:" + _deviceName));
    }

    public void RelayData(JsonObject data)
    {
        RelayStream? rs;
        lock (_gate) rs = _relay;
        if (rs != null && (string?)data["rid"] == rs.Rid) rs.OnData(data);
    }

    public void RelayClose(string rid)
    {
        RelayStream? rs;
        lock (_gate) rs = _relay;
        if (rs != null && rs.Rid == rid) rs.CloseFromRemote();
    }

    public async Task HandleOfferAsync(string rid, string sdp)
    {
        Reset();
        _rid = rid;
        var pc = new RTCPeerConnection(new RTCConfiguration
        {
            iceServers = IceConfig.Servers().Select(sv => new RTCIceServer
            {
                urls = sv.Url,
                username = sv.Username,
                credential = sv.Credential,
                credentialType = RTCIceCredentialType.password
            }).ToList()
        });
        _pc = pc;

        pc.onicecandidate += c =>
        {
            if (c == null) return;
            try
            {
                var json = JsonNode.Parse(c.toJSON())?.AsObject();
                if (json != null) { json["rid"] = rid; _ = _sig.SendAsync("ice", json); }
            }
            catch (Exception ex) { Log.Info($"Remote: could not send ICE candidate ({ex.Message})"); }
        };
        pc.ondatachannel += dc =>
        {
            var stream = new DataChannelStream(dc); // starts buffering immediately, before the channel is "open"
            _stream = stream;
            dc.onopen += () =>
            {
                Log.Info($"Remote: data channel open with '{_deviceName}'");
                _ = Task.Run(() => Services.Server.RunRemoteAsync(stream, "remote:" + _deviceName));
            };
        };
        pc.onconnectionstatechange += st =>
        {
            Log.Info($"Remote: connection to '{_deviceName}' is {st}" + (IceConfig.HasTurn ? " (TURN configured)" : " (STUN only)"));
            if (st is RTCPeerConnectionState.failed or RTCPeerConnectionState.closed or RTCPeerConnectionState.disconnected)
                _stream?.Dispose();
        };

        var result = pc.setRemoteDescription(new RTCSessionDescriptionInit { type = RTCSdpType.offer, sdp = sdp });
        if (result != SetDescriptionResultEnum.OK)
        {
            Log.Warn($"Remote: offer rejected ({result})");
            return;
        }
        var answer = pc.createAnswer(null);
        await pc.setLocalDescription(answer);

        List<JsonObject> queued;
        lock (_gate) { _remoteSet = true; queued = _pendingIce.ToList(); _pendingIce.Clear(); }
        foreach (var c in queued) ApplyIce(c);

        await _sig.SendAsync("answer", new JsonObject { ["rid"] = rid, ["sdp"] = answer.sdp });
    }

    public void HandleIce(JsonObject data)
    {
        if ((string?)data["rid"] != _rid) return;
        lock (_gate)
        {
            if (!_remoteSet) { _pendingIce.Add(data); return; }
        }
        ApplyIce(data);
    }

    private void ApplyIce(JsonObject data)
    {
        try
        {
            var cand = (string?)data["candidate"];
            if (string.IsNullOrEmpty(cand)) return;
            _pc?.addIceCandidate(new RTCIceCandidateInit
            {
                candidate = cand,
                sdpMid = (string?)data["sdpMid"],
                sdpMLineIndex = (ushort)(data["sdpMLineIndex"]?.GetValue<int>() ?? 0)
            });
        }
        catch (Exception ex) { Log.Info($"Remote: ICE candidate ignored ({ex.Message})"); }
    }

    private void Reset()
    {
        lock (_gate) { _remoteSet = false; _pendingIce.Clear(); }
        try { _stream?.Dispose(); } catch { }
        try { _pc?.close(); } catch { }
        _stream = null;
        _pc = null;
    }

    public void Dispose()
    {
        Reset();
        try { _relay?.Dispose(); } catch { }
    }
}
