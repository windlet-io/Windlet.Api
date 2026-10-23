using System.Security.Claims;
using System.Text.Encodings.Web;
using Contracts;
using Contracts.Model;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace Api.Baas.Auth;

/// <summary>
/// An administrator's AGENT key (Synion.Docs#93, slice 3): issued once an administrator approved the agent on the admin site,
/// held by the agent in the same header as an account's key, resolved by hash among the administrators of the platform
/// partition. It opens exactly what the administrator's own session opens - the admin lane on the platform tenant's route -
/// so on any other route it is nothing, and a revoked or replaced one is nothing anywhere.
/// </summary>
public class AdminKeyAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    IDataReader dataReader,
    AppSettings settings)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "AdminKey";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue(AuthConstants.ApiKeyHeaderName, out var presented) || string.IsNullOrWhiteSpace(presented))
            return AuthenticateResult.NoResult();
        if (!Request.RouteValues.TryGetValue("tenantId", out var routeObj) || routeObj is not string route
            || !string.Equals(route, settings.PlatformTenantId, StringComparison.Ordinal))
            return AuthenticateResult.NoResult();
        var (ok, administrator) = await dataReader.TryFindAdministratorByKeyHashAsync(AuthConstants.Sha256Hex(presented.ToString()));
        if (!ok || administrator is null)
            return AuthenticateResult.NoResult();
        var claims = new List<Claim>
        {
            new(ClaimTypes.Name, administrator.Id),
            new("AuthType", SchemeName),
            new("AdminId", administrator.Id)
        };
        if (!string.IsNullOrWhiteSpace(administrator.Email)) claims.Add(new Claim("AdminEmail", administrator.Email));
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name)), Scheme.Name));
    }
}
