using Contracts;
using Contracts.Model;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Services;
using System.Security.Claims;
using System.Text.Encodings.Web;

namespace Api.Baas.Auth;

/// <summary>
/// The guest credential on the BEST surface (2026-09-17): `Authorization: Bearer gt1…`, the token a share link carries.
///
/// A share is a scope of its own beside a tenant, so it authenticates on its own scheme and never touches the tenant
/// ones: a guest token presented to /api/best/tenants/{id} fails ApiKey and BestToken and stays a stranger, and a
/// tenant key presented to /api/best/shares/{id} fails here. <see cref="TenantAuthorizationFilter"/> ignores a route
/// with no {tenantId}, so nothing else has to know about this.
///
/// The decision itself is <see cref="GuestGrantResolver"/>, shared with the Api host so the two cannot drift.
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

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var authorization = Request.Headers.Authorization.ToString();
        if (!authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return AuthenticateResult.NoResult();
        var token = authorization["Bearer ".Length..].Trim();
        // Not a guest token: the BestToken scheme may still want it.
        if (!GuestGrantResolver.LooksLikeGuestToken(token)) return AuthenticateResult.NoResult();

        var outcome = await GuestGrantResolver.ResolveAsync(token, settings, dataReader, DateTimeOffset.UtcNow);
        if (!outcome.Ok)
        {
            if (outcome.StoreUnavailable) Logger.LogError("Guest read refused: {Reason}", outcome.LogReason);
            else Logger.LogInformation("Guest read refused: {Reason}", outcome.LogReason);
            return AuthenticateResult.Fail(outcome.LogReason ?? "invalid guest token");
        }

        var g = outcome.Grant;
        var identity = new ClaimsIdentity(
        [
            new Claim(ClaimTypes.Name, g.ShareId),
            new Claim("AuthType", AuthType),
            new Claim("TenantId", g.TenantId),
            new Claim("ProjectId", g.ProjectId),
            new Claim("ShareId", g.ShareId)
        ], Scheme.Name);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name));
    }

    protected override async Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers.WWWAuthenticate = "Bearer realm=\"synion-shared\"";
        Response.Headers.CacheControl = "no-store";
        await Response.WriteAsJsonAsync(BestError.From("SHARE_NOT_VALID", GuestGrantResolver.Refusal));
    }
}
