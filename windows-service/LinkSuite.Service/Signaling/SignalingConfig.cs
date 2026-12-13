namespace LinkSuite.Service.Signaling;

/// <summary>
/// Where the remote (off-LAN) rendezvous happens. Uses Supabase Realtime *Broadcast* only: no tables, no
/// schema, nothing stored. The anon key below is a public client key by design (it ships in every
/// Supabase web/mobile app); it grants no access to data, and the messages on the channel are
/// HMAC-signed with a secret that only the paired phone and this PC know.
/// Override with environment variables LINKSUITE_SUPABASE_URL / LINKSUITE_SUPABASE_KEY if needed.
/// </summary>
internal static class SignalingConfig
{
    public static string Url =>
        Environment.GetEnvironmentVariable("LINKSUITE_SUPABASE_URL") ?? "https://ynkztwyucjkkgtjkzuix.supabase.co";

    public static string AnonKey =>
        Environment.GetEnvironmentVariable("LINKSUITE_SUPABASE_KEY") ??
        "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJpc3MiOiJzdXBhYmFzZSIsInJlZiI6Inlua3p0d3l1Y2pra2d0amt6dWl4Iiwicm9sZSI6ImFub24iLCJpYXQiOjE3OTQ0OTgzOTMsImV4cCI6MjExMDA3NDM5M30.JOuz9XKHLPhdf_Mupi7eD4-0AiR_2XZMx3MfXsu05AU";

    public static Uri WebSocketUri =>
        new($"{Url.Replace("https://", "wss://").TrimEnd('/')}/realtime/v1/websocket?apikey={AnonKey}&vsn=1.0.0");
}
