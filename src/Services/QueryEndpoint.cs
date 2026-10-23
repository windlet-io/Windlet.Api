using Contracts;

namespace Services;

/// <summary>
/// A registered query: identity, JSON Schema document (parameters + response), executor, and the lane it opens to
/// (<see cref="QueryLanes"/>; null = the endpoint's own default: tenant on the tenant catalogue, platform on the platform's).
/// </summary>
public record QueryRegistration(
    string Schema,
    string Version,
    string Description,
    string ParametersSchema,
    Func<string, IReadOnlyDictionary<string, string?>, Task<QueryResult>> Execute,
    string? Scope = null);

/// <summary>
/// Concrete <see cref="IQueryEndpoint"/>. Call <see cref="Register"/> at startup for each query.
/// Adding a query never touches BestController.
/// </summary>
public class QueryEndpoint : IQueryEndpoint
{
    /// <summary>The person the credential belongs to, set by the door that authenticated it and never by the caller (each door
    /// removes a caller's own first): a query that marks the caller's own rows reads it (Synion.Docs#99, list-presence).</summary>
    public const string CallerParameter = "$caller";

    private readonly Dictionary<string, QueryRegistration> _registrations = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The lane a registration that names none is for: the tenant's, here; the platform's on the platform catalogue.</summary>
    protected virtual string DefaultScope => QueryLanes.Tenant;

    /// <summary>
    /// The lane a read that names none is made as: whoever holds the endpoint object itself reads it whole (the tenant catalogue
    /// as the tenant, the platform catalogue as the platform); the HTTP gate always says which lane its caller is on.
    /// </summary>
    protected virtual string DefaultLane => QueryLanes.Tenant;

    public void Register(QueryRegistration registration) =>
        _registrations[$"{registration.Schema}/{registration.Version}"] = registration;

    public IReadOnlyList<QueryCatalogueEntry> GetCatalogue(string tenantId, string baseUrl) => GetCatalogue(tenantId, baseUrl, DefaultLane);

    public string? GetSchema(string schema, string version) => GetSchema(schema, version, DefaultLane);

    public Task<QueryResult> ExecuteAsync(string tenantId, string schema, IReadOnlyDictionary<string, string?> parameters) =>
        ExecuteAsync(tenantId, schema, parameters, DefaultLane);

    public IReadOnlyList<QueryCatalogueEntry> GetCatalogue(string tenantId, string baseUrl, string lane) =>
        _registrations.Values
            .Where(r => Opens(r, lane))
            .Select(r => new QueryCatalogueEntry(r.Schema, r.Version, r.Description, $"{baseUrl}/{r.Schema}/{r.Version}"))
            .ToList();

    public string? GetSchema(string schema, string version, string lane) =>
        _registrations.TryGetValue($"{schema}/{version}", out var reg) && Opens(reg, lane) ? reg.ParametersSchema : null;

    public Task<QueryResult> ExecuteAsync(string tenantId, string schema, IReadOnlyDictionary<string, string?> parameters, string lane)
    {
        var match = _registrations.Values
            .Where(r => string.Equals(r.Schema, schema, StringComparison.OrdinalIgnoreCase) && Opens(r, lane))
            .OrderByDescending(r => r.Version)
            .FirstOrDefault();
        return match is null ? Task.FromResult(QueryResult.NotFound(schema)) : match.Execute(tenantId, parameters);
    }

    private bool Opens(QueryRegistration registration, string lane) => QueryLanes.Opens(registration.Scope ?? DefaultScope, lane);
}

/// <summary>The platform tenant's catalogue: a query that names no lane is the platform credential's alone, fail closed.</summary>
public class PlatformQueryEndpoint : QueryEndpoint, IPlatformQueryEndpoint
{
    protected override string DefaultScope => QueryLanes.Platform;
    protected override string DefaultLane => QueryLanes.Platform;
}

internal static class QueryParameters
{
    public static string? Get(IReadOnlyDictionary<string, string?> p, string key) =>
        p.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v : null;

    public static int GetInt(IReadOnlyDictionary<string, string?> p, string key, int fallback, int min, int max) =>
        int.TryParse(Get(p, key), out var i) ? Math.Clamp(i, min, max) : fallback;
}
