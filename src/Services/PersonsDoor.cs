using Contracts.Model;

namespace Services;

/// <summary>
/// What the person's own door takes (2026-10-06, Synion.Docs#73): <c>POST api/synion</c> on the Api host, where the account page's
/// server sends a signed-in person's commands with their session. Only a session authenticates here (an account key needs a
/// tenant in the route, and this one has none), and every such caller is a tenant, so the door takes what a tenant credential may
/// send on BEST and nothing more. A public-scope command, a platform-scope one, or one the catalogue does not hold is refused, as
/// the BEST door refuses it: before this, any signed-in person could send platform commands here for their own account, such as
/// completing a render with any file, posting a reply as support, or touching keys and registrations. What passes is routed by
/// its schema (the type and the source are the schema's, <see cref="BestEnvelopeNormalizer"/>), so a tenant-scope dataschema
/// cannot carry a platform command's type. The one exception is the account command the UI's own server sends for the person on
/// their first visit, onboard-individual, which the door's tenant check already holds to the caller's own user id; onboarding an
/// account that exists does nothing, and Beta is the only licence.
/// </summary>
public static class PersonsDoor
{
    /// <summary>The platform-scope account commands the UI's own server sends here for the person, beyond the tenant-scope ones.</summary>
    public static readonly string[] AccountCommands = ["onboard-individual"];

    /// <summary>Why the door refuses the command, in words for the caller; null when it may pass on to the edge.</summary>
    public static string? Refusal(string? schemaName, IEnumerable<SchemaInfo> catalogue)
    {
        if (string.IsNullOrWhiteSpace(schemaName))
            return "OPERATION_NOT_ALLOWED: a command needs a dataschema from the command catalogue.";
        var info = catalogue.FirstOrDefault(s => string.Equals(s.Name, schemaName, StringComparison.OrdinalIgnoreCase));
        if (info is { IsTenantScoped: true }) return null;
        if (info is not null && AccountCommands.Contains(info.Name, StringComparer.OrdinalIgnoreCase)) return null;
        return info is { IsPublic: true }
            ? $"OPERATION_NOT_ALLOWED: '{schemaName}' is only available on the public onboarding surface (/api/best/tenants/public)."
            : $"OPERATION_NOT_ALLOWED: '{schemaName}' is not a command a person may send.";
    }
}
