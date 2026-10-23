using System.Text.Json;
using System.Text.Json.Nodes;

namespace Windlet.Contracts.Security;

/// <summary>Reads the tenant (and other named fields) out of a command payload, whatever the host deserialised it as.</summary>
public static class CloudEventTenant
{
    public static string? Extract(object? data) => ExtractString(data, "TenantId", "tenantId");

    public static string? ExtractString(object? data, params string[] names)
    {
        var o = AsObject(data);
        if (o is null) return null;
        foreach (var name in names)
            if (o[name] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s)) return s;
        // Case-blind as a last resort: the schemas are PascalCase, a hand-written envelope may not be.
        foreach (var (key, value) in o)
            if (names.Any(n => string.Equals(n, key, StringComparison.OrdinalIgnoreCase)) && value is JsonValue v2 && v2.TryGetValue<string>(out var s2) && !string.IsNullOrWhiteSpace(s2))
                return s2;
        return null;
    }

    public static JsonObject? AsObject(object? data) => data switch
    {
        JsonObject o => o,
        string s => Safe(() => JsonNode.Parse(s) as JsonObject),
        null => null,
        JsonElement e when e.ValueKind == JsonValueKind.Object => JsonNode.Parse(e.GetRawText()) as JsonObject,
        _ => Safe(() => JsonNode.Parse(JsonSerializer.Serialize(data)) as JsonObject)
    };

    private static JsonObject? Safe(Func<JsonObject?> read)
    {
        try { return read(); } catch (JsonException) { return null; }
    }
}
