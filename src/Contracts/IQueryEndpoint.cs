using System.Text.Json.Serialization;

namespace Contracts;

/// <summary>
/// Single injectable entry point for all BEST read queries — the GET analogue of ICloudEventsHandler.
///
/// Three interactions mirror the BEST queries pattern:
///   GET /queries                    → GetCatalogue  (discovery)
///   GET /queries/{schema}/{version} → GetSchema     (parameter contract)
///   GET /queries/{schema}           → ExecuteAsync  (actual data)
/// </summary>
public interface IQueryEndpoint
{
    IReadOnlyList<QueryCatalogueEntry> GetCatalogue(string tenantId, string baseUrl);
    string? GetSchema(string schema, string version);
    Task<QueryResult> ExecuteAsync(string tenantId, string schema, IReadOnlyDictionary<string, string?> parameters);

    /// <summary>
    /// The same three, read AS a lane (<see cref="QueryLanes"/>, 2026-10-11, Synion.Docs#93): a query registered for a lane the
    /// caller is not on is absent from the catalogue, has no schema and does not execute — indistinguishable from a query that
    /// does not exist. The three above read as the tenant lane, which every tenant-scoped query opens to.
    /// </summary>
    IReadOnlyList<QueryCatalogueEntry> GetCatalogue(string tenantId, string baseUrl, string lane);
    string? GetSchema(string schema, string version, string lane);
    Task<QueryResult> ExecuteAsync(string tenantId, string schema, IReadOnlyDictionary<string, string?> parameters, string lane);
}

/// <summary>
/// Who may read a query: the lane a credential opens. <c>tenant</c> queries open to everyone who reached the catalogue;
/// <c>admin</c> queries to an administrator's session and to the platform credential; <c>platform</c> queries to the platform
/// credential alone (the process managers' work lists). A query says which it is when it is registered; on the platform catalogue
/// one that says nothing is <c>platform</c>, fail closed.
/// </summary>
public static class QueryLanes
{
    public const string Tenant = "tenant";
    public const string Admin = "admin";
    public const string Platform = "platform";

    /// <summary>True when a query registered for <paramref name="scope"/> opens to a caller on <paramref name="lane"/>.</summary>
    public static bool Opens(string scope, string lane) => scope switch
    {
        Tenant => true,
        Admin => lane is Admin or Platform,
        Platform => lane is Platform,
        _ => false
    };
}

/// <summary>Marker for the platform-level (cross-tenant) query endpoint, registered and injected
/// separately from the tenant-scoped <see cref="IQueryEndpoint"/>.</summary>
public interface IPlatformQueryEndpoint : IQueryEndpoint { }

/// <summary>Wire format for a single entry in the query catalogue.</summary>
public record QueryCatalogueEntry(
    [property: JsonPropertyName("schema")]      string Schema,
    [property: JsonPropertyName("version")]     string Version,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("dataschema")]  string DataSchema);

/// <summary>
/// The result of a query execution.
/// IsNotFound=true → 404; IsError=true → 400; otherwise 200 with Data.
/// </summary>
public record QueryResult(
    bool IsNotFound = false,
    bool IsError = false,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    object? Data = null)
{
    public static QueryResult Ok(object data)                    => new(Data: data);
    public static QueryResult NotFound(string schema)            => new(IsNotFound: true, ErrorCode: "QUERY_NOT_FOUND",  ErrorMessage: $"Query '{schema}' is not supported. List the available queries via the query catalogue (GET /queries) instead of guessing schema names.");
    public static QueryResult SchemaNotFound(string s, string v) => new(IsNotFound: true, ErrorCode: "SCHEMA_NOT_FOUND", ErrorMessage: $"No query schema found for '{s}/{v}'");
    public static QueryResult Error(string code, string message) => new(IsError: true,    ErrorCode: code,               ErrorMessage: message);
    public static QueryResult Missing(string code, string message) => new(IsNotFound: true, ErrorCode: code,             ErrorMessage: message);
}
