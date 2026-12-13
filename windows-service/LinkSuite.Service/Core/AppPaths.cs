namespace LinkSuite.Service.Core;

internal static class AppPaths
{
    public static readonly string DataDir = Directory.CreateDirectory(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LinkSuite")).FullName;

    public static string CertFile => Path.Combine(DataDir, "server-cert.pfx");
    public static string DevicesFile => Path.Combine(DataDir, "paired-devices.json");
    public static string SettingsFile => Path.Combine(DataDir, "settings.json");
    public static string LogFile => Path.Combine(DataDir, "service.log");

    public static string ReceivedFilesDir => Directory.CreateDirectory(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "LinkSuite")).FullName;
}
