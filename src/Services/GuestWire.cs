using System.Text.Json;
using System.Text.Json.Nodes;

namespace Services;

/// <summary>
/// What a guest of a shared project is NOT served (2026-09-15). The guest surface answers with the SAME queries the owner
/// and the agent read — one implementation behind every caller — and trims the answer here, recursively, so a field
/// added to a wire later is served to guests only when someone decides it should be. Dropped: <c>pageUrl</c> (the owner's
/// page needs their sign-in), <c>uploadUrl</c> / <c>uploadUrlExpiresAt</c> (a pending upload's capability), <c>sourceUrl</c>
/// (an import URL may carry a token), <c>intent</c> (the director's brief to the agent, not the video), and the
/// publication's <c>externalUrl</c> / <c>externalId</c> (where the owner put it is the owner's business). Kept on purpose:
/// the brand kit — the PRODUCT's public identity, in every video anyway — and the signed downloadUrl / captionsUrl of
/// ready assets, the same 15-minute capability the owner receives.
/// </summary>
public static class GuestWire
{
    public static readonly string[] Dropped = ["pageUrl", "uploadUrl", "uploadUrlExpiresAt", "uploadUrlExpired", "sourceUrl", "intent", "externalUrl", "externalId", "handling"];

    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, DictionaryKeyPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>The wire object as JSON with every dropped field removed at any depth (objects inside arrays included).</summary>
    public static JsonNode? Trim(object? data)
    {
        var node = JsonSerializer.SerializeToNode(data, Options);
        Strip(node);
        return node;
    }

    private static void Strip(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject o:
                foreach (var key in Dropped) o.Remove(key);
                foreach (var child in o.Select(kv => kv.Value).ToArray()) Strip(child);
                break;
            case JsonArray a:
                foreach (var child in a) Strip(child);
                break;
        }
    }
}
