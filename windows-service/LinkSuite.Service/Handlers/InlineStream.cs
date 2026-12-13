using System.Diagnostics;
using System.Text.Json.Nodes;
using LinkSuite.Service.Core;

namespace LinkSuite.Service.Handlers;

/// <summary>
/// Lets a capture session send its frames over the control connection (which already works on LAN,
/// WebRTC and relay) instead of the separate port 52123. Each Write is one [len:4][type:1][payload] frame.
/// </summary>
internal sealed class InlineStream(PeerConnection conn, string type, int minGapMs, int batchBytes) : Stream
{
    private readonly MemoryStream _batch = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private long _last = -1000;

    public override void Write(byte[] buffer, int offset, int count)
    {
        _batch.Write(buffer, offset + 5, count - 5);
        if (_batch.Length < batchBytes) return;
        // Bug fixed here: this used to clear the batch unconditionally once it reached batchBytes, even
        // when the minGapMs check below said "not yet" - silently discarding that audio/video instead of
        // sending it on the next call once enough time had passed. Now it only ever clears what it sent.
        if (_clock.ElapsedMilliseconds - _last < minGapMs) return;
        _last = _clock.ElapsedMilliseconds;
        conn.SendAsync(type, new JsonObject { ["data"] = Convert.ToBase64String(_batch.ToArray()) })
            .GetAwaiter().GetResult(); // throwing here ends the capture session
        _batch.SetLength(0);
    }

    public override void Flush() { }
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
