using System.Threading.Channels;
using SIPSorcery.Net;

namespace LinkSuite.Service.Signaling;

/// <summary>
/// Presents a WebRTC data channel as a plain byte stream, so the exact same newline-delimited protocol
/// (and PeerServer session code) that runs over TLS on the LAN runs over WebRTC. Writes are split into
/// small messages; reads reassemble them. DTLS (built into WebRTC) provides the encryption.
/// </summary>
internal sealed class DataChannelStream : Stream
{
    private const int ChunkSize = 16_000;
    private readonly RTCDataChannel _dc;
    private readonly Channel<byte[]> _rx = Channel.CreateUnbounded<byte[]>();
    private byte[] _cur = Array.Empty<byte>();
    private int _pos;

    public DataChannelStream(RTCDataChannel dc)
    {
        _dc = dc;
        dc.onmessage += (_, _, data) => _rx.Writer.TryWrite(data);
        dc.onclose += () => _rx.Writer.TryComplete();
        dc.onerror += _ => _rx.Writer.TryComplete();
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        while (_pos >= _cur.Length)
        {
            if (!await _rx.Reader.WaitToReadAsync(ct)) return 0; // channel closed = end of stream
            if (_rx.Reader.TryRead(out var next)) { _cur = next; _pos = 0; }
        }
        var n = Math.Min(buffer.Length, _cur.Length - _pos);
        _cur.AsMemory(_pos, n).CopyTo(buffer);
        _pos += n;
        return n;
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
    {
        var data = buffer.ToArray();
        for (var off = 0; off < data.Length; off += ChunkSize)
        {
            ct.ThrowIfCancellationRequested();
            var len = Math.Min(ChunkSize, data.Length - off);
            var chunk = new byte[len];
            Buffer.BlockCopy(data, off, chunk, 0, len);
            _dc.send(chunk);
        }
        return ValueTask.CompletedTask;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _rx.Writer.TryComplete();
            try { _dc.close(); } catch { }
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
