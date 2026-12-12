using System.Management;
using LinkSuite.Service.Core;

namespace LinkSuite.Service.Plugins;

/// <summary>
/// Controls the built-in display's brightness via the WMI
/// root\wmi WmiMonitorBrightness(Methods) classes. This only works for a
/// laptop's internal panel (or a monitor whose driver exposes WMI
/// brightness, which is rare) - an external desktop monitor needs DDC/CI
/// over its video cable, which Windows does not expose through WMI at all,
/// so brightness.set on a desktop with only external monitors will
/// correctly report that there's nothing it can control rather than
/// silently doing nothing.
/// </summary>
public class BrightnessPlugin : IPlugin
{
    public string Type => "brightness";

    public async Task HandleAsync(Envelope envelope, IPeerConnection connection, CancellationToken ct)
    {
        switch (envelope.Type)
        {
            case "brightness.get":
            {
                var (ok, level, error) = GetBrightness();
                await connection.SendAsync(new Envelope("brightness.result", envelope.Id, Now(),
                    new { ok, level, error }), ct);
                break;
            }
            case "brightness.set":
            {
                var level = ((System.Text.Json.JsonElement)envelope.Payload!).GetProperty("level").GetInt32();
                level = Math.Clamp(level, 0, 100);
                var (ok, error) = SetBrightness(level);
                await connection.SendAsync(new Envelope("brightness.result", envelope.Id, Now(),
                    new { ok, level, error }), ct);
                break;
            }
        }
    }

    private static (bool ok, int level, string? error) GetBrightness()
    {
        try
        {
            using var scope = new ManagementScope(@"root\wmi");
            using var searcher = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT * FROM WmiMonitorBrightness"));
            foreach (ManagementObject obj in searcher.Get())
            {
                return (true, Convert.ToInt32(obj["CurrentBrightness"]), null);
            }
            return (false, 0, "No WMI-controllable display found (common on desktops with only external monitors)");
        }
        catch (Exception ex)
        {
            return (false, 0, ex.Message);
        }
    }

    private static (bool ok, string? error) SetBrightness(int level)
    {
        try
        {
            using var scope = new ManagementScope(@"root\wmi");
            using var searcher = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT * FROM WmiMonitorBrightnessMethods"));
            var any = false;
            foreach (ManagementObject obj in searcher.Get())
            {
                obj.InvokeMethod("WmiSetBrightness", new object[] { uint.MaxValue, (byte)level });
                any = true;
            }
            return any
                ? (true, null)
                : (false, "No WMI-controllable display found (common on desktops with only external monitors)");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}
