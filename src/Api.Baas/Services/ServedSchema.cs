using System.Text.Json;
using System.Text.Json.Nodes;

namespace Api.Baas.Services;

/// <summary>
/// A schema document as a CALLER sees it (BEST 0.9.11). The files carry what this host needs — <c>x-source</c> (the
/// component a command is routed to), <c>x-scope</c> (who may send it) — and none of that is a caller's business: the
/// internal dialect stays behind the edge. What is stamped on instead is what the protocol names: the exact envelope
/// type to send (<c>commandType</c>) and the recipes the operation takes part in (<c>workflows</c>), both injected at
/// serve time so the document and the catalogue entry cannot drift.
/// </summary>
public static class ServedSchema
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    public static string Command(string schemaJson, string schemaName, IReadOnlyDictionary<string, string[]> workflows) =>
        Publish(schemaJson, schemaName, workflows, stampCommandType: true);

    public static string Query(string schemaJson, string schemaName, IReadOnlyDictionary<string, string[]> workflows) =>
        Publish(schemaJson, schemaName, workflows, stampCommandType: false);

    private static string Publish(string schemaJson, string schemaName, IReadOnlyDictionary<string, string[]> workflows, bool stampCommandType)
    {
        if (JsonNode.Parse(schemaJson) is not JsonObject doc) return schemaJson;

        foreach (var key in doc.Select(p => p.Key).Where(k => k.StartsWith("x-", StringComparison.OrdinalIgnoreCase)).ToList())
            doc.Remove(key);

        if (stampCommandType && CommandType(doc["title"]?.GetValue<string>(), schemaName) is { } type)
            doc["commandType"] = type;
        if (workflows.TryGetValue(schemaName, out var ids))
            doc["workflows"] = new JsonArray(ids.Select(w => (JsonNode)w).ToArray());

        return doc.ToJsonString(Indented);
    }

    /// <summary>
    /// The envelope type of a command: the schema file's <c>title</c>, which is what the edge routes by. A file with no
    /// title falls back to the PascalCase form of its name — the guess a consumer would otherwise have to make.
    /// </summary>
    public static string? CommandType(string? title, string schemaName)
    {
        if (!string.IsNullOrWhiteSpace(title) && title.All(char.IsLetterOrDigit) && char.IsUpper(title[0])) return title;
        var pascal = string.Concat(schemaName.Split('-', StringSplitOptions.RemoveEmptyEntries).Select(w => char.ToUpperInvariant(w[0]) + w[1..]));
        return pascal.Length > 0 ? pascal : null;
    }
}
