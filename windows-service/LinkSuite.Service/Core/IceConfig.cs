using System.Text.Json.Nodes;

namespace LinkSuite.Service.Core;

/// <summary>
/// ICE servers used for the remote (WebRTC) path: Google STUN always, plus an optional TURN relay for
/// networks where a direct connection is impossible (symmetric NAT, some mobile carriers).
/// TURN comes from settings.json (TurnUrls / TurnUsername / TurnCredential) or the environment variables
/// LINKSUITE_TURN_URLS (comma separated), LINKSUITE_TURN_USER, LINKSUITE_TURN_CREDENTIAL.
/// The PC hands the same list to every paired phone inside auth.ok, so the phone never needs its own config.
/// </summary>
internal static class IceConfig
{
    public const string Stun = "stun:stun.l.google.com:19302";

    public sealed record Server(string Url, string? Username, string? Credential);

    public static List<Server> Servers()
    {
        var list = new List<Server> { new(Stun, null, null) };
        var s = Services.Settings;
        var urls = (Environment.GetEnvironmentVariable("LINKSUITE_TURN_URLS") ?? string.Join(",", s.TurnUrls ?? new()))
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var user = Environment.GetEnvironmentVariable("LINKSUITE_TURN_USER") ?? s.TurnUsername;
        var cred = Environment.GetEnvironmentVariable("LINKSUITE_TURN_CREDENTIAL") ?? s.TurnCredential;
        foreach (var u in urls)
            if (u.StartsWith("turn:", StringComparison.OrdinalIgnoreCase) || u.StartsWith("turns:", StringComparison.OrdinalIgnoreCase))
                list.Add(new Server(u, user, cred));
        return list;
    }

    public static bool HasTurn => Servers().Count > 1;

    /// <summary>[{"url":..., "username":..., "credential":...}, ...] as sent to the phone.</summary>
    public static JsonArray ToJson()
    {
        var arr = new JsonArray();
        foreach (var sv in Servers())
        {
            var o = new JsonObject { ["url"] = sv.Url };
            if (!string.IsNullOrEmpty(sv.Username)) o["username"] = sv.Username;
            if (!string.IsNullOrEmpty(sv.Credential)) o["credential"] = sv.Credential;
            arr.Add(o);
        }
        return arr;
    }
}
