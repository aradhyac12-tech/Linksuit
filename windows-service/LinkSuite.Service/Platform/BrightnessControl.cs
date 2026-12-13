using System.Management;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using LinkSuite.Service.Core;

namespace LinkSuite.Service.Platform;

internal readonly record struct BrightnessResult(bool Ok, int Level, string? Error)
{
    public JsonObject ToJson()
    {
        var o = new JsonObject { ["ok"] = Ok, ["level"] = Level };
        if (Error != null) o["error"] = Error;
        return o;
    }
}

/// <summary>
/// Display brightness, 0-100. Tries the built-in panel first (WMI - laptops, all-in-ones), then
/// external monitors over DDC/CI (dxva2). Monitors with DDC/CI switched off in their on-screen
/// menu can't be controlled from software.
/// </summary>
internal static class BrightnessControl
{
    private const string NoDisplay =
        "No adjustable display found. For an external monitor, enable DDC/CI in its on-screen menu.";

    public static BrightnessResult Get()
    {
        try
        {
            var wmi = GetWmi();
            if (wmi.HasValue) return new BrightnessResult(true, wmi.Value, null);
        }
        catch (Exception ex)
        {
            Log.Info($"WMI brightness read unavailable: {ex.Message}");
        }

        try
        {
            var ddc = GetDdc();
            if (ddc.HasValue) return new BrightnessResult(true, ddc.Value, null);
        }
        catch (Exception ex)
        {
            Log.Warn($"DDC/CI brightness read failed: {ex.Message}");
        }

        return new BrightnessResult(false, 0, NoDisplay);
    }

    public static BrightnessResult Set(int level)
    {
        level = Math.Clamp(level, 0, 100);
        var applied = false;

        try { applied |= SetWmi(level); }
        catch (Exception ex) { Log.Info($"WMI brightness set unavailable: {ex.Message}"); }

        try { applied |= SetDdc(level); }
        catch (Exception ex) { Log.Warn($"DDC/CI brightness set failed: {ex.Message}"); }

        return applied
            ? new BrightnessResult(true, level, null)
            : new BrightnessResult(false, 0, NoDisplay);
    }

    // ---------------------------------------------------------------- WMI (built-in panels)

    private static int? GetWmi()
    {
        using var searcher = new ManagementObjectSearcher(@"root\WMI",
            "SELECT CurrentBrightness FROM WmiMonitorBrightness WHERE Active=TRUE");
        foreach (var o in searcher.Get())
        {
            using var mo = (ManagementObject)o;
            return Convert.ToInt32(mo["CurrentBrightness"]);
        }
        return null;
    }

    private static bool SetWmi(int level)
    {
        var any = false;
        using var searcher = new ManagementObjectSearcher(@"root\WMI",
            "SELECT * FROM WmiMonitorBrightnessMethods WHERE Active=TRUE");
        foreach (var o in searcher.Get())
        {
            using var mo = (ManagementObject)o;
            mo.InvokeMethod("WmiSetBrightness", new object[] { (uint)1, (byte)level });
            any = true;
        }
        return any;
    }

    // ---------------------------------------------------------------- DDC/CI (external monitors)

    private static int? GetDdc()
    {
        var monitors = EnumeratePhysicalMonitors();
        try
        {
            foreach (var mon in monitors)
            {
                if (GetMonitorBrightness(mon.hPhysicalMonitor, out var min, out var cur, out var max) && max > min)
                    return (int)Math.Round((cur - min) * 100.0 / (max - min));
            }
            return null;
        }
        finally
        {
            DestroyMonitors(monitors);
        }
    }

    private static bool SetDdc(int level)
    {
        var any = false;
        var monitors = EnumeratePhysicalMonitors();
        try
        {
            foreach (var mon in monitors)
            {
                if (!GetMonitorBrightness(mon.hPhysicalMonitor, out var min, out _, out var max) || max <= min) continue;
                var raw = (uint)(min + Math.Round(level * (max - min) / 100.0));
                any |= SetMonitorBrightness(mon.hPhysicalMonitor, raw);
            }
        }
        finally
        {
            DestroyMonitors(monitors);
        }
        return any;
    }

    private static void DestroyMonitors(List<PHYSICAL_MONITOR> monitors)
    {
        if (monitors.Count > 0) DestroyPhysicalMonitors((uint)monitors.Count, monitors.ToArray());
    }

    /// <summary>Callers must pass the result to <see cref="DestroyMonitors"/> when done.</summary>
    private static List<PHYSICAL_MONITOR> EnumeratePhysicalMonitors()
    {
        var handles = new List<IntPtr>();
        bool Collect(IntPtr hMonitor, IntPtr hdc, ref RECT rect, IntPtr data)
        {
            handles.Add(hMonitor);
            return true;
        }
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, Collect, IntPtr.Zero);

        var result = new List<PHYSICAL_MONITOR>();
        foreach (var h in handles)
        {
            if (!GetNumberOfPhysicalMonitorsFromHMONITOR(h, out var count) || count == 0) continue;
            var arr = new PHYSICAL_MONITOR[count];
            if (GetPhysicalMonitorsFromHMONITOR(h, count, arr)) result.AddRange(arr);
        }
        return result;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential, Pack = 1, CharSet = CharSet.Unicode)]
    private struct PHYSICAL_MONITOR
    {
        public IntPtr hPhysicalMonitor;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szPhysicalMonitorDescription;
    }

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref RECT lprcMonitor, IntPtr dwData);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, out uint count);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, uint count, [Out] PHYSICAL_MONITOR[] monitors);

    [DllImport("dxva2.dll")]
    private static extern bool GetMonitorBrightness(IntPtr hMonitor, out uint min, out uint current, out uint max);

    [DllImport("dxva2.dll")]
    private static extern bool SetMonitorBrightness(IntPtr hMonitor, uint level);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool DestroyPhysicalMonitors(uint count, [In] PHYSICAL_MONITOR[] monitors);
}
