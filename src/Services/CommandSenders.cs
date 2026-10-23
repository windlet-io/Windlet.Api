using System.Security.Claims;
using Contracts;

namespace Services;

/// <summary>
/// Who sent a command, read off the credential the two doors authenticated (Synion.Docs#98): a session is the person on a page
/// (the pages and the director), an agent key or a BEST token is the person's agent, an admin session or key is the
/// administrator, a guest token is the visitor of a shared page. The platform credential names nobody itself: it may name the
/// sender of the flow it carries in <see cref="CommandSender.OnBehalfOfHeader"/>, and only it — any other credential's header
/// is ignored. Null when the credential names nobody: the ingestion path then writes the system sender it is given.
/// </summary>
public static class CommandSenders
{
    public static CommandSender? From(ClaimsPrincipal? user, string? onBehalfOf = null)
    {
        if (user?.Identity?.IsAuthenticated != true) return null;
        switch (user.FindFirst("AuthType")?.Value)
        {
            case "PlatformApiKey":
                return CommandSender.Parse(onBehalfOf) ?? CommandSender.OfSystem("platform");
            case "AdminSession":
            case "AdminKey":
                return user.FindFirst("AdminId")?.Value is { Length: > 0 } admin ? new CommandSender(admin, CommandSender.Admin) : null;
            case "ApiKey":
            case "BestToken":
                return WorkspaceAccess.PersonOf(user) is { Length: > 0 } person ? new CommandSender(person, CommandSender.Agent) : null;
            case "GuestToken":
                return user.FindFirst(ClaimTypes.Name)?.Value is { Length: > 0 } share ? new CommandSender($"guest:{share}", CommandSender.Page) : null;
            default:
                return WorkspaceAccess.PersonOf(user) is { Length: > 0 } sub ? new CommandSender(sub, CommandSender.Page) : null;
        }
    }
}
