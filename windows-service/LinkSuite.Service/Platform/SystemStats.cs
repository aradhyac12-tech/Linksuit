using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace LinkSuite.Service.Platform;

internal static class SystemStats
{
    private static readonly object Gate = new();
    private static ulong _prevIdle, _prevTotal;

    public static async Task<JsonObject> SnapshotAsync()
    {
        var cpu = await Task.Run(SampleCpu);
        var processes = new JsonArray();
        foreach (var p in TopProcesses(5))
            processes.Add(p);

        return new JsonObject
        {
            ["cpuPercent"] = Math.Round(cpu, 1),
            ["totalRamMb"] = TotalRamMb(),
            ["usedRamMb"] = UsedRamMb(),
            ["topProcesses"] = processes
        };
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
