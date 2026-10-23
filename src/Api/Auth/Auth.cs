using Contracts;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Options;
using Contracts.Model;
using Services;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;

namespace Api.Auth;

public static class AuthConstants
{
    public const string ApiKeyHeaderName = "X-Api-Key";

    public static string Sha256Hex(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}

/// <summary>Tenant API key on the Api host (scripts that prefer this host over the BEST surface).</summary>
public class ApiKeyAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    IDataReader dataReader)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue(AuthConstants.ApiKeyHeaderName, out var apiKey) || string.IsNullOrWhiteSpace(apiKey))
            return AuthenticateResult.NoResult();
        if (!Request.RouteValues.TryGetValue("tenantId", out var t) || t is not string tenantId || string.IsNullOrWhiteSpace(tenantId))
            return AuthenticateResult.NoResult();

        var hash = AuthConstants.Sha256Hex(apiKey.ToString());
        if (!await dataReader.TryValidateApiKeyAsync(tenantId, hash))
            return await AsMemberAsync(tenantId, hash) ?? AuthenticateResult.Fail("Invalid API key");

        var identity = new ClaimsIdentity(
        [
            new Claim(ClaimTypes.Name, tenantId),
            new Claim(ClaimTypes.NameIdentifier, tenantId),
            new Claim("AuthType", "ApiKey"),
            new Claim("TenantId", tenantId)
        ], Scheme.Name);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name));
    }

    /// <summary>A person's key on a shared workspace they are a member of (Synion.Docs#94): the identity is the person's, granted the workspace (as on the BaaS).</summary>
    private async Task<AuthenticateResult?> AsMemberAsync(string workspaceId, string hash)
    {
        // Only on a workspace's route: anywhere else a key that does not open the route's account is no credential, without a search.
        var (routeRead, route) = await dataReader.TryGetUserProfileAsync(workspaceId);
        if (!routeRead || route?.IsWorkspace != true) return null;
        var (found, person) = await dataReader.TryFindTenantByApiKeyHashAsync(hash);
        if (!found || string.IsNullOrWhiteSpace(person) || string.Equals(person, workspaceId, StringComparison.Ordinal)) return null;
        var (read, role) = await WorkspaceAccess.RoleAsync(dataReader, person, workspaceId);
        if (!read || role is null) return null;
        var identity = new ClaimsIdentity(
        [
            new Claim(ClaimTypes.Name, person),
            new Claim(ClaimTypes.NameIdentifier, person),
            new Claim("AuthType", "ApiKey"),
            new Claim("TenantId", person),
            new Claim(WorkspaceAccess.WorkspaceIdClaim, workspaceId),
            new Claim(WorkspaceAccess.WorkspaceRoleClaim, role)
        ], Scheme.Name);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name));
    }
}

/// <summary>
/// The guest of a shared project (2026-09-15): <c>Authorization: Bearer gt1.…</c>, set by the site's proxy from the guest's
/// cookie and never read from a query string. The signature and the expiry come from the token; whether the share is
/// STILL LIVE comes from the Share document, read on every request — the document is the authority, the signature only
/// proves the link was minted here. The principal carries the scope (tenant, project, share) as claims, so the guest
/// controller never takes an id from a route. Every failure is one 401 body: unknown, expired and revoked links are
/// indistinguishable on purpose — this surface must not confirm which shares exist. Its own scheme, never forwarded to
/// by the account's: a guest token on an account endpoint fails the JWT scheme and stays a stranger.
/// </summary>
public class GuestTokenAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    IDataReader dataReader,
    AppSettings settings)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "GuestToken";
    public const string AuthType = "GuestToken";
    public const string Message = "This link is no longer valid.";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var authorization = Request.Headers.Authorization.ToString();
        if (!authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return AuthenticateResult.NoResult();
        var token = authorization["Bearer ".Length..].Trim();
        if (!token.StartsWith(GuestAccessToken.Prefix, StringComparison.Ordinal)) return AuthenticateResult.NoResult();

        // The decision is GuestGrantResolver, shared with the BaaS host's scheme (2026-09-17): one place decides what a
        // share link opens, so the site's proxy and the BEST surface can never disagree about a revoked or expired one.
        var outcome = await GuestGrantResolver.ResolveAsync(token, settings, dataReader, DateTimeOffset.UtcNow);
        if (!outcome.Ok)
        {
            if (outcome.StoreUnavailable) Logger.LogError("Guest read refused: {Reason}", outcome.LogReason);
            else Logger.LogInformation("Guest read refused: {Reason}", outcome.LogReason);
            return AuthenticateResult.Fail(outcome.LogReason ?? "invalid guest token");
        }
        var grant = outcome.Grant;

        var identity = new ClaimsIdentity(
        [
            new Claim(ClaimTypes.Name, grant.ShareId),
            new Claim("AuthType", AuthType),
            new Claim("TenantId", grant.TenantId),
            new Claim("ProjectId", grant.ProjectId),
            new Claim("ShareId", grant.ShareId)
        ], Scheme.Name);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name));
    }

    protected override async Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers.WWWAuthenticate = "Bearer realm=\"synion-shared\"";
        Response.Headers.CacheControl = "no-store";
        await Response.WriteAsJsonAsync(new { error = Message });
    }
}

/// <summary>An action that belongs to a person's OWN account only, never to a shared workspace they are in (their key, their agents, their support thread).</summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class)]
public sealed class PersonalAccountAttribute : Attribute;

/// <summary>An action on the account's own settings: the person's own account, or a shared workspace by its OWNER only.</summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class)]
public sealed class AccountOwnerAttribute : Attribute;

/// <summary>
/// Object-level authorization: for any route carrying <c>{tenantId}</c>, the authenticated identity
/// must own that tenant. JWT → the token subject (the Hanko user id IS the tenant id); API key → the
/// TenantId claim. [AllowAnonymous] endpoints and routes without {tenantId} are ignored;
/// unauthenticated requests pass through so the auth pipeline answers 401.
/// A SHARED WORKSPACE (2026-10-14, Synion.Docs#94): a person's session or agent key also opens a workspace they are a MEMBER of
/// (their Member document, read at every request), except the actions marked <see cref="PersonalAccountAttribute"/>; the
/// actions marked <see cref="AccountOwnerAttribute"/> only for its owner.
/// </summary>
public sealed class TenantAuthorizationFilter(IDataReader dataReader) : IAsyncAuthorizationFilter
{
    public async Task OnAuthorizationAsync(AuthorizationFilterContext context)
    {
        var metadata = context.ActionDescriptor.EndpointMetadata;
        if (metadata.Any(m => m is IAllowAnonymous))
            return;
        if (!context.RouteData.Values.TryGetValue("tenantId", out var routeObj) || routeObj is not string routeTenantId || string.IsNullOrWhiteSpace(routeTenantId))
            return;

        var user = context.HttpContext.User;
        if (user?.Identity?.IsAuthenticated != true)
            return;

        var callerTenant = user.FindFirst("TenantId")?.Value
            ?? user.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? user.FindFirstValue("sub");

        if (string.IsNullOrWhiteSpace(callerTenant))
        {
            context.Result = new ForbidResult();
            return;
        }
        if (string.Equals(callerTenant, routeTenantId, StringComparison.Ordinal))
            return;

        // A shared workspace: only the person's session (no AuthType) or their agent's key; never a personal-only action.
        var lane = user.FindFirst("AuthType")?.Value;
        if ((lane is not (null or "ApiKey")) || metadata.Any(m => m is PersonalAccountAttribute))
        {
            context.Result = new ForbidResult();
            return;
        }
        var standing = WorkspaceAccess.Standing(user, routeTenantId);
        if (standing is null)
        {
            var (read, role) = await WorkspaceAccess.RoleAsync(dataReader, callerTenant, routeTenantId);
            if (!read)
            {
                context.Result = new ObjectResult(new { error = "The workspace's members could not be read; try again." }) { StatusCode = StatusCodes.Status503ServiceUnavailable };
                return;
            }
            if (role is null)
            {
                context.Result = new ForbidResult();
                return;
            }
            WorkspaceAccess.Grant(user, routeTenantId, role);
            standing = role;
        }
        if (metadata.Any(m => m is AccountOwnerAttribute) && standing != Contracts.Model.Accounting.WorkspaceRoles.Owner)
            context.Result = new ForbidResult();
    }
}
