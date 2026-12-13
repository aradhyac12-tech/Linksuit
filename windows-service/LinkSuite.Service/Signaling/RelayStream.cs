using System.Text.Json.Nodes;
using System.Threading.Channels;
using LinkSuite.Service.Core;

namespace LinkSuite.Service.Signaling;

/// <summary>
/// A byte stream carried over the signed Supabase Broadcast room, AES-GCM encrypted end to end. Lets the normal
/// session code run when no direct/TURN connection is possible. Messages must arrive in order and without gaps
/// (a gap would corrupt the byte stream), otherwise the stream is closed and the phone reconnects.
/// </summary>
internal sealed class RelayStream : Stream
{
    private const int ChunkSize = 12_000;   // base64 -> ~16 KB per broadcast message
    private const int PaceMs = 12;          // stays well under Supabase Realtime's per-second message limits
    private readonly SignalingChannel _sig;
    private readonly byte[] _key;
    private readonly Channel<byte[]> _rx = Channel.CreateUnbounded<byte[]>();
    private readonly SemaphoreSlim _txLock = new(1, 1);
    private byte[] _cur = Array.Empty<byte>();
    private int _pos;
    private long _txN, _rxN;
    private int _closed;

    public string Rid { get; }

    public RelayStream(SignalingChannel sig, string signingKey, string rid)
    {
        _sig = sig;
        Rid = rid;
        _key = SignalCrypto.RelayKey(signingKey, rid);
    }

    public void OnData(JsonObject d)
    {
        try
        {
            var n = (long?)d["n"] ?? 0;
            var c = (string?)d["c"] ?? "";
            if (n <= _rxN) return;                       // duplicate
            if (n != _rxN + 1) { Log.Warn("Relay: message gap, closing"); Dispose(); return; }
            var plain = SignalCrypto.RelayDecrypt(_key, Rid, 1, n, c);
            if (plain == null) { Log.Warn("Relay: bad ciphertext, closing"); Dispose(); return; }
            _rxN = n;
            _rx.Writer.TryWrite(plain);
        }
        catch { Dispose(); }
    }

    public void CloseFromRemote() => _rx.Writer.TryComplete();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        while (_pos >= _cur.Length)
        {
            if (!await _rx.Reader.WaitToReadAsync(ct)) return 0;
            if (_rx.Reader.TryRead(out var next)) { _cur = next; _pos = 0; }
        }
        var n = Math.Min(buffer.Length, _cur.Length - _pos);
        _cur.AsMemory(_pos, n).CopyTo(buffer);
        _pos += n;
        return n;
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
    {
        var data = buffer.ToArray();
        await _txLock.WaitAsync(ct);
        try
        {
            for (var off = 0; off < data.Length; off += ChunkSize)
            {
                if (_closed != 0) throw new IOException("relay closed");
                var len = Math.Min(ChunkSize, data.Length - off);
                var chunk = new byte[len];
                Buffer.BlockCopy(data, off, chunk, 0, len);
                var n = ++_txN;
                var c = SignalCrypto.RelayEncrypt(_key, Rid, 2, n, chunk);
                await _sig.SendAsync("rly", new JsonObject { ["rid"] = Rid, ["n"] = n, ["c"] = c });
                await Task.Delay(PaceMs, ct);
            }
        }
        finally { _txLock.Release(); }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _closed, 1) == 0)
        {
            _rx.Writer.TryComplete();
            _ = _sig.SendAsync("rly-close", new JsonObject { ["rid"] = Rid });
        }
        base.Dispose(disposing);
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override Task FlushAsync(CancellationToken ct) => Task.CompletedTask;
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
