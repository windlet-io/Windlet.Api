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

/// <summary>Concrete <see cref="IQueryEndpoint"/>. Adding a query = one Register call at startup; the controller never changes.</summary>
public class QueryEndpoint : IQueryEndpoint
{
    /// <summary>The caller's identity, set by the door that authenticated it and never by the caller (each door removes a caller's own first).</summary>
    public const string CallerParameter = "$caller";
    /// <summary>The node the door authenticated, when the caller is one.</summary>
    public const string NodeParameter = "$node";

    private readonly Dictionary<string, QueryRegistration> _registrations = new(StringComparer.OrdinalIgnoreCase);

    public void Register(QueryRegistration registration) =>
        _registrations[$"{registration.Schema}/{registration.Version}"] = registration;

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
        return match is null ? Task.FromResult(QueryResult.NotFound(schema)) : match.Execute(tenantId, parameters);
    }
}

public static class QueryParameters
{
    public static string? Get(IReadOnlyDictionary<string, string?> p, string key) =>
        p.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v : null;

    public static int GetInt(IReadOnlyDictionary<string, string?> p, string key, int fallback, int min, int max) =>
        int.TryParse(Get(p, key), out var i) ? Math.Clamp(i, min, max) : fallback;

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
