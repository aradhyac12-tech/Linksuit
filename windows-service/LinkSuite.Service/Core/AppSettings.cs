using System.Text.Json;

namespace LinkSuite.Service.Core;

internal sealed class AppSettings
{
    /// <summary>Shown on the phone as "Paired with ...". Set once, never changes.</summary>
    public string DeviceId { get; set; } = "";

    /// <summary>Register with Windows so the service starts at every sign-in. On by default.</summary>
    public bool Autostart { get; set; } = true;

    /// <summary>Send text copied on the PC to connected phones.</summary>
    public bool ShareClipboard { get; set; } = true;

    /// <summary>Allow paired phones to run commands via the Terminal feature.</summary>
    public bool AllowTerminal { get; set; } = true;

    /// <summary>Optional TURN relay for remote connections, e.g. ["turn:turn.example.com:3478?transport=udp"].</summary>
    public List<string> TurnUrls { get; set; } = new();
    public string TurnUsername { get; set; } = "";
    public string TurnCredential { get; set; } = "";

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public static AppSettings Load()
    {
        AppSettings? s = null;
        try
        {
            if (File.Exists(AppPaths.SettingsFile))
                s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(AppPaths.SettingsFile));
        }
        catch (Exception ex)
        {
            Log.Warn($"settings.json unreadable, using defaults: {ex.Message}");
        }

        s ??= new AppSettings();
        if (string.IsNullOrWhiteSpace(s.DeviceId))
        {
            s.DeviceId = Environment.MachineName;
            s.Save();
        }
        return s;
    }

    public void Save()
    {
        try
        {
            var tmp = AppPaths.SettingsFile + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, Options));
            File.Move(tmp, AppPaths.SettingsFile, overwrite: true);
        }
        catch (Exception ex)
        {
            Log.Error($"Could not save settings: {ex.Message}");
        }
    }
}
