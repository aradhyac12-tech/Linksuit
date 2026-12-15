using LinkSuite.Service.Core;

namespace LinkSuite.Service.Handlers;

/// <summary>A phone -> PC file in progress, written to Downloads\LinkSuite.</summary>
internal sealed class IncomingTransfer
{
    private readonly FileStream _stream;
    public string Path { get; }
    public string Name { get; }
    public long Written { get; private set; }

    private IncomingTransfer(string path, FileStream stream)
    {
        Path = path;
        Name = System.IO.Path.GetFileName(path);
        _stream = stream;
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
                var fs = new FileStream(candidate, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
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

    public void Write(byte[] data)
    {
        _stream.Write(data, 0, data.Length);
        Written += data.Length;
    }

    public void Complete() => _stream.Dispose();

    /// <summary>Connection dropped mid-transfer: remove the partial file.</summary>
    public void Abort()
    {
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
