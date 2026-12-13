using LinkSuite.Service.Core;
using Microsoft.Win32;

namespace LinkSuite.Service.Platform;

/// <summary>
/// Registers LinkSuite.Service.exe under HKCU\...\Run so it starts at every Windows sign-in.
/// Called on every launch, so if the exe is moved to another folder, running it once from the new
/// location repairs the registration. No administrator rights needed.
/// </summary>
internal static class Autostart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "LinkSuite";

    public static void Enable()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) return;

            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true)
                            ?? Registry.CurrentUser.CreateSubKey(RunKey);
            var desired = $"\"{exe}\" --background";
            RemoveStaleEntries(key, exe);
            if (!string.Equals(key.GetValue(ValueName) as string, desired, StringComparison.OrdinalIgnoreCase))
            {
                key.SetValue(ValueName, desired, RegistryValueKind.String);
                Log.Info($"Registered for startup: {desired}");
            }
        }
        catch (Exception ex)
        {
            Log.Error($"Could not register for startup: {ex.Message}");
        }
    }

    /// <summary>An older install may have registered itself under a different name/path; that copy would start
    /// at sign-in and hold the port, so remove Run entries that launch another LinkSuite.Service.exe.</summary>
    private static void RemoveStaleEntries(RegistryKey key, string currentExe)
    {
        foreach (var name in key.GetValueNames())
        {
            if (name.Equals(ValueName, StringComparison.OrdinalIgnoreCase)) continue;
            if (key.GetValue(name) is not string data) continue;
            if (data.Contains("LinkSuite.Service.exe", StringComparison.OrdinalIgnoreCase) &&
                !data.Contains(currentExe, StringComparison.OrdinalIgnoreCase))
            {
                key.DeleteValue(name, throwOnMissingValue: false);
                Log.Info($"Removed stale startup entry '{name}': {data}");
            }
        }
    }

    public static void Disable()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            key?.DeleteValue(ValueName, throwOnMissingValue: false);
            Log.Info("Removed startup registration");
        }
        catch (Exception ex)
        {
            Log.Error($"Could not remove startup registration: {ex.Message}");
        }
    }

    public static bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(ValueName) is string;
        }
        catch
        {
            return false;
        }
    }
}
