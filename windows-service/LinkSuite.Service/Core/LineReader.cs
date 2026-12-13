using System.Text;

namespace LinkSuite.Service.Core;

/// <summary>Bounded, timeout-aware reader for newline-delimited messages.</summary>
internal sealed class LineReader
{
    private readonly Stream _stream;
    private readonly byte[] _buffer = new byte[16 * 1024];
    private int _pos;
    private int _len;

    public LineReader(Stream stream) => _stream = stream;

    /// <returns>The next line, or null if the peer closed the connection.</returns>
    /// <exception cref="TimeoutException">Nothing arrived within <paramref name="idleTimeout"/>.</exception>
    /// <exception cref="InvalidDataException">The line exceeded <paramref name="maxBytes"/>.</exception>
    public async Task<string?> ReadLineAsync(int maxBytes, TimeSpan idleTimeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(idleTimeout);
        var acc = new MemoryStream();
        try
        {
            while (true)
            {
                if (_pos >= _len)
                {
                    _len = await _stream.ReadAsync(_buffer.AsMemory(), cts.Token);
                    _pos = 0;
                    if (_len == 0) return acc.Length == 0 ? null : Decode(acc);
                }

                int newline = Array.IndexOf(_buffer, (byte)'\n', _pos, _len - _pos);
                int take = newline >= 0 ? newline - _pos : _len - _pos;
                if (acc.Length + take > maxBytes) throw new InvalidDataException("Line too long");
                acc.Write(_buffer, _pos, take);

                if (newline >= 0)
                {
                    _pos = newline + 1;
                    return Decode(acc);
                }
                _pos = _len;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("Read timed out");
        }
    }

    private static string Decode(MemoryStream m) =>
        Encoding.UTF8.GetString(m.GetBuffer(), 0, (int)m.Length).TrimEnd('\r');
}
