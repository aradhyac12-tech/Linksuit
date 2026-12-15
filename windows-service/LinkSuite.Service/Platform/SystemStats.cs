using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using LinkSuite.Service.Core;

namespace LinkSuite.Service.Platform;

/// <summary>
/// PC performance snapshot: CPU, RAM, GPU, disk. The original fields (cpuPercent, totalRamMb, usedRamMb,
/// topProcesses) are kept exactly as before so nothing that already parses them breaks; everything below
/// is new and purely additive. Every new source is wrapped so a PC with no discrete GPU, or a machine
/// (such as a CI runner) that lacks the "GPU Engine" performance-counter category, still returns a clean
/// snapshot instead of throwing - gpu.available / disk.available say when a figure could not be read.
/// </summary>
internal static class SystemStats
{
    private static readonly object Gate = new();
    private static ulong _prevIdle, _prevTotal;

    private static JsonObject? _cpuInfoCache;
    private static List<(string Name, long VramMb)>? _gpuNamesCache;
    private static PerformanceCounter? _gpuCounterProbe; // null once we know the category doesn't exist
    private static bool _gpuProbed;
    private static PerformanceCounter? _diskTimeCounter, _diskReadCounter, _diskWriteCounter;
    private static bool _diskCountersProbed;

    public static async Task<JsonObject> SnapshotAsync()
    {
        var cpu = await Task.Run(SampleCpu);
        var processes = new JsonArray();
        foreach (var p in TopProcesses(5))
            processes.Add(p);

        var cpuInfo = GetCpuInfo();
        cpuInfo = new JsonObject
        {
            ["name"] = cpuInfo["name"]?.DeepClone(),
            ["cores"] = cpuInfo["cores"]?.DeepClone(),
            ["threads"] = cpuInfo["threads"]?.DeepClone(),
            ["mhz"] = cpuInfo["mhz"]?.DeepClone(),
            ["percent"] = Math.Round(cpu, 1)
        };

        return new JsonObject
        {
            // kept for any older client - do not remove
            ["cpuPercent"] = Math.Round(cpu, 1),
            ["totalRamMb"] = TotalRamMb(),
            ["usedRamMb"] = UsedRamMb(),
            ["topProcesses"] = processes,

            // new, additive detail
            ["cpu"] = cpuInfo,
            ["gpu"] = await Task.Run(SampleGpu),
            ["disk"] = await Task.Run(SampleDisk),
            ["battery"] = SampleBattery()
        };
    }

    // Win32_Battery only returns a row on machines that actually have one (laptops/tablets); a
    // desktop PC legitimately has no battery at all, which is different from "couldn't read it" -
    // available:false covers both, same pattern as gpu/disk above, so the phone side doesn't need to
    // guess which case it is.
    private static JsonObject SampleBattery()
    {
        var result = new JsonObject { ["available"] = false };
        try
        {
            using var searcher = new ManagementObjectSearcher("select EstimatedChargeRemaining, BatteryStatus from Win32_Battery");
            foreach (ManagementObject mo in searcher.Get())
            {
                var pct = Convert.ToInt32(mo["EstimatedChargeRemaining"] ?? 0);
                var status = Convert.ToInt32(mo["BatteryStatus"] ?? 0);
                // BatteryStatus per WMI docs: 1=discharging, 2=on AC/charging-not-draining, 6=charging, 7=charging+high, 8=charging+low, 9=charging+critical.
                var charging = status is 2 or 6 or 7 or 8 or 9;
                result["available"] = true;
                result["percent"] = Math.Clamp(pct, 0, 100);
                result["charging"] = charging;
                break; // first battery is enough for a companion-app display
            }
        }
        catch (Exception ex) { Log.Info($"Stats: battery unavailable ({ex.Message})"); }
        return result;
    }

    private static double SampleCpu()
    {
        lock (Gate)
        {
            if (_prevTotal == 0)
            {
                ReadTimes(out _prevIdle, out _prevTotal);
                Thread.Sleep(250);
            }
            ReadTimes(out var idle, out var total);
            var dIdle = idle - _prevIdle;
            var dTotal = total - _prevTotal;
            _prevIdle = idle;
            _prevTotal = total;
            if (dTotal == 0) return 0;
            return Math.Clamp(100.0 * (1.0 - (double)dIdle / dTotal), 0, 100);
        }
    }

    private static JsonObject GetCpuInfo()
    {
        if (_cpuInfoCache != null) return _cpuInfoCache;
        string name = "Unknown CPU";
        long mhz = 0;
        try
        {
            using var searcher = new ManagementObjectSearcher("select Name, MaxClockSpeed from Win32_Processor");
            foreach (ManagementObject mo in searcher.Get())
            {
                name = (mo["Name"] as string)?.Trim() ?? name;
                mhz = Convert.ToInt64(mo["MaxClockSpeed"] ?? 0);
                break; // first physical CPU is enough for a companion-app display
            }
        }
        catch (Exception ex) { Log.Info($"Stats: CPU info unavailable ({ex.Message})"); }

        _cpuInfoCache = new JsonObject
        {
            ["name"] = name,
            ["cores"] = Environment.ProcessorCount, // logical; good enough without another WMI round trip
            ["threads"] = Environment.ProcessorCount,
            ["mhz"] = mhz
        };
        return _cpuInfoCache;
    }

    private static JsonObject SampleGpu()
    {
        var result = new JsonObject { ["available"] = false };
        try
        {
            _gpuNamesCache ??= ReadGpuNamesFromWmi();
            if (_gpuNamesCache.Count > 0)
            {
                result["name"] = _gpuNamesCache[0].Name;
                var vram = _gpuNamesCache[0].VramMb;
                if (vram > 0) result["vramTotalMb"] = vram;
            }

            if (!_gpuProbed)
            {
                _gpuProbed = true;
                if (PerformanceCounterCategory.Exists("GPU Engine"))
                {
                    try
                    {
                        var category = new PerformanceCounterCategory("GPU Engine");
                        var instances = category.GetInstanceNames();
                        // One persistent counter per instance so the usual "needs two samples" warm-up
                        // only costs the very first snapshot, the same pattern SampleCpu() already uses.
                        _gpuEngineCounters = instances
                            .Select(i => { try { return new PerformanceCounter("GPU Engine", "Utilization Percentage", i, true); } catch { return null; } })
                            .Where(c => c != null).Cast<PerformanceCounter>().ToList();
                    }
                    catch (Exception ex) { Log.Info($"Stats: GPU Engine counters unavailable ({ex.Message})"); }
                }
            }

            if (_gpuEngineCounters is { Count: > 0 })
            {
                double sum = 0;
                foreach (var c in _gpuEngineCounters)
                {
                    try { sum += c.NextValue(); } catch { /* instance may have gone away between samples */ }
                }
                result["available"] = true;
                result["percent"] = Math.Round(Math.Clamp(sum, 0, 100), 1);
            }
            else if (result.ContainsKey("name"))
            {
                // we know the card's name/VRAM from WMI but have no usage counter (e.g. CI runner, old driver)
                result["available"] = false;
                result["note"] = "GPU usage counters not available on this machine";
            }
        }
        catch (Exception ex)
        {
            Log.Info($"Stats: GPU sample failed ({ex.Message})");
        }
        return result;
    }

    private static List<PerformanceCounter>? _gpuEngineCounters;

    private static List<(string Name, long VramMb)> ReadGpuNamesFromWmi()
    {
        var list = new List<(string, long)>();
        try
        {
            using var searcher = new ManagementObjectSearcher("select Name, AdapterRAM from Win32_VideoController");
            foreach (ManagementObject mo in searcher.Get())
            {
                var name = (mo["Name"] as string)?.Trim();
                if (string.IsNullOrEmpty(name)) continue;
                long vramMb = 0;
                try { vramMb = Convert.ToInt64(mo["AdapterRAM"] ?? 0) / (1024 * 1024); } catch { /* some drivers report nothing or garbage here */ }
                list.Add((name, vramMb));
            }
        }
        catch (Exception ex) { Log.Info($"Stats: GPU names unavailable ({ex.Message})"); }
        return list;
    }

    private static JsonObject SampleDisk()
    {
        var result = new JsonObject { ["available"] = false, ["drives"] = new JsonArray() };
        try
        {
            if (!_diskCountersProbed)
            {
                _diskCountersProbed = true;
                try
                {
                    if (PerformanceCounterCategory.Exists("PhysicalDisk") &&
                        PerformanceCounterCategory.InstanceExists("_Total", "PhysicalDisk"))
                    {
                        _diskTimeCounter = new PerformanceCounter("PhysicalDisk", "% Disk Time", "_Total", true);
                        _diskReadCounter = new PerformanceCounter("PhysicalDisk", "Disk Read Bytes/sec", "_Total", true);
                        _diskWriteCounter = new PerformanceCounter("PhysicalDisk", "Disk Write Bytes/sec", "_Total", true);
                    }
                }
                catch (Exception ex) { Log.Info($"Stats: PhysicalDisk counters unavailable ({ex.Message})"); }
            }

            if (_diskTimeCounter != null)
            {
                try
                {
                    result["available"] = true;
                    // % Disk Time can exceed 100 on a machine with several physical disks under the one
                    // "_Total" instance; clamp so the phone's gauge never shows something nonsensical.
                    result["percent"] = Math.Round(Math.Clamp(_diskTimeCounter.NextValue(), 0, 100), 1);
                    result["readBytesPerSec"] = (long)(_diskReadCounter?.NextValue() ?? 0);
                    result["writeBytesPerSec"] = (long)(_diskWriteCounter?.NextValue() ?? 0);
                }
                catch (Exception ex) { Log.Info($"Stats: disk sample failed ({ex.Message})"); }
            }

            var drives = (JsonArray)result["drives"]!;
            foreach (var d in DriveInfo.GetDrives())
            {
                try
                {
                    if (!d.IsReady || d.DriveType != DriveType.Fixed) continue;
                    drives.Add(new JsonObject
                    {
                        ["name"] = d.Name,
                        ["totalGb"] = Math.Round(d.TotalSize / 1024.0 / 1024 / 1024, 1),
                        ["freeGb"] = Math.Round(d.AvailableFreeSpace / 1024.0 / 1024 / 1024, 1)
                    });
                }
                catch { /* removable/offline drives can throw on access; skip them */ }
            }
        }
        catch (Exception ex)
        {
            Log.Info($"Stats: disk snapshot failed ({ex.Message})");
        }
        return result;
    }

    private static IEnumerable<JsonObject> TopProcesses(int count)
    {
        var list = new List<(string Name, int Pid, long MemMb)>();
        foreach (var p in Process.GetProcesses())
        {
            try { list.Add((p.ProcessName + ".exe", p.Id, p.WorkingSet64 / (1024 * 1024))); }
            catch { /* process exited or access denied */ }
            finally { p.Dispose(); }
        }
        return list.OrderByDescending(x => x.MemMb).Take(count)
            .Select(x => new JsonObject { ["name"] = x.Name, ["pid"] = x.Pid, ["memMb"] = x.MemMb });
    }

    private static long UsedRamMb()
    {
        var m = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        return GlobalMemoryStatusEx(ref m) ? (long)((m.ullTotalPhys - m.ullAvailPhys) / (1024 * 1024)) : 0;
    }

    private static long TotalRamMb()
    {
        var m = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        return GlobalMemoryStatusEx(ref m) ? (long)(m.ullTotalPhys / (1024 * 1024)) : 0;
    }

    private static void ReadTimes(out ulong idle, out ulong total)
    {
        GetSystemTimes(out var i, out var k, out var u);
        idle = ToUlong(i);
        total = ToUlong(k) + ToUlong(u); // kernel time already includes idle time
    }

    private static ulong ToUlong(FILETIME f) => ((ulong)f.dwHighDateTime << 32) | f.dwLowDateTime;

    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME { public uint dwLowDateTime; public uint dwHighDateTime; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength, dwMemoryLoad;
        public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out FILETIME idle, out FILETIME kernel, out FILETIME user);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX buffer);
}
