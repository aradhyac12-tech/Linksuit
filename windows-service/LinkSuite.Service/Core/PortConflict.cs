using System.Diagnostics;
using System.Net.Sockets;

namespace LinkSuite.Service.Core;

/// <summary>
/// Handles "port already in use" at startup. The usual cause is an older LinkSuite.Service that is
/// still running (e.g. started at sign-in) and still holding the port.
/// </summary>
internal static class PortConflict
{
    public static bool IsAddressInUse(Exception ex) =>
        ex is SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse } ||
        ex.InnerException is SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse };

    /// <summary>Finds the process listening on a TCP port (null if unknown).</summary>
    public static (int Pid, string Name)? FindListener(int port)
    {
        try
        {
            var psi = new ProcessStartInfo("netstat", "-ano -p TCP")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var p = Process.Start(psi);
            if (p == null) return null;
            var text = p.StandardOutput.ReadToEnd();
            p.WaitForExit(5000);

            foreach (var raw in text.Split('\n'))
            {
                // "  TCP    0.0.0.0:52122    0.0.0.0:0    LISTENING    1234" (state word is localized, so don't match it)
                var parts = raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 5 || !parts[0].Equals("TCP", StringComparison.OrdinalIgnoreCase)) continue;
                if (!parts[1].EndsWith(":" + port, StringComparison.Ordinal)) continue;
                if (!parts[2].EndsWith(":0", StringComparison.Ordinal)) continue;
                if (!int.TryParse(parts[^1], out var pid)) continue;
                string name;
                try { name = Process.GetProcessById(pid).ProcessName; } catch { name = "unknown"; }
                return (pid, name);
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not look up who is using port {port}: {ex.Message}");
        }
        return null;
    }

    /// <summary>
    /// Closes other LinkSuite.Service processes (older versions). Returns how many were closed.
    /// </summary>
    public static int CloseOtherInstances()
    {
        var closed = 0;
        var me = Environment.ProcessId;
        foreach (var proc in Process.GetProcessesByName("LinkSuite.Service"))
        {
            using (proc)
            {
                if (proc.Id == me) continue;
                try
                {
                    proc.Kill(entireProcessTree: true);
                    proc.WaitForExit(5000);
                    closed++;
                    Log.Info($"Closed older LinkSuite.Service process {proc.Id}");
                }
                catch (Exception ex)
                {
                    Log.Warn($"Could not close LinkSuite.Service process {proc.Id}: {ex.Message}");
                }
            }
        }
        return closed;
    }
}
