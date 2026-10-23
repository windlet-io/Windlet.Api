using System.Text.Json;

namespace Contracts.Model;

public class Schema
{
    public string PathRoot { get; set; } = "Schemas";
    public string File { get; set; } = "schema.json";
    public string References { get; set; } = "refs";
}

public class PayloadValidationResult
{
    public bool IsValid { get; }
    public IList<string> ErrorMessages { get; private set; } = [];

    public PayloadValidationResult(bool isValid) => IsValid = isValid;

    public PayloadValidationResult(bool isValid, string errorMessage)
    {
        IsValid = isValid;
        ErrorMessages = [errorMessage];
    }

    public PayloadValidationResult(bool isValid, IList<string> errorMessages)
    {
        IsValid = isValid;
        ErrorMessages = errorMessages;
    }
}

/// <summary>
/// What the catalogue knows about one command schema: its versions and the `x-*` routing and
/// scoping facts read from the schema file, plus the agent-facing description and the BEST 0.9.6
/// `impact` annotation.
/// </summary>
public record SchemaInfo(
    string Name,
    IEnumerable<string> Versions,
    string? Description = null,
    string? Title = null,
    string? Source = null,
    string? Scope = null,
    JsonElement? Impact = null,
    // Where the command may be sent (x-workspace, Synion.Docs#94): null = the caller's own account and any workspace they are in;
    // personal | workspace | owner | workspace-owner otherwise (Services.WorkspaceGate says each in words).
    string? Workspace = null)
{
    /// <summary>
    /// True when this command may only be sent by the trusted platform credential. Fail closed:
    /// a schema that does not declare <c>x-scope: tenant</c> is platform-only, so a new command
    /// is never reachable by a tenant key until someone classifies it deliberately.
    /// </summary>
    public bool IsPlatformOnly => !IsTenantScoped && !IsPublic;

    public bool IsTenantScoped => string.Equals(Scope, "tenant", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True for the commands an ADMINISTRATOR may send on the admin lane (Synion.Docs#93): their own session or admin key,
    /// on the platform tenant's route. Platform-only to a tenant credential (fail closed, as above); the platform credential
    /// sends them too.
    /// </summary>
    public bool IsAdminScoped => string.Equals(Scope, "admin", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True for the onboarding commands: sendable WITHOUT a credential, and ONLY on the anonymous
    /// public tenant's surface — they belong to no tenant. Refused on every tenant route.
    /// </summary>
    public bool IsPublic => string.Equals(Scope, "public", StringComparison.OrdinalIgnoreCase);
}
