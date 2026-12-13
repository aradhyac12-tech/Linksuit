using System.Text.Json.Nodes;

namespace LinkSuite.Service.Core;

/// <summary>One newline-delimited JSON message: {"type","id","ts","payload"}.</summary>
internal sealed class Envelope
{
    public string Type { get; init; } = "";
    public string Id { get; init; } = "";
    public long Ts { get; init; }
    public JsonObject Payload { get; init; } = new();

    public static Envelope? TryParse(string line)
    {
        try
        {
            if (JsonNode.Parse(line) is not JsonObject o) return null;
            var type = o.GetString("type");
            if (string.IsNullOrEmpty(type)) return null;
            return new Envelope
            {
                Type = type,
                Id = o.GetString("id") ?? "",
                Ts = o.GetLong("ts") ?? 0,
                Payload = o["payload"] as JsonObject ?? new JsonObject()
            };
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    public static string BuildLine(string type, JsonObject? payload, string? id = null)
    {
        var o = new JsonObject
        {
            ["type"] = type,
            ["id"] = id ?? Guid.NewGuid().ToString(),
            ["ts"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            ["payload"] = payload ?? new JsonObject()
        };
        return o.ToJsonString();
    }
}

internal static class JsonExt
{
    public static string? GetString(this JsonObject o, string key) =>
        o.TryGetPropertyValue(key, out var n) && n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    public static long? GetLong(this JsonObject o, string key) =>
        o.TryGetPropertyValue(key, out var n) && n is JsonValue v && v.TryGetValue<long>(out var l) ? l : null;

    public static int? GetInt(this JsonObject o, string key) =>
        o.TryGetPropertyValue(key, out var n) && n is JsonValue v && v.TryGetValue<int>(out var i) ? i : null;

    public static bool? GetBool(this JsonObject o, string key) =>
        o.TryGetPropertyValue(key, out var n) && n is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;
}
