using System.Collections.Concurrent;

namespace LinkSuite.Service.Core;

public enum StreamFrameType : byte
{
    WebcamJpeg = 1,
    MicOpus = 2,
    MicPcm = 3 // raw 16-bit PCM — the default, no codec-config guesswork (see MicPlugin.UseOpus)
}

/// <summary>
/// Tracks pending binary-stream tokens (issued by a plugin when it answers
/// webcam.start/audio.mic.start) and hands the eventually-connected socket
/// back to whichever plugin asked for it. See docs/PROTOCOL.md "Binary
/// stream channel".
/// </summary>
public class StreamHub
{
    private readonly ConcurrentDictionary<string, TaskCompletionSource<BinaryStreamChannel>> _pending = new();

    /// <summary>Called by a plugin (e.g. WebcamPlugin) before replying with the token.</summary>
    public string RegisterPendingStream()
    {
        var token = Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<BinaryStreamChannel>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[token] = tcs;

        // Expire unclaimed tokens so an open stream port can't be reused indefinitely.
        _ = Task.Delay(TimeSpan.FromSeconds(30)).ContinueWith(_ =>
        {
            if (_pending.TryRemove(token, out var leftover))
                leftover.TrySetCanceled();
        });

        return token;
    }

    /// <summary>Called by a plugin after registering, to await the matching connection.</summary>
    public Task<BinaryStreamChannel> WaitForStreamAsync(string token) =>
        _pending.TryGetValue(token, out var tcs) ? tcs.Task : Task.FromCanceled<BinaryStreamChannel>(default);

    /// <summary>Called by StreamServerHost once a phone connects and presents a token.</summary>
    public bool TryClaim(string token, BinaryStreamChannel channel)
    {
        if (_pending.TryRemove(token, out var tcs))
        {
            tcs.TrySetResult(channel);
            return true;
        }
        return false;
    }
}
