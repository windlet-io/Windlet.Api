using System.Security.Claims;
using Windlet.Contracts;

namespace Windlet.Services;

/// <summary>The credential kinds the doors stamp as the <c>AuthType</c> claim.</summary>
public static class AuthTypes
{
    public const string ApiKey = "ApiKey";
    public const string NodeKey = "NodeKey";
    public const string PlatformApiKey = "PlatformApiKey";
    public const string BestToken = "BestToken";
    public const string Session = "Session";
    /// <summary>An administrator's own Hanko session on the admin route (a person of the administrators' own project).</summary>
    public const string AdminSession = "AdminSession";
    /// <summary>An administrator's agent's key, issued by the admin device flow, on the admin route.</summary>
    public const string AdminKey = "AdminKey";
}

/// <summary>
/// Who sent a command, read off the credential the door authenticated: a session is the person on a page, an account key or
/// a BEST token is the person's agent, a node key is the node, an admin session or admin key is the administrator. The platform credential names nobody itself: it may name the
/// sender of the flow it carries in <see cref="CommandSender.OnBehalfOfHeader"/>, and only it.
/// </summary>
public static class CommandSenders
{
    /// <summary>The claims an account key's door adds: which of the account's agent keys it is, by its id and its label (Windlet.Ui#184).</summary>
    public const string KeyIdClaim = "KeyId";
    public const string KeyLabelClaim = "KeyLabel";

    public static CommandSender? From(ClaimsPrincipal? user, string? onBehalfOf = null)
    {
        if (user?.Identity?.IsAuthenticated != true) return null;
        var tenant = user.FindFirst("TenantId")?.Value;
        return user.FindFirst("AuthType")?.Value switch
        {
            AuthTypes.PlatformApiKey => CommandSender.Parse(onBehalfOf) ?? CommandSender.OfSystem("platform"),
            AuthTypes.NodeKey => user.FindFirst("Node")?.Value is { Length: > 0 } node ? new CommandSender($"{tenant}/{node}", CommandSender.Node) : null,
            AuthTypes.ApiKey or AuthTypes.BestToken => tenant is { Length: > 0 }
                ? new CommandSender(tenant, CommandSender.Agent, user.FindFirst(KeyIdClaim)?.Value, user.FindFirst(KeyIdClaim) is null ? null : user.FindFirst(KeyLabelClaim)?.Value ?? "")
                : null,
            AuthTypes.Session => tenant is { Length: > 0 } ? new CommandSender(tenant, CommandSender.Person) : null,
            AuthTypes.AdminSession or AuthTypes.AdminKey => user.FindFirst("AdminId")?.Value is { Length: > 0 } admin ? new CommandSender(admin, CommandSender.Admin) : null,
            _ => null
        };
    }

    /// <summary>The account the credential belongs to, or null for the platform's.</summary>
    public static string? AccountOf(ClaimsPrincipal? user) => user?.FindFirst("TenantId")?.Value is { Length: > 0 } t ? t : null;
}
