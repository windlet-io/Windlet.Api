using System.Text.Json;
using System.Text.Json.Nodes;
using Json.Schema;
using Windlet.Contracts;

namespace Windlet.Services;

/// <summary>A registered query: identity, JSON Schema document (parameters + response), executor, and the lane it opens to.</summary>
public sealed record QueryRegistration(
    string Schema,
    string Version,
    string Description,
    string ParametersSchema,
    Func<string, IReadOnlyDictionary<string, string?>, Task<QueryResult>> Execute,
    string Scope = QueryLanes.Tenant);

/// <summary>
/// Concrete <see cref="IQueryEndpoint"/>. Adding a query = one Register call at startup; the controller never changes. The
/// parameters a caller sends are held to the schema the query declares (BEST: a query's parameters schema is enforced): a
/// parameter the schema does not name, or a value outside its bounds, is a 400 that names it, never a silent default or clamp.
/// </summary>
public class QueryEndpoint : IQueryEndpoint
{
    /// <summary>The caller's identity, set by the door that authenticated it and never by the caller (each door removes a caller's own first).</summary>
    public const string CallerParameter = "$caller";
    /// <summary>The node the door authenticated, when the caller is one.</summary>
    public const string NodeParameter = "$node";
    /// <summary>The administrator the door authenticated (the admin lane), when the caller is one.</summary>
    public const string AdminParameter = "$admin";
    /// <summary>The order token the gateway's caller sent, which the door reads from its header so it is never part of an address.</summary>
    public const string OrderTokenParameter = "$order_token";
    public const string OrderTokenHeader = "X-Order-Token";

    private readonly Dictionary<string, QueryRegistration> _registrations = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (JsonSchema Schema, JsonObject? Properties)?> _parameterSchemas = new(StringComparer.OrdinalIgnoreCase);

    public void Register(QueryRegistration registration)
    {
        _registrations[$"{registration.Schema}/{registration.Version}"] = registration;
        _parameterSchemas[$"{registration.Schema}/{registration.Version}"] = ParametersOf(registration.ParametersSchema);
    }

    public IReadOnlyList<QueryCatalogueEntry> GetCatalogue(string tenantId, string baseUrl, string lane) =>
        _registrations.Values
            .Where(r => QueryLanes.Opens(r.Scope, lane))
            .Select(r => new QueryCatalogueEntry(r.Schema, r.Version, r.Description, $"{baseUrl}/{r.Schema}/{r.Version}"))
            .ToList();

    public string? GetSchema(string schema, string version, string lane) =>
        _registrations.TryGetValue($"{schema}/{version}", out var reg) && QueryLanes.Opens(reg.Scope, lane) ? reg.ParametersSchema : null;

    public Task<QueryResult> ExecuteAsync(string tenantId, string schema, IReadOnlyDictionary<string, string?> parameters, string lane)
    {
        var match = _registrations.Values
            .Where(r => string.Equals(r.Schema, schema, StringComparison.OrdinalIgnoreCase) && QueryLanes.Opens(r.Scope, lane))
            .OrderByDescending(r => r.Version)
            .FirstOrDefault();
        if (match is null) return Task.FromResult(QueryResult.NotFound(schema));
        if (Refusal(match, parameters) is { } refused) return Task.FromResult(refused);
        return match.Execute(tenantId, parameters);
    }

    /// <summary>The declared parameters schema, with its properties for the coercion of query-string text.</summary>
    private static (JsonSchema Schema, JsonObject? Properties)? ParametersOf(string document)
    {
        try
        {
            if (JsonNode.Parse(document) is not JsonObject doc || doc["parameters"] is not JsonObject parameters) return null;
            return (JsonSchema.FromText(parameters.ToJsonString()), parameters["properties"] as JsonObject);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Why the parameters do not fit the query's schema, or null. The door's own parameters ($caller, $node) are not the caller's.</summary>
    private QueryResult? Refusal(QueryRegistration registration, IReadOnlyDictionary<string, string?> parameters)
    {
        if (!_parameterSchemas.TryGetValue($"{registration.Schema}/{registration.Version}", out var declared) || declared is null) return null;
        var (schema, properties) = declared.Value;
        var instance = new JsonObject();
        foreach (var (key, value) in parameters)
        {
            if (key.StartsWith('$')) continue;
            instance[key] = Coerce(properties?[key] as JsonObject, value);
        }
        var result = schema.Evaluate(JsonDocument.Parse(instance.ToJsonString()).RootElement, new EvaluationOptions { OutputFormat = OutputFormat.List });
        if (result.IsValid) return null;
        var reasons = (result.Details ?? [])
            .Where(d => !d.IsValid && d.Errors is { Count: > 0 })
            .SelectMany(d => d.Errors!.Select(e => $"{(d.InstanceLocation.ToString() is { Length: > 1 } at ? at.TrimStart('/') + ": " : "")}{e.Value}"))
            .Distinct()
            .ToList();
        return QueryResult.Error("INVALID_PARAMETER",
            (reasons.Count > 0 ? string.Join("; ", reasons) : "the parameters do not fit the query's schema") +
            $". GET /queries/{registration.Schema}/{registration.Version} declares what the query takes.");
    }

    /// <summary>Query-string text as the declared type: an integer, a number or a boolean where the schema says so; text otherwise, and text when it does not read as the type, so the schema names it.</summary>
    private static JsonNode? Coerce(JsonObject? property, string? value)
    {
        if (value is null) return null;
        var type = property?["type"] is JsonValue t && t.TryGetValue<string>(out var s) ? s : property?["type"] is JsonArray types ? types.Select(x => x?.GetValue<string>()).FirstOrDefault(x => x != "null") : null;
        switch (type)
        {
            case "integer":
                return long.TryParse(value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var l) ? JsonValue.Create(l) : JsonValue.Create(value);
            case "number":
                return double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) ? JsonValue.Create(d) : JsonValue.Create(value);
            case "boolean":
                return bool.TryParse(value, out var b) ? JsonValue.Create(b) : JsonValue.Create(value);
            default:
                return JsonValue.Create(value);
        }
    }
}

public static class QueryParameters
{
    public static string? Get(IReadOnlyDictionary<string, string?> p, string key) =>
        p.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v : null;

    /// <summary>An integer the schema already held to its bounds; the fallback when it was not sent.</summary>
    public static int GetInt(IReadOnlyDictionary<string, string?> p, string key, int fallback) =>
        int.TryParse(Get(p, key), out var i) ? i : fallback;

    /// <summary>A whole number past an int's range, such as a log's seq, that the schema already held to its bounds; the fallback when it was not sent.</summary>
    public static long GetLong(IReadOnlyDictionary<string, string?> p, string key, long fallback) =>
        long.TryParse(Get(p, key), out var l) ? l : fallback;

    /// <summary>An RFC 3339 instant, as UTC; null when absent; false when present and unreadable.</summary>
    public static bool TryGetTime(IReadOnlyDictionary<string, string?> p, string key, out DateTime? value)
    {
        value = null;
        var raw = Get(p, key);
        if (raw is null) return true;
        if (!DateTime.TryParse(raw, null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var t)) return false;
        value = t;
        return true;
    }
}
