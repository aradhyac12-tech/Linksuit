using System.Text.Json;
using LinkSuite.Service.Core;

namespace LinkSuite.Service.Plugins;

/// <summary>
/// Bidirectional file transfer. Incoming files are sandboxed to
/// %USERPROFILE%/LinkSuite/Received — never written anywhere else.
/// PC -> phone sends are triggered from the tray's "Send file to phone…"
/// action (see TrayIconHost), using the most recently seen connection.
/// </summary>
public class FileTransferPlugin(ILogger<FileTransferPlugin> logger) : IPlugin
{
    public string Type => "file";
    private readonly Dictionary<string, (string name, long size, FileStream stream)> _incoming = new();
    private IPeerConnection? _activeConnection;

    private static readonly string ReceivedDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "LinkSuite", "Received");

    public async Task HandleAsync(Envelope envelope, IPeerConnection connection, CancellationToken ct)
    {
        _activeConnection = connection; // remember where to push PC-initiated sends
        Directory.CreateDirectory(ReceivedDir);
        var payload = (JsonElement)envelope.Payload!;

        switch (envelope.Type)
        {
            case "file.offer":
            {
                var name = payload.GetProperty("name").GetString()!;
                var size = payload.GetProperty("size").GetInt64();
                var safeName = Path.GetFileName(name); // strip any path traversal
                var path = Path.Combine(ReceivedDir, safeName);
                _incoming[envelope.Id] = (safeName, size, new FileStream(path, FileMode.Create));
                await connection.SendAsync(new Envelope("file.ack", envelope.Id, Now(), new { accepted = true }), ct);
                break;
            }
            case "file.chunk":
            {
                if (_incoming.TryGetValue(payload.GetProperty("transferId").GetString()!, out var t))
                {
                    var bytes = Convert.FromBase64String(payload.GetProperty("data").GetString()!);
                    await t.stream.WriteAsync(bytes, ct);
                    if (payload.GetProperty("final").GetBoolean())
                    {
                        await t.stream.DisposeAsync();
                        _incoming.Remove(payload.GetProperty("transferId").GetString()!);
                    }
                }
                break;
            }
            case "file.ack" when payload.TryGetProperty("forSend", out var forSend) && forSend.GetBoolean():
            {
                // phone accepted a PC-initiated offer — stream the file we queued.
                if (_pendingSends.TryGetValue(envelope.Id, out var filePath))
                {
                    _pendingSends.Remove(envelope.Id);
                    await StreamFileAsync(connection, envelope.Id, filePath, ct);
                }
                break;
            }
        }
    }

    private readonly Dictionary<string, string> _pendingSends = new();

    /// <summary>Called from the tray's "Send file to phone…" menu action.</summary>
    public async Task SendFileToPhoneAsync(string filePath)
    {
        if (_activeConnection is null)
        {
            logger.LogWarning("No active connection — cannot send {Path} to phone", filePath);
            return;
        }
        if (!File.Exists(filePath))
        {
            logger.LogWarning("File not found: {Path}", filePath);
            return;
        }

        var transferId = Guid.NewGuid().ToString();
        var info = new FileInfo(filePath);
        _pendingSends[transferId] = filePath;

        await _activeConnection.SendAsync(new Envelope("file.offer", transferId, Now(),
            new { name = info.Name, size = info.Length, fromPc = true }), CancellationToken.None);
        // Chunks are sent once the phone's file.ack{forSend:true} arrives (handled above).
    }

    private async Task StreamFileAsync(IPeerConnection connection, string transferId, string filePath, CancellationToken ct)
    {
        const int chunkSize = 64 * 1024;
        await using var stream = File.OpenRead(filePath);
        var buffer = new byte[chunkSize];
        int read;
        long sent = 0;
        while ((read = await stream.ReadAsync(buffer.AsMemory(0, chunkSize), ct)) > 0)
        {
            sent += read;
            var isFinal = sent >= stream.Length;
            var chunk = read == buffer.Length ? buffer : buffer[..read];
            await connection.SendAsync(new Envelope("file.chunk", Guid.NewGuid().ToString(), Now(),
                new { transferId, data = Convert.ToBase64String(chunk), final = isFinal }), ct);
        }
    }

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}
