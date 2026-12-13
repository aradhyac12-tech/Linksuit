using System.Text;
using System.Text.Json.Nodes;
using LinkSuite.Service.Handlers;

namespace LinkSuite.Service.Core;

internal static class Wire
{
    public static async Task WriteAsync(Stream stream, string type, JsonObject? payload, string? id = null, CancellationToken ct = default)
    {
        var bytes = Encoding.UTF8.GetBytes(Envelope.BuildLine(type, payload, id) + "\n");
        await stream.WriteAsync(bytes, ct);
        await stream.FlushAsync(ct);
    }
}

/// <summary>An authenticated phone connection.</summary>
internal sealed class PeerConnection : IDisposable
{
    private readonly Stream _stream;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private int _closed;

    public PairedDevice Device { get; }
    public string Remote { get; }
    public CancellationTokenSource Cts { get; } = new();

    /// <summary>In-progress incoming file transfers (only touched from the sequential read loop).</summary>
    public Dictionary<string, IncomingTransfer> Transfers { get; } = new();

    public PeerConnection(Stream stream, PairedDevice device, string remote)
    {
        _stream = stream;
        Device = device;
        Remote = remote;
    }

    public async Task SendAsync(string type, JsonObject? payload = null, string? id = null)
    {
        var bytes = Encoding.UTF8.GetBytes(Envelope.BuildLine(type, payload, id) + "\n");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await _writeLock.WaitAsync(timeout.Token);
        try
        {
            await _stream.WriteAsync(bytes, timeout.Token);
            await _stream.FlushAsync(timeout.Token);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>Like <see cref="SendAsync"/> but a failed write just closes the connection.</summary>
    public async Task TrySendAsync(string type, JsonObject? payload = null, string? id = null)
    {
        try
        {
            await SendAsync(type, payload, id);
        }
        catch (Exception ex)
        {
            Log.Info($"Write to {Device.Name} failed, closing: {ex.Message}");
            Close();
        }
    }

    public void Close()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        try { Cts.Cancel(); } catch { }
        try { _stream.Dispose(); } catch { }
    }

    public void Dispose()
    {
        Close();
        foreach (var t in Transfers.Values) t.Abort();
        Transfers.Clear();
    }
}
