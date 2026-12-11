namespace LinkSuite.Service.Core;

/// <summary>Newline-delimited JSON message envelope — see docs/PROTOCOL.md.</summary>
public record Envelope(string Type, string Id, long Ts, object? Payload);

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
