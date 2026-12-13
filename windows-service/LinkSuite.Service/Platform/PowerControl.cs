using System.Diagnostics;
using System.Runtime.InteropServices;
using LinkSuite.Service.Core;
using Microsoft.Win32;

namespace LinkSuite.Service.Platform;

internal static class PowerControl
{
    public static readonly string[] Actions = { "lock", "sleep", "hibernate", "restart", "shutdown" };

    [DllImport("powrprof.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool SetSuspendState(
        [MarshalAs(UnmanagedType.U1)] bool hibernate,
        [MarshalAs(UnmanagedType.U1)] bool forceCritical,
        [MarshalAs(UnmanagedType.U1)] bool disableWakeEvent);

    // The one direction that actually works end to end: this calls the same OS entry point as Win+L,
    // on the interactive desktop, so it needs no special privilege and nothing to inject.
    // The reverse - unlocking the PC from the phone - is intentionally NOT implemented: the Windows lock
    // screen runs on a separate "secure desktop" that only Winlogon itself may draw on or send input to,
    // specifically so that no ordinary process (including this one, even running as admin) can simulate a
    // password there. The only supported way to add a remote unlock method is to register a custom Windows
    // Credential Provider - a COM component that plugs into Winlogon itself - which is a much larger, more
    // security-sensitive component than a companion app feature, and was deliberately not added here rather
    // than ship something that only partially works or that silently stores/replays the Windows password.
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LockWorkStation();

    /// <returns>null if the action can be attempted, otherwise a message for the phone.</returns>
    public static string? Validate(string action)
    {
        if (!Actions.Contains(action)) return $"Unknown power action '{action}'.";
        if (action == "hibernate" && !IsHibernateEnabled())
            return "Hibernate isn't enabled on this PC. Run \"powercfg /hibernate on\" in an administrator command prompt.";
        return null;
    }

    public static async Task ExecuteAsync(string action)
    {
        try
        {
            switch (action)
            {
                case "lock":
                    if (!LockWorkStation())
                        Log.Error($"LockWorkStation failed, Win32 error {Marshal.GetLastWin32Error()}");
                    break;
                case "sleep":
                    // false = sleep (not hibernate), false = don't force, false = allow wake events
                    if (!SetSuspendState(false, false, false))
                        Log.Error($"SetSuspendState(sleep) failed, Win32 error {Marshal.GetLastWin32Error()}");
                    break;
                case "hibernate":
                    await RunShutdownExeAsync("/h");
                    break;
                case "restart":
                    await RunShutdownExeAsync("/r /t 0");
                    break;
                case "shutdown":
                    await RunShutdownExeAsync("/s /t 0");
                    break;
            }
        }
        catch (Exception ex)
        {
            Log.Error($"Power action '{action}' failed: {ex.Message}");
        }
    }

    private static async Task RunShutdownExeAsync(string args)
    {
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "shutdown.exe"), args)
        {
            CreateNoWindow = true,
            UseShellExecute = false
        };
        using var p = Process.Start(psi);
        if (p == null) return;
        await p.WaitForExitAsync();
        if (p.ExitCode != 0) Log.Warn($"shutdown.exe {args} exited with code {p.ExitCode}");
    }

    private static bool IsHibernateEnabled()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Power");
            return key?.GetValue("HibernateEnabled") is not int v || v != 0;
        }
        catch
        {
            return true; // can't tell; let shutdown.exe try
        }
    }
}
