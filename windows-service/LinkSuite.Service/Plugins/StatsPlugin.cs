using System.Diagnostics;
using LinkSuite.Service.Core;

namespace LinkSuite.Service.Plugins;

/// <summary>Task-manager style snapshot: CPU, RAM, top processes.</summary>
public class StatsPlugin : IPlugin
{
    public string Type => "stats";
    private readonly PerformanceCounter _cpuCounter = new("Processor", "% Processor Time", "_Total");

    public async Task HandleAsync(Envelope envelope, IPeerConnection connection, CancellationToken ct)
    {
        if (envelope.Type != "stats.request") return;

        var cpu = _cpuCounter.NextValue();
        var totalRamMb = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (1024 * 1024);
        var processes = Process.GetProcesses()
            .OrderByDescending(p => SafeWorkingSet(p))
            .Take(10)
            .Select(p => new { name = p.ProcessName, pid = p.Id, memMb = SafeWorkingSet(p) / (1024 * 1024) })
            .ToList();

        await connection.SendAsync(new Envelope("stats.snapshot", envelope.Id,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            new { cpuPercent = cpu, totalRamMb, topProcesses = processes }), ct);
    }

    private static long SafeWorkingSet(Process p)
    {
        try { return p.WorkingSet64; } catch { return 0; }
    }
}
