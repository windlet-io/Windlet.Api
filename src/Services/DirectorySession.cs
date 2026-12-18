using System.Security.Claims;
using Windlet.Contracts.Model;
using Windlet.Contracts.Model.Platform;

namespace Windlet.Services;

/// <summary>The company directories a workspace may be entered through (Windlet.Ui#41).</summary>
public static class DirectoryNames
{
    public const string Microsoft = "microsoft";
    public const string Google = "google";

    public static string Said(string provider) => provider == Google ? "Google" : "Microsoft";
}

/// <summary>
/// What a session Windlet issued for a directory's sign-in says, and the rule it answers: a workspace connected to a directory opens to a
/// person's session only when that directory signed them in. The person's own account, and a workspace with no directory, ask nothing.
/// Agents' keys are not sessions: they open what their person is in until revoked or the person is removed.
/// </summary>
public static class DirectorySession
{
    public const string Issuer = "windlet-directory";
    public const string Audience = "windlet";
    public const string ProviderClaim = "directory_provider";
    public const string DirectoryClaim = "directory_id";

    /// <summary>Whether Windlet issued this session itself: Hanko knows nothing of it.</summary>
    public static bool Is(ClaimsPrincipal? user) => user?.FindFirst("iss")?.Value == Issuer;

    /// <summary>The provider to sign in with, or null when this caller may enter the workspace as they are signed in.</summary>
    public static string? Missing(Account? workspace, ClaimsPrincipal? user)
    {
        if (workspace?.Directory is not { } directory || user?.FindFirst("AuthType")?.Value != AuthTypes.Session) return null;
        return Is(user) && user.FindFirst(ProviderClaim)?.Value == directory.Provider && user.FindFirst(DirectoryClaim)?.Value == directory.Id ? null : directory.Provider;
    }

    public static string Refusal(string provider) =>
        $"This workspace is entered with its company's {DirectoryNames.Said(provider)} account: sign in with {DirectoryNames.Said(provider)} to open it.";
}
