using System.Diagnostics;
using LinkSuite.Service.Core;

namespace LinkSuite.Service.Platform;

/// <summary>Makes sure Windows Firewall lets phones in. Asks at most once per install location.</summary>
internal static class FirewallSetup
{
    private const string Rule = "LinkSuite";

    public static void EnsureOnce()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (exe == null) return;
            var marker = Path.Combine(AppPaths.DataDir, "firewall-asked.txt");
            if (IsAllowed(exe)) { File.Delete(marker); return; } // marker no longer needed

            if (File.Exists(marker) && File.ReadAllText(marker) == exe) return;
            File.WriteAllText(marker, exe);

            if (MessageBox.Show("Windows Firewall is not set up for LinkSuite, so your phone may not connect.\n\n" +
                    "Allow it now on private networks? Windows will ask for administrator permission.",
                    "LinkSuite", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

            // Remove old rules for this exe first: a leftover Block rule would override the Allow rule.
            var args = $"/c netsh advfirewall firewall delete rule name=all program=\"{exe}\" & " +
                       $"netsh advfirewall firewall add rule name={Rule} dir=in action=allow program=\"{exe}\" " +
                       $"protocol=TCP localport={PeerServer.Port},52123 profile=private,domain";
            using var p = Process.Start(new ProcessStartInfo("cmd.exe", args)
            {
                UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden
            });
            p?.WaitForExit();
            Log.Info(IsAllowed(exe) ? "Firewall rule added" : "Firewall rule was not added");
        }
        catch (Exception ex) // includes the user cancelling the administrator prompt
        {
            Log.Warn($"Firewall setup skipped: {ex.Message}");
        }
    }

    private static bool IsAllowed(string exe)
    {
        using var p = Process.Start(new ProcessStartInfo("netsh", $"advfirewall firewall show rule name={Rule} verbose")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true
        })!;
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return p.ExitCode == 0 && output.Contains(exe, StringComparison.OrdinalIgnoreCase);
    }
}
