using System.Diagnostics;
using System.ServiceProcess;
using System.Text.Json.Nodes;
using LinkSuite.Service.Core;

namespace LinkSuite.Service.Platform;

/// <summary>
/// Lets a paired phone see what's running on the PC (apps with a visible window, Windows services)
/// and installed apps it can launch, plus end/restart either. Same trust-boundary stance as
/// terminal.exec and FileBrowser: pairing itself is the only gate, no further allow-list.
/// </summary>
internal static class AppManager
{
    // ---- Running apps (processes with a visible main window) ----

    public static JsonObject ListRunningApps()
    {
        var apps = new JsonArray();
        foreach (var p in Process.GetProcesses())
        {
            try
            {
                if (string.IsNullOrEmpty(p.MainWindowTitle)) continue;
                apps.Add(new JsonObject
                {
                    ["pid"] = p.Id,
                    ["name"] = p.ProcessName,
                    ["title"] = p.MainWindowTitle
                });
            }
            catch { /* exited or access denied between enumeration and read */ }
            finally { p.Dispose(); }
        }
        return new JsonObject { ["ok"] = true, ["apps"] = apps };
    }

    /// <summary>Installed apps the phone can launch, from the Start Menu's shortcuts (what a user would click).</summary>
    public static JsonObject ListInstalledApps()
    {
        try
        {
            var roots = new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu),
                Environment.GetFolderPath(Environment.SpecialFolder.StartMenu)
            };
            var byName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var root in roots)
            {
                if (!Directory.Exists(root)) continue;
                IEnumerable<string> shortcuts;
                try { shortcuts = Directory.EnumerateFiles(root, "*.lnk", SearchOption.AllDirectories); }
                catch { continue; }
                foreach (var link in shortcuts)
                {
                    var name = Path.GetFileNameWithoutExtension(link);
                    if (!byName.ContainsKey(name)) byName[name] = link; // .lnk path itself launches fine via ShellExecute
                }
            }
            var apps = new JsonArray();
            foreach (var kv in byName.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
                apps.Add(new JsonObject { ["name"] = kv.Key, ["path"] = kv.Value });
            return new JsonObject { ["ok"] = true, ["apps"] = apps };
        }
        catch (Exception ex)
        {
            return new JsonObject { ["ok"] = false, ["error"] = ex.Message };
        }
    }

    public static JsonObject OpenApp(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path)) return new JsonObject { ["ok"] = false, ["error"] = "No app path given." };
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            return new JsonObject { ["ok"] = true };
        }
        catch (Exception ex)
        {
            return new JsonObject { ["ok"] = false, ["error"] = ex.Message };
        }
    }

    public static JsonObject EndTask(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            var name = p.ProcessName;
            p.Kill(entireProcessTree: true);
            return new JsonObject { ["ok"] = true, ["name"] = name };
        }
        catch (ArgumentException)
        {
            return new JsonObject { ["ok"] = false, ["error"] = "That app has already closed." };
        }
        catch (Exception ex)
        {
            return new JsonObject { ["ok"] = false, ["error"] = ex.Message };
        }
    }

    /// <summary>Kills the process, then relaunches it from its own executable path if that could be read first.</summary>
    public static JsonObject RestartApp(int pid)
    {
        string? exePath = null;
        try
        {
            using var p = Process.GetProcessById(pid);
            try { exePath = p.MainModule?.FileName; } catch { /* some system processes deny this */ }
            p.Kill(entireProcessTree: true);
        }
        catch (ArgumentException)
        {
            return new JsonObject { ["ok"] = false, ["error"] = "That app has already closed." };
        }
        catch (Exception ex)
        {
            return new JsonObject { ["ok"] = false, ["error"] = ex.Message };
        }

        if (string.IsNullOrEmpty(exePath))
            return new JsonObject { ["ok"] = false, ["error"] = "Closed it, but couldn't find its program file to relaunch it." };

        try
        {
            Process.Start(new ProcessStartInfo(exePath) { UseShellExecute = true });
            return new JsonObject { ["ok"] = true };
        }
        catch (Exception ex)
        {
            return new JsonObject { ["ok"] = false, ["error"] = $"Closed it, but couldn't relaunch it: {ex.Message}" };
        }
    }

    // ---- Windows services ----

    public static JsonObject ListServices()
    {
        try
        {
            var services = new JsonArray();
            foreach (var s in ServiceController.GetServices())
            {
                try
                {
                    services.Add(new JsonObject
                    {
                        ["name"] = s.ServiceName,
                        ["displayName"] = s.DisplayName,
                        ["status"] = s.Status.ToString()
                    });
                }
                catch { /* transient query failure for this one service */ }
                finally { s.Dispose(); }
            }
            return new JsonObject { ["ok"] = true, ["services"] = services };
        }
        catch (Exception ex)
        {
            return new JsonObject { ["ok"] = false, ["error"] = ex.Message };
        }
    }

    public static JsonObject StopService(string name)
    {
        try
        {
            using var s = new ServiceController(name);
            if (s.Status != ServiceControllerStatus.Stopped)
            {
                s.Stop();
                s.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(15));
            }
            return new JsonObject { ["ok"] = true };
        }
        catch (Exception ex)
        {
            return new JsonObject { ["ok"] = false, ["error"] = ex.Message };
        }
    }

    public static JsonObject RestartService(string name)
    {
        try
        {
            using var s = new ServiceController(name);
            if (s.Status != ServiceControllerStatus.Stopped)
            {
                s.Stop();
                s.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(15));
            }
            s.Start();
            s.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(15));
            return new JsonObject { ["ok"] = true };
        }
        catch (Exception ex)
        {
            return new JsonObject { ["ok"] = false, ["error"] = ex.Message };
        }
    }
}
