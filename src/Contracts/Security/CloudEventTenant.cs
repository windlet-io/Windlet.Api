using System.Text.Json;
using System.Text.Json.Nodes;

namespace Contracts.Security;

/// <summary>
/// Extracts the customer tenant identifier from a CloudEvent payload so command endpoints can
/// verify a command targets the authenticated caller's own tenant (not another tenant's).
///
/// Looks for <c>TenantId</c>, then <c>UserId</c> (the account commands key the owner by user id).
/// Returns <c>null</c> when the payload carries no tenant field, and callers treat <c>null</c> as
/// "nothing to enforce".
/// </summary>
public static class CloudEventTenant
{
    private static readonly string[] TenantKeys = ["TenantId", "tenantId", "UserId", "userId"];

    /// <summary>The CloudEvent <c>Data</c> may arrive as a JsonObject, a JSON string, or a POCO.</summary>
    public static string? Extract(object? data) => ExtractString(data, TenantKeys);

    /// <summary>
    /// First present, non-blank string among <paramref name="keys"/> in the payload — the same
    /// tolerant read Extract uses for the tenant, generalized for other guard fields.
    /// Null when the payload carries none of them.
    /// </summary>
    public static string? ExtractString(object? data, params string[] keys)
    {
        var obj = Normalize(data);
        if (obj is null) return null;

        foreach (var key in keys)
        {
            if (obj.TryGetPropertyValue(key, out var node) && node is JsonValue value)
            {
                var s = value.ToString();
                if (!string.IsNullOrWhiteSpace(s)) return s;
            }
        }
        return null;
    }

    private static JsonObject? Normalize(object? data) => data switch
    {
        null => null,
        JsonObject obj => obj,
        string str => SafeParse(str),
        _ => SafeParse(JsonSerializer.Serialize(data))
    };

    private static JsonObject? SafeParse(string json)
    {
        try { return JsonNode.Parse(json) as JsonObject; }
        catch { return null; }
    }
}
