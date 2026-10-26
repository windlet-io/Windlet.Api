using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Windlet.Contracts;
using Windlet.Contracts.Model;
using Windlet.Services;

namespace Windlet.Api.Auth;

/// <summary>
/// The admin lane (spec#129): an administrator's own session, or their agent's admin key, on the platform tenant's route. The
/// route picks the lane and the credential opens it: an account's key or session never opens this route, and an administrator's
/// credential opens no other. Who is an administrator is <see cref="AppSettings.AdminSubjects"/>, read on every request.
/// </summary>
public static class AdminLane
{
    /// <summary>Whether the request is on the admin route: the platform tenant's.</summary>
    public static bool IsAdminRoute(HttpContext context, AppSettings settings) =>
        context.Request.RouteValues.TryGetValue("tenantId", out var route) && route is string tenant
        && string.Equals(tenant, settings.PlatformTenantId, StringComparison.Ordinal);

    /// <summary>Whether the credential is an administrator's: their session or their agent's admin key.</summary>
    public static bool IsAdmin(ClaimsPrincipal? user) =>
        user?.FindFirst("AuthType")?.Value is AuthTypes.AdminSession or AuthTypes.AdminKey;

    /// <summary>Whether the credential is the administrator in person (their session), not their agent.</summary>
    public static bool IsAdminPerson(ClaimsPrincipal? user) => user?.FindFirst("AuthType")?.Value == AuthTypes.AdminSession;

    public static string? AdminIdOf(ClaimsPrincipal? user) => user?.FindFirst("AdminId")?.Value is { Length: > 0 } admin ? admin : null;
}

/// <summary>
/// An administrator's AGENT key: issued once the administrator approved the agent in person (the admin device flow), held in the
/// same header as an account's key, resolved by its hash among the administrators of the platform's partition. It opens exactly
/// what the administrator's own session opens, the admin lane on the platform tenant's route, and only while its holder is on
/// <see cref="AppSettings.AdminSubjects"/>; on any other route it is nothing, and a revoked or replaced one is nothing anywhere.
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
        if (!AdminLane.IsAdminRoute(Context, settings) || string.IsNullOrWhiteSpace(settings.AdminSubjects))
            return AuthenticateResult.NoResult();
        // The platform's own key reads this route too (the process managers' board): it is that scheme's, and costs no lookup here.
        if (IsPlatformKey(presented.ToString()))
            return AuthenticateResult.NoResult();

        var (read, administrator) = await dataReader.TryFindAdministratorByKeyHashAsync(AuthConstants.Sha256Hex(presented.ToString()));
        if (!read)
        {
            Context.Items[ApiKeyAuthenticationHandler.StoreUnavailable] = true;
            return AuthenticateResult.Fail("The administrators could not be read");
        }
        if (administrator is null)
            return AuthenticateResult.Fail("Invalid admin key");

        var claims = new List<Claim>
        {
            new(ClaimTypes.Name, administrator.Id),
            new("AuthType", AuthTypes.AdminKey),
            new("AdminId", administrator.Id)
        };
        if (!string.IsNullOrWhiteSpace(administrator.Email)) claims.Add(new Claim("AdminEmail", administrator.Email));
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name)), Scheme.Name));
    }

    private bool IsPlatformKey(string presented) =>
        !string.IsNullOrWhiteSpace(settings.PlatformApiKey)
        && CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(presented)), SHA256.HashData(Encoding.UTF8.GetBytes(settings.PlatformApiKey)));
}
