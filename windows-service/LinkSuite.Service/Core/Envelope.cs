using System.Text.Json;

namespace LinkSuite.Service.Core;

/// <summary>Newline-delimited JSON message envelope — see docs/PROTOCOL.md.</summary>
public record Envelope(string Type, string Id, long Ts, object? Payload);

public static class WireJson
{
    // docs/PROTOCOL.md (and every client - Android's PairingClient/PeerClient,
    // the CI mock PC service) specifies lowercase keys: {"type","id","ts",
    // "payload"}. Envelope's C# properties are PascalCase by normal .NET
    // convention, and every JsonSerializer.Serialize/Deserialize<Envelope>
    // call on the real PC service was using the default naming policy,
    // which keeps PascalCase as-is - so the real service was actually
    // sending {"Type":...,"Id":...} over the wire the whole time, which
    // every client's `getString("type")` (lowercase) could never find. CI
    // never caught this because it talks to a hand-written Python mock
    // that (correctly) always used lowercase keys, never the real C#
    // serializer - so this has likely been silently breaking every real
    // pairing attempt against the real PC service from the start.
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };
}

public interface IPlugin
{
    string Type { get; } // e.g. "clipboard", "media", "file", "app", "stats", "webcam", "mic"
    Task HandleAsync(Envelope envelope, IPeerConnection connection, CancellationToken ct);
}

public interface IPeerConnection
{
    string DeviceId { get; }
    Task SendAsync(Envelope envelope, CancellationToken ct);
}
