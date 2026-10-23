using System.Security.Claims;
using System.Text.Encodings.Web;
using Contracts.Model;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace Api.Auth;

/// <summary>
/// The studio's own components on the live hub (Sudio.Docs#144), as DotQuant's Api lets its bridges in: the X-Internal-Secret header
/// holding the platform's key, the studio's internal credential. A real principal (AuthType=InternalServer) lets them pass the hub's
/// [Authorize] as its "server" client type, without a person's session. An empty configured key never authenticates anything.
/// </summary>
public class InternalSecretAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    AppSettings settings)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "InternalSecret";
    public const string HeaderName = "X-Internal-Secret";
    public const string Claim = "InternalServer";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue(HeaderName, out var provided))
            return Task.FromResult(AuthenticateResult.NoResult());
        if (string.IsNullOrWhiteSpace(settings.PlatformApiKey) || !string.Equals(provided.ToString(), settings.PlatformApiKey, StringComparison.Ordinal))
            return Task.FromResult(AuthenticateResult.Fail("Invalid internal secret."));

        var identity = new ClaimsIdentity([new System.Security.Claims.Claim(ClaimTypes.Name, "internal-server"), new System.Security.Claims.Claim("AuthType", Claim)], Scheme.Name);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
    }
}
