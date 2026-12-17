using System.Linq;
using System.Text.Json.Nodes;
using LinkSuite.Service.Core;

namespace LinkSuite.Service.Platform;

/// <summary>
/// Lets a paired phone browse, search, open and delete files on the PC. The trust boundary is
/// pairing itself (same stance as terminal.exec - see docs/PROTOCOL.md): once a phone is paired
/// there is no further allow-list, matching how terminal access already works in this codebase.
/// </summary>
internal static class FileBrowser
{
    private const int MaxSearchResults = 200;
    private static readonly TimeSpan SearchBudget = TimeSpan.FromSeconds(6);

    /// <summary>Lists a directory, or - if path is empty/null - the fixed drives as pseudo-entries.</summary>
    public static JsonObject List(string? path)
    {
        try
        {
            if (string.IsNullOrEmpty(path))
            {
                var drives = new JsonArray();
                // Quick-access folders first (Downloads, Documents, Desktop, Pictures, Music, Videos) -
                // same shortcut Windows Explorer's own sidebar gives you, so the phone doesn't start
                // from a bare drive-letter list every time, which is what "start from my PC" meant.
                // Each carries an absolute "path" (fsFullPath() in app.js already prefers e.path over
                // joining e.name onto the current directory, so this works with no phone-side change)
                // and is skipped if the folder doesn't actually exist on this PC/account.
                foreach (var qa in QuickAccessFolders())
                {
                    if (Directory.Exists(qa.Path))
                    {
                        drives.Add(new JsonObject
                        {
                            ["name"] = qa.Label,
                            ["path"] = qa.Path,
                            ["isDir"] = true,
                            ["size"] = 0,
                            ["mtime"] = 0,
                            ["isQuickAccess"] = true
                        });
                    }
                }
                foreach (var d in DriveInfo.GetDrives())
                {
                    if (!d.IsReady) continue;
                    drives.Add(new JsonObject
                    {
                        ["name"] = d.Name,
                        ["isDir"] = true,
                        ["size"] = 0,
                        ["mtime"] = 0
                    });
                }
                return new JsonObject { ["ok"] = true, ["path"] = "", ["entries"] = drives };
            }

            if (!Directory.Exists(path))
                return new JsonObject { ["ok"] = false, ["error"] = "That folder doesn't exist (or isn't reachable anymore)." };

            var entries = new JsonArray();
            // NTFS enumeration order isn't guaranteed alphabetical (it can reflect on-disk/MFT order),
            // so without an explicit sort the phone's list would jump around between visits to the same
            // folder - ordering here, once, is simpler and cheaper than making every client re-sort.
            foreach (var dir in SafeEnumerate(() => Directory.GetDirectories(path))
                         .OrderBy(d => Path.GetFileName(d), StringComparer.OrdinalIgnoreCase))
            {
                var info = new DirectoryInfo(dir);
                entries.Add(new JsonObject
                {
                    ["name"] = info.Name,
                    ["isDir"] = true,
                    ["size"] = 0,
                    ["mtime"] = new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds()
                });
            }
            foreach (var file in SafeEnumerate(() => Directory.GetFiles(path))
                         .OrderBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase))
            {
                var info = new FileInfo(file);
                entries.Add(new JsonObject
                {
                    ["name"] = info.Name,
                    ["isDir"] = false,
                    ["size"] = info.Length,
                    ["mtime"] = new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds()
                });
            }
            return new JsonObject { ["ok"] = true, ["path"] = path, ["entries"] = entries };
        }
        catch (UnauthorizedAccessException)
        {
            return new JsonObject { ["ok"] = false, ["error"] = "Access denied to that folder." };
        }
        catch (Exception ex)
        {
            return new JsonObject { ["ok"] = false, ["error"] = ex.Message };
        }
    }

    /// <summary>Recursive, depth-first, time- and count-bounded name search under root (or every ready drive).</summary>
    public static JsonObject Search(string? root, string query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return new JsonObject { ["ok"] = false, ["error"] = "Enter something to search for." };

        var roots = string.IsNullOrEmpty(root)
            ? DriveInfo.GetDrives().Where(d => d.IsReady).Select(d => d.Name)
            : new[] { root };

        var matches = new JsonArray();
        var deadline = DateTime.UtcNow + SearchBudget;
        var truncated = false;

        foreach (var r in roots)
        {
            if (!SearchInto(r, query, matches, deadline, ref truncated)) break;
        }

        return new JsonObject { ["ok"] = true, ["query"] = query, ["matches"] = matches, ["truncated"] = truncated };
    }

    /// <returns>false once the result cap or time budget is hit, so the caller stops visiting more roots.</returns>
    private static bool SearchInto(string dir, string query, JsonArray matches, DateTime deadline, ref bool truncated)
    {
        if (DateTime.UtcNow > deadline || matches.Count >= MaxSearchResults) { truncated = true; return false; }

        IEnumerable<string> subdirs, files;
        try
        {
            subdirs = Directory.GetDirectories(dir);
            files = Directory.GetFiles(dir);
        }
        catch { return true; } // inaccessible folder: skip it, keep searching siblings

        foreach (var f in files)
        {
            if (Path.GetFileName(f).Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                var info = new FileInfo(f);
                matches.Add(new JsonObject { ["path"] = f, ["name"] = info.Name, ["isDir"] = false, ["size"] = info.Length });
                if (matches.Count >= MaxSearchResults) { truncated = true; return false; }
            }
            if (DateTime.UtcNow > deadline) { truncated = true; return false; }
        }

        foreach (var d in subdirs)
        {
            if (Path.GetFileName(d).Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                matches.Add(new JsonObject { ["path"] = d, ["name"] = Path.GetFileName(d), ["isDir"] = true, ["size"] = 0 });
                if (matches.Count >= MaxSearchResults) { truncated = true; return false; }
            }
            if (!SearchInto(d, query, matches, deadline, ref truncated)) return false;
        }
        return true;
    }

    public static JsonObject Open(string path)
    {
        try
        {
            if (!File.Exists(path) && !Directory.Exists(path))
                return new JsonObject { ["ok"] = false, ["error"] = "That no longer exists." };
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
            return new JsonObject { ["ok"] = true };
        }
        catch (Exception ex)
        {
            return new JsonObject { ["ok"] = false, ["error"] = ex.Message };
        }
    }

    /// <summary>Deletes to the Recycle Bin where possible, so a delete from the phone is recoverable.</summary>
    public static JsonObject Delete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(
                    path, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                    Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
            }
            else if (Directory.Exists(path))
            {
                Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(
                    path, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                    Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
            }
            else
            {
                return new JsonObject { ["ok"] = false, ["error"] = "That no longer exists." };
            }
            return new JsonObject { ["ok"] = true };
        }
        catch (Exception ex)
        {
            return new JsonObject { ["ok"] = false, ["error"] = ex.Message };
        }
    }

    private static IEnumerable<string> SafeEnumerate(Func<string[]> get)
    {
        try { return get(); } catch { return Array.Empty<string>(); }
    }

    private static IEnumerable<(string Label, string Path)> QuickAccessFolders()
    {
        // Downloads has no Environment.SpecialFolder entry (it's a "known folder", not a classic
        // special folder) - UserProfile\Downloads is the documented, stable path for it on every
        // supported Windows version, so build it directly rather than pulling in the SHGetKnownFolderPath
        // COM interop just for this one folder.
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        yield return ("Downloads", Path.Combine(profile, "Downloads"));
        yield return ("Desktop", Environment.GetFolderPath(Environment.SpecialFolder.Desktop));
        yield return ("Documents", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
        yield return ("Pictures", Environment.GetFolderPath(Environment.SpecialFolder.MyPictures));
        yield return ("Music", Environment.GetFolderPath(Environment.SpecialFolder.MyMusic));
        yield return ("Videos", Environment.GetFolderPath(Environment.SpecialFolder.MyVideos));
    }
}
