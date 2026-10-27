namespace Windlet.Contracts;

public sealed record QueryCatalogueEntry(
    [property: System.Text.Json.Serialization.JsonPropertyName("schema")] string Schema,
    [property: System.Text.Json.Serialization.JsonPropertyName("version")] string Version,
    [property: System.Text.Json.Serialization.JsonPropertyName("description")] string Description,
    [property: System.Text.Json.Serialization.JsonPropertyName("dataschema")] string DataSchema);

/// <summary>A query's answer: data, or a refusal in a BEST code (<c>IsNotFound</c> answers 404, any other error 400).</summary>
public sealed class QueryResult
{
    public object? Data { get; private init; }
    public string? ErrorCode { get; private init; }
    public string? ErrorMessage { get; private init; }
    public bool IsNotFound { get; private init; }
    public bool IsError => ErrorCode is not null;
    /// <summary>The status a refusal answers with: 400 unless the query says otherwise (404 for a missing thing, 429 for too many tries, 503 when the store could not answer).</summary>
    public int Status { get; private init; } = 400;
    /// <summary>Seconds before the caller may try again, on a 429.</summary>
    public int? RetryAfterSeconds { get; private init; }
    /// <summary>The answer carries a credential: served no-store, kept by no cache.</summary>
    public bool NoStore { get; private init; }

    public static QueryResult Ok(object data) => new() { Data = data };
    public static QueryResult Credential(object data) => new() { Data = data, NoStore = true };
    public static QueryResult Error(string code, string message) => new() { ErrorCode = code, ErrorMessage = message };
    public static QueryResult Missing(string code, string message) => new() { ErrorCode = code, ErrorMessage = message, IsNotFound = true, Status = 404 };
    public static QueryResult Unavailable(string code, string message) => new() { ErrorCode = code, ErrorMessage = message, Status = 503 };
    public static QueryResult TooMany(string code, string message, int retryAfterSeconds) => new() { ErrorCode = code, ErrorMessage = message, Status = 429, RetryAfterSeconds = retryAfterSeconds };
    public static QueryResult NotFound(string schema) => Missing("QUERY_NOT_FOUND", $"No query '{schema}'. GET /queries lists the queries this surface answers.");
}

/// <summary>
/// The lanes a query opens to. A registration names the scope it is for; the door says which lane its caller is on; the
/// platform credential reads every lane, and a public query answers everyone.
/// </summary>
public static class QueryLanes
{
    public const string Public = "public";
    public const string Tenant = "tenant";
    public const string Node = "node";
    public const string Admin = "admin";
    public const string Platform = "platform";

    public static bool Opens(string scope, string lane) =>
        string.Equals(lane, Platform, StringComparison.OrdinalIgnoreCase)
        || string.Equals(scope, Public, StringComparison.OrdinalIgnoreCase)
        || string.Equals(scope, lane, StringComparison.OrdinalIgnoreCase);
}

public interface IQueryEndpoint
{
    IReadOnlyList<QueryCatalogueEntry> GetCatalogue(string tenantId, string baseUrl, string lane);
    string? GetSchema(string schema, string version, string lane);
    Task<QueryResult> ExecuteAsync(string tenantId, string schema, IReadOnlyDictionary<string, string?> parameters, string lane);
}
