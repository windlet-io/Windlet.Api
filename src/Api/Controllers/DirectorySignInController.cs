using System.Text.Json.Nodes;
using CloudEventData;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.IdentityModel.Tokens;
using Windlet.Api.Auth;
using Windlet.Contracts;
using Windlet.Contracts.Model;
using Windlet.Contracts.Model.Platform;
using Windlet.Services;
using Windlet.Services.Platform;

namespace Windlet.Api.Controllers;

public sealed record DirectoryStart(string? Provider, string? Intent, string? Workspace);
public sealed record DirectoryReturn(string? Attempt, string? State, string? Code);

/// <summary>
/// Signing in by a company's directory (Windlet.Ui#41), one of the edge's exceptions ARCHITECTURE.md names: a browser is waiting for it. The
/// site's server calls it, start to be given the provider's page and complete with what the provider brought back, and keeps the session it
/// is answered. Nothing is kept here: what was learnt goes to Windlet.Accounting as commands, and the answer waits until they read back.
/// </summary>
[AllowAnonymous]
[ApiController]
[EnableRateLimiting("public-read")]
public class DirectorySignInController(
    DirectoryProviders providers,
    DirectoryKeys keys,
    IDataReader reader,
    ICloudEventsHandler commands,
    AccountingCommands accounting,
    AppSettings settings,
    ILogger<DirectorySignInController> logger) : ControllerBase
{
    public const string Path = "/api/best/auth/directory";

    private static readonly TimeSpan AttemptLife = TimeSpan.FromMinutes(10);

    private string? SignedIn => User.FindFirst("AuthType")?.Value == AuthTypes.Session ? User.FindFirst("TenantId")?.Value : null;

    /// <summary>What a workspace's owner can connect, and of those what some workspace has connected: a sign-in form shows only these, since the rest let nobody in.</summary>
    [HttpGet("~" + Path)]
    public async Task<IActionResult> Offered()
    {
        var (read, connected) = await reader.TryGetConnectedProvidersAsync();
        return read ? Ok(new { providers = providers.Offered, connected = providers.Offered.Intersect(connected), callback_url = providers.CallbackUrl }) : Unavailable();
    }

    /// <summary>Whose session this is, once its signature holds: the site asks on each of its requests, as it asks Hanko for Hanko's, and trusts no claim it cannot check.</summary>
    [HttpGet("~" + Path + "/session")]
    [DisableRateLimiting]
    public IActionResult Mine()
    {
        Response.Headers.CacheControl = "no-store";
        return SignedIn is { } person && DirectorySession.Is(User)
            ? Ok(new { account_id = person, email = User.FindFirst("email")?.Value, provider = User.FindFirst(DirectorySession.ProviderClaim)?.Value })
            : SignInFirst();
    }

    [HttpPost("~" + Path + "/start")]
    public async Task<IActionResult> Start([FromBody] DirectoryStart start)
    {
        Response.Headers.CacheControl = "no-store";
        if (start.Provider is null || !providers.Offered.Contains(start.Provider))
            return Refused(providers.Offered.Count == 0 ? "Provider: no company sign-in is offered here. Sign in with your email." : $"Provider must be {string.Join(" or ", providers.Offered)}.");
        var intent = start.Intent ?? DirectoryAttempt.SignIn;
        if (intent is not (DirectoryAttempt.SignIn or DirectoryAttempt.Link or DirectoryAttempt.Connect)) return Refused("Intent must be sign-in, link or connect.");
        var workspace = string.IsNullOrWhiteSpace(start.Workspace) ? null : start.Workspace.Trim().ToLowerInvariant();
        if (intent != DirectoryAttempt.SignIn && SignedIn is null) return SignInFirst();
        string? directory = null;
        if (intent == DirectoryAttempt.Connect)
        {
            if (await NotItsOwnerAsync(workspace) is { } refused) return refused;
        }
        else if (workspace is not null && SignedIn is { } person)
        {
            // Only to someone in it: which company a workspace is of is nobody else's to learn.
            var (roleRead, role) = await WorkspaceAccess.RoleAsync(reader, person, workspace);
            var (read, account) = await reader.TryGetAccountAsync(workspace);
            if (!roleRead || !read) return Unavailable();
            directory = role is null ? null : account?.Directory is { } held && held.Provider == start.Provider ? held.Id : null;
        }
        var attempt = new DirectoryAttempt(start.Provider, intent, Random(), Random(), Random(), DateTimeOffset.UtcNow.Add(AttemptLife).ToUnixTimeSeconds(),
            workspace, intent == DirectoryAttempt.SignIn ? null : SignedIn, directory);
        return Ok(new { url = providers.AuthorizeUrl(attempt), attempt = keys.Seal(attempt), expires_in = (int)AttemptLife.TotalSeconds });
    }

    [HttpPost("~" + Path + "/complete")]
    public async Task<IActionResult> Complete([FromBody] DirectoryReturn back, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        if (keys.Open(back.Attempt, back.State, DateTimeOffset.UtcNow) is not { } attempt || string.IsNullOrWhiteSpace(back.Code) || !providers.Offered.Contains(attempt.Provider))
            return Refused("This sign-in took too long or was started elsewhere. Try again.");
        if (attempt.Account is not null && attempt.Account != SignedIn)
            return Refused("You are no longer signed in as the person who started this. Sign in and try again.");
        try
        {
            var (identity, refusal) = await providers.RedeemAsync(attempt, back.Code, ct);
            if (identity is null) return Refused(refusal!);
            return attempt.Intent == DirectoryAttempt.Connect ? await ConnectAsync(attempt, identity) : await EnterAsync(attempt, identity);
        }
        catch (PlatformUnavailableException e)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, BestError.From("UNAVAILABLE", e.Message));
        }
    }

    private async Task<IActionResult> ConnectAsync(DirectoryAttempt attempt, DirectoryIdentity identity)
    {
        if (await NotItsOwnerAsync(attempt.Workspace) is { } refused) return refused;
        var said = DirectoryNames.Said(identity.Provider);
        var (directoryRead, opens) = await reader.TryGetDirectoryWorkspaceAsync(identity.Provider, identity.Directory);
        var (identityRead, whose) = await reader.TryGetIdentityAccountAsync(identity.Provider, identity.Directory, identity.Subject);
        if (!directoryRead || !identityRead) return Unavailable();
        if (opens is not null && opens != attempt.Workspace)
            return Refused($"Your company's {said} directory opens another workspace already, and a directory opens one. That workspace's owner disconnects it first.");
        if (whose is not null && whose != attempt.Account)
            return Refused($"That {said} account signs in to another Windlet account. Choose another.");
        await accounting.ConnectDirectoryAsync(attempt.Workspace!, attempt.Account!, identity.Provider, identity.Directory, identity.Subject);
        logger.LogInformation("Workspace {Workspace} is connected to a {Provider} directory", attempt.Workspace, said);
        return Session(attempt.Account!, identity, attempt.Workspace!);
    }

    private async Task<IActionResult> EnterAsync(DirectoryAttempt attempt, DirectoryIdentity identity)
    {
        var said = DirectoryNames.Said(identity.Provider);
        var (directoryRead, workspace) = await reader.TryGetDirectoryWorkspaceAsync(identity.Provider, identity.Directory);
        var (identityRead, whose) = await reader.TryGetIdentityAccountAsync(identity.Provider, identity.Directory, identity.Subject);
        if (!directoryRead || !identityRead) return Unavailable();
        if (workspace is null)
            return Refused($"Your company has not connected its {said} directory to a Windlet workspace. Sign in with your email: a workspace's owner connects the directory in its settings.");
        if (whose is not null && attempt.Account is not null && whose != attempt.Account)
            return Refused($"That {said} account signs in to another Windlet account. Sign out, then sign in with {said}.");

        var account = whose ?? attempt.Account ?? identity.OwnAccountId;
        var (accountRead, held) = await reader.TryGetAccountAsync(account);
        var (memberRead, member) = await reader.TryGetMemberAsync(workspace, account);
        if (!accountRead || !memberRead) return Unavailable();
        if (held?.ClosedAt is not null) return Refused("Your Windlet account is closed.");
        var (email, invitedOnly) = (identity.Email, false);
        if (member is null)
        {
            var (refused, invitedAs, only) = await MayJoinAsync(workspace, account, said, identity.Email, held?.Email);
            if (refused is not null) return refused;
            (email, invitedOnly) = (invitedAs ?? email, only);
        }
        if (held is null && !await OpenAccountAsync(account, identity.ProvenEmail)) return Unavailable();
        if (member is null || whose is null)
            await accounting.AdmitMemberAsync(workspace, account, identity.Provider, identity.Directory, identity.Subject, email, invitedOnly);
        return Session(account, identity, workspace);
    }

    /// <summary>
    /// Why someone new to the workspace may not join, or the email they were invited at, if any, and whether it takes in only the invited. Someone the owner removed comes back while an
    /// invitation made since, to the email they had there, is waiting, as Windlet.Accounting decides; one that takes in only those it invited
    /// (directory.admits) asks an invitation of everybody; and a full workspace takes nobody.
    /// </summary>
    private async Task<(IActionResult? Refused, string? InvitedAs, bool InvitedOnly)> MayJoinAsync(string workspace, string account, string said, string? directoryEmail, string? accountEmail)
    {
        var (removedRead, removed) = await reader.TryGetRemovedMemberAsync(workspace, account);
        var (peopleRead, people) = await reader.TryGetMembersAsync(workspace);
        var (invitedRead, invited) = await reader.TryGetPendingInvitationsOfWorkspaceAsync(workspace);
        var (settingsRead, set) = await reader.TryGetTenantSettingsAsync(workspace);
        if (!removedRead || !peopleRead || !invitedRead || !settingsRead) return (Unavailable(), null, false);
        string?[] addresses = removed is null ? [Emails.Normalise(directoryEmail), Emails.Normalise(accountEmail)] : [Emails.Normalise(removed.Email)];
        var invitedAs = addresses.FirstOrDefault(a => a is not null && invited.Any(i => i.IsWaiting(DateTime.UtcNow) && i.Email == a && (removed is null || i.CreatedAt > removed.At)));
        if (removed is not null && invitedAs is null)
            return (Refused("You were removed from your company's workspace. Ask its owner to invite you again."), null, false);
        var invitedOnly = TenantSettings.AdmitsInvitedOnly(set);
        if (invitedAs is null && invitedOnly)
            return (Refused(addresses[0] is { } address
                ? $"Your company's workspace takes in only people it has invited. Ask someone in it to invite {address}, then sign in again."
                : $"Your company's workspace takes in only people it has invited, and your {said} account gives no email address to find an invitation by. Ask your company's administrator to add one."), null, false);
        return people.Count >= WorkspaceEdge.MaxMembers
            ? (Refused($"Your company's workspace is full: it has {WorkspaceEdge.MaxMembers} people, the most it may hold. Ask its owner to make room."), null, false)
            : (null, invitedAs, invitedOnly);
    }

    private async Task<bool> OpenAccountAsync(string account, string? email)
    {
        var data = new JsonObject { ["UserId"] = account };
        if (email is not null) data["Email"] = email;
        await commands.Process(new CloudEventRequest
        {
            Id = Guid.NewGuid().ToString(),
            Type = "OnboardIndividual",
            Source = new Uri("platform", UriKind.Relative),
            DataContentType = "application/json",
            DataSchema = new Uri("onboard-individual/1.0", UriKind.Relative),
            Data = data
        }, sender: new CommandSender(account, CommandSender.Person));
        return await Settle.UntilAsync(async () => await reader.TryGetAccountAsync(account) is (true, not null),
            TimeSpan.FromSeconds(Math.Max(1, settings.SettleSeconds)), HttpContext.RequestAborted);
    }

    /// <summary>Only the workspace's owner connects it, and only one that has no directory yet.</summary>
    private async Task<IActionResult?> NotItsOwnerAsync(string? workspace)
    {
        if (SignedIn is not { } person) return SignInFirst();
        if (workspace is null) return Refused("Workspace is required: the workspace to connect.");
        var (read, role) = await WorkspaceAccess.RoleAsync(reader, person, workspace);
        var (accountRead, account) = await reader.TryGetAccountAsync(workspace);
        if (!read || !accountRead) return Unavailable();
        if (role != WorkspaceRoles.Owner) return StatusCode(StatusCodes.Status403Forbidden, BestError.From("FORBIDDEN", "Only the workspace's owner connects it to a directory."));
        return account?.Directory is null ? null : Refused("This workspace is connected to a directory already. Disconnect it first.");
    }

    private OkObjectResult Session(string account, DirectoryIdentity identity, string workspace)
    {
        var life = TimeSpan.FromHours(Math.Max(1, settings.DirectorySignIn.SessionHours));
        return Ok(new { access_token = keys.Issue(account, identity, life, DateTime.UtcNow), expires_in = (int)life.TotalSeconds, account_id = account, workspace_id = workspace });
    }

    private BadRequestObjectResult Refused(string words) => BadRequest(BestError.From("SIGN_IN_REFUSED", words));
    private UnauthorizedObjectResult SignInFirst() => Unauthorized(BestError.From("UNAUTHORIZED", "Sign in first."));
    private ObjectResult Unavailable() => StatusCode(StatusCodes.Status503ServiceUnavailable, BestError.From("UNAVAILABLE", "The sign-in could not be finished; try again in a moment."));
    private static string Random() => Base64UrlEncoder.Encode(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
}
