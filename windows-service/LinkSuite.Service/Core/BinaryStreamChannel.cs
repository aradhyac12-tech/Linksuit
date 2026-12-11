using System.Net.Security;

namespace LinkSuite.Service.Core;

/// <summary>
/// One connected binary stream socket (post-handshake). Frame format:
/// [len:4 big-endian][type:1][payload:len-1]. See docs/PROTOCOL.md.
/// </summary>
public class BinaryStreamChannel(SslStream stream) : IDisposable
{
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public async Task WriteFrameAsync(StreamFrameType type, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            var len = payload.Length + 1;
            var header = new byte[5];
            header[0] = (byte)(len >> 24);
            header[1] = (byte)(len >> 16);
            header[2] = (byte)(len >> 8);
            header[3] = (byte)len;
            header[4] = (byte)type;

            await stream.WriteAsync(header, ct);
            await stream.WriteAsync(payload, ct);
            await stream.FlushAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public void Dispose() => stream.Dispose();
}
