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

        for (var i = 0; i < 1000; i++)
        {
            var candidate = System.IO.Path.Combine(dir, i == 0 ? safe : $"{stem} ({i}){ext}");
            try
            {
                var fs = new FileStream(candidate, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                return new IncomingTransfer(candidate, fs);
            }
            catch (IOException) when (File.Exists(candidate))
            {
                // name taken - try the next suffix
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
