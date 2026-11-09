using System.Text.Json;

namespace Windlet.Contracts;

public interface IResourceLocator
{
    bool Exists(string path);
    string ReadAllText(string path);
    IEnumerable<string> ListFiles(string dirPath, string pattern);
}

public interface IResourceElements
{
    Tuple<string, string> GetResourceElements(string uri);
}

public interface ISchemaProvider
{
    string GetSchema(string schema, string version);
    IEnumerable<SchemaInfo> GetAvailableSchemas();
}

public sealed record PayloadValidationResult(bool IsValid, string ErrorMessages);

public interface IPayloadValidator
{
    PayloadValidationResult Validate(string schemaUri, object value);
}

/// <summary>The scopes a schema declares in <c>x-scope</c>: who may send the command.</summary>
public static class CommandScopes
{
    /// <summary>The anonymous surface: nothing of an account.</summary>
    public const string Public = "public";
    /// <summary>An account's own: its key, its person's session.</summary>
    public const string Tenant = "tenant";
    /// <summary>A node's: the key its operator minted with register-node.</summary>
    public const string Node = "node";
    /// <summary>An administrator's lane.</summary>
    public const string Admin = "admin";
    /// <summary>An account's own and the administrator's lane: the node commands a team sends on its own account and an administrator on the fleet.</summary>
    public const string TenantOrAdmin = "tenant-or-admin";
    /// <summary>The platform's own credential, and nothing else.</summary>
    public const string Platform = "platform";
}

/// <summary>Who among an account's credentials may send a tenant command, from <c>x-sender</c>: <c>person</c> keeps it to the signed-in person.</summary>
public static class SchemaSenders
{
    public const string Person = "person";
}

/// <summary>
/// What the catalogue knows of one command schema, read off its newest file: the <c>x-*</c> facts (its scope, who may send it)
/// and the BEST <c>impact</c> annotation. An unreadable or unclassified file is platform-only: fail closed.
/// </summary>
public sealed record SchemaInfo(string Name, IReadOnlyList<string> Versions, string? Description, string? Title, string? Source, string? Scope, JsonElement? Impact, string? Sender, string? Workspace = null, string? Permission = null)
{
    public bool IsPublic => string.Equals(Scope, CommandScopes.Public, StringComparison.OrdinalIgnoreCase);
    public bool IsTenantScoped => string.Equals(Scope, CommandScopes.Tenant, StringComparison.OrdinalIgnoreCase) || string.Equals(Scope, CommandScopes.TenantOrAdmin, StringComparison.OrdinalIgnoreCase);
    public bool IsNodeScoped => string.Equals(Scope, CommandScopes.Node, StringComparison.OrdinalIgnoreCase);
    public bool IsAdminScoped => string.Equals(Scope, CommandScopes.Admin, StringComparison.OrdinalIgnoreCase) || string.Equals(Scope, CommandScopes.TenantOrAdmin, StringComparison.OrdinalIgnoreCase);
    public bool IsPlatformOnly => !IsPublic && !IsTenantScoped && !IsNodeScoped && !IsAdminScoped;
    /// <summary>Only the signed-in person sends it, never a key: approving an agent, minting a key, registering a node.</summary>
    public bool IsPersonOnly => string.Equals(Sender, SchemaSenders.Person, StringComparison.OrdinalIgnoreCase);
}
