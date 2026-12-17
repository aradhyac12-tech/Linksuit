using System.Threading.Channels;
using LinkSuite.Service.Core;

namespace LinkSuite.Service.Handlers;

/// <summary>A phone -> PC file in progress, written to Downloads\LinkSuite.</summary>
internal sealed class IncomingTransfer
{
    private readonly FileStream _stream;
    // Each chunk used to be written to disk synchronously, inline in the same connection loop that
    // reads the next chunk off the network - so a slow write (antivirus real-time scanning, a spun-down
    // drive, a OneDrive/Dropbox folder, anything) stalled network reads for exactly as long as the disk
    // took, chunk after chunk, adding straight onto the total transfer time. Queueing chunks here and
    // writing them on a separate task lets the connection keep reading and decoding the *next* chunk
    // while this one is still being written - the two no longer wait on each other. Bounded (not
    // unbounded) so a disk that's persistently slower than the network applies backpressure (WriteAsync
    // below blocks) instead of buffering an ever-growing backlog of chunks in memory.
    private readonly Channel<byte[]> _writeQueue = Channel.CreateBounded<byte[]>(
        new BoundedChannelOptions(32) { FullMode = BoundedChannelFullMode.Wait, SingleReader = true, SingleWriter = true });
    private readonly Task _writerTask;
    public string Path { get; }
    public string Name { get; }
    public long Written { get; private set; }

    private IncomingTransfer(string path, FileStream stream)
    {
        Path = path;
        Name = System.IO.Path.GetFileName(path);
        _stream = stream;
        _writerTask = RunWriterAsync();
    }

    private async Task RunWriterAsync()
    {
        await foreach (var data in _writeQueue.Reader.ReadAllAsync())
            await _stream.WriteAsync(data);
    }

    public static IncomingTransfer Create(string requestedName)
    {
        var dir = AppPaths.ReceivedFilesDir;
        var safe = SanitizeName(requestedName);
        var stem = System.IO.Path.GetFileNameWithoutExtension(safe);
        var ext = System.IO.Path.GetExtension(safe);

        // Likely real bug behind "even a 98 KB file took a minute": this used to probe every taken
        // name by actually calling FileMode.CreateNew and catching the resulting IOException. Opening
        // a file handle that's bound to fail is a real filesystem syscall, and in .NET an exception
        // throw/catch carries real overhead (stack-trace capture included) - cheap once, but anyone
        // repeatedly sending a file with the same name (exactly what happens while testing this
        // feature over and over, as this project's own CI and manual testing both do) ends up with
        // dozens of "name (N).ext" files already in the folder, so every new send had to throw and
        // catch its way through N exceptions before finding a free name - on an older/slower disk,
        // that alone could plausibly add up to real seconds, maybe more. A plain File.Exists() check
        // does the same job with a lightweight existence check instead of exception-driven control
        // flow, so only the one actually-free name ever reaches CreateNew.
        for (var i = 0; i < 1000; i++)
        {
            var candidate = System.IO.Path.Combine(dir, i == 0 ? safe : $"{stem} ({i}){ext}");
            if (File.Exists(candidate)) continue;
            try
            {
                // FileOptions.Asynchronous so the background writer's WriteAsync (below) actually does
                // async I/O instead of a synchronous write dressed up as a Task - without this flag,
                // .NET falls back to running "async" FileStream writes on a thread-pool thread, which
                // works but defeats part of the point of decoupling writes from the network read loop.
                var fs = new FileStream(candidate, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 4096, FileOptions.Asynchronous);
                return new IncomingTransfer(candidate, fs);
            }
            catch (IOException) when (File.Exists(candidate))
            {
                // Another process (or another transfer) created it between our check and CreateNew -
                // genuinely rare, so paying the exception cost here is fine. Try the next suffix.
            }
        }
        throw new IOException("Could not find a free file name.");
    }

    /// <summary>Enqueues the chunk for the background writer and returns once it's accepted - not once
    /// it's physically on disk (see the writer task above). Quota checks against Written (the caller
    /// does this before calling) are unaffected: Written counts accepted bytes, exactly as it always
    /// has, so a file can't be accepted past the size limit just because the disk is lagging.</summary>
    public async Task WriteAsync(byte[] data)
    {
        Written += data.Length;
        await _writeQueue.Writer.WriteAsync(data);
    }

    /// <summary>Waits for every queued chunk to actually reach disk before closing the file - so
    /// "Received file" is only reported once it's true, not once the last chunk was merely accepted.</summary>
    public async Task CompleteAsync()
    {
        _writeQueue.Writer.Complete();
        await _writerTask;
        _stream.Dispose();
    }

    /// <summary>Connection dropped mid-transfer: remove the partial file.</summary>
    public void Abort()
    {
        try { _writeQueue.Writer.TryComplete(); } catch { }
        try { _stream.Dispose(); } catch { }
        try { File.Delete(Path); } catch { }
    }

    private static string SanitizeName(string name)
    {
        var leaf = System.IO.Path.GetFileName(name ?? "");           // strips any directory part
        foreach (var c in System.IO.Path.GetInvalidFileNameChars()) leaf = leaf.Replace(c, '_');
        leaf = leaf.Trim().TrimEnd('.');
        if (leaf.Length == 0) leaf = "file";
        if (leaf.Length > 120) leaf = leaf[..120];
        // Reserved device names (CON, NUL, COM1...) are not valid file names on Windows.
        var stem = System.IO.Path.GetFileNameWithoutExtension(leaf).ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" || (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && char.IsDigit(stem[3])))
            leaf = "_" + leaf;
        return leaf;
    }
}
