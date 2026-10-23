using Contracts;
using Contracts.Model;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;

namespace Api.Baas.Auth;

public static class AuthConstants
{
    public const string ApiKeyHeaderName = "X-Api-Key";

    public static string Sha256Hex(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}

/// <summary>
/// The tenant API key: <c>X-Api-Key</c> hashed and compared against the route tenant's stored hash.
/// The key only resolves against THAT tenant's own profile, so authentication already binds the
/// credential to the route tenant; <see cref="TenantAuthorizationFilter"/> re-checks the claim.
/// </summary>
public class ApiKeyAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    IDataReader dataReader,
    AppSettings settings)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue(AuthConstants.ApiKeyHeaderName, out var extractedApiKey)
            || string.IsNullOrWhiteSpace(extractedApiKey))
            return AuthenticateResult.NoResult();

        if (!Request.RouteValues.TryGetValue("tenantId", out var tenantIdObj)
            || tenantIdObj is not string tenantId
            || string.IsNullOrWhiteSpace(tenantId))
            return AuthenticateResult.NoResult();

        var hash = AuthConstants.Sha256Hex(extractedApiKey.ToString());
        var valid = await dataReader.TryValidateApiKeyAsync(tenantId, hash);
        if (!valid)
            return await AsMemberAsync(tenantId, hash) ?? AuthenticateResult.Fail("Invalid API key");

        var identity = new ClaimsIdentity(
        [
            new Claim(ClaimTypes.Name, tenantId),
            new Claim("AuthType", "ApiKey"),
            new Claim("TenantId", tenantId)
        ], Scheme.Name);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name));
    }

    /// <summary>
    /// A person's key on a SHARED WORKSPACE's route (2026-10-14, Synion.Docs#94): a workspace takes no key of its own, so a member's
    /// agent works in it with the key of its person's account. The key must open that account, and the person must be a member
    /// of the workspace (their Member document, read now: a removed member's key stops working here at its next call). The
    /// identity is the PERSON's (TenantId = their account), granted the workspace for this request. Anything else stays a 401.
    /// </summary>
    private async Task<AuthenticateResult?> AsMemberAsync(string workspaceId, string hash)
    {
        // Only on a workspace's route: anywhere else a key that does not open the route's account is no credential, without a search.
        var (routeRead, route) = await dataReader.TryGetUserProfileAsync(workspaceId);
        if (!routeRead || route?.IsWorkspace != true) return null;
        var (found, person) = await dataReader.TryFindTenantByApiKeyHashAsync(hash);
        if (!found || string.IsNullOrWhiteSpace(person) || string.Equals(person, workspaceId, StringComparison.Ordinal)) return null;
        var (read, role) = await global::Services.WorkspaceAccess.RoleAsync(dataReader, person, workspaceId);
        if (!read || role is null) return null;
        var identity = new ClaimsIdentity(
        [
            new Claim(ClaimTypes.Name, person),
            new Claim("AuthType", "ApiKey"),
            new Claim("TenantId", person),
            new Claim(global::Services.WorkspaceAccess.WorkspaceIdClaim, workspaceId),
            new Claim(global::Services.WorkspaceAccess.WorkspaceRoleClaim, role)
        ], Scheme.Name);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name));
    }

    /// <summary>
    /// A 401 THAT SAYS HOW TO GET A KEY (2026-09-11). The framework challenges with an empty body, and an empty body is
    /// where a first-time agent stops: told "sign me up for Synion", it reads the manifest, finds the tenant endpoint,
    /// calls it with the credential it does not have yet, and learns nothing. This names what the manifest declares —
    /// the device authorization endpoint (BEST 0.9.11, RFC 8628) — so the next call is the right one, and says plainly
    /// that the agent cannot get a key by itself, because the human approving it once is the point.
    /// </summary>
    protected override async Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        var origin = $"{Request.Scheme}://{Request.Host}";
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers.WWWAuthenticate = $"ApiKey realm=\"synion\", header=\"{AuthConstants.ApiKeyHeaderName}\"";
        Response.ContentType = "application/json";
        var key = Request.Headers.ContainsKey(AuthConstants.ApiKeyHeaderName);
        // The platform tenant's route is no account's (Synion.Docs#93): an administrator's agent whose key was ended or replaced is
        // sent to the ADMIN manifest, never to register an account key, which opens nothing here.
        if (Request.RouteValues.TryGetValue("tenantId", out var routeObj) && routeObj is string route && string.Equals(route, settings.PlatformTenantId, StringComparison.Ordinal))
        {
            var adminManifest = $"{origin}/.well-known/best/admin";
            await Response.WriteAsJsonAsync(BestError.From(
                key ? "INVALID_API_KEY" : "NO_API_KEY",
                (key
                    ? $"That {AuthConstants.ApiKeyHeaderName} opens nothing on the platform tenant's route: an administrator's agent key that was replaced by a newer one or ended by the administrator, or an account's key, which never opens this route. "
                    : $"This is the platform tenant's route and needs a credential in the {AuthConstants.ApiKeyHeaderName} header. ") +
                $"It opens to the service's own credential, to an administrator signed in on the admin site, and to an administrator's agent holding an admin key. If you are an administrator's agent, register again at the admin manifest {adminManifest}: POST its authentication.deviceAuthorizationUrl (form-encoded: client_id = the name of your software, agent_label = what the administrator will read), show the administrator the link and the code, and collect the key from its tokenUrl once they approved you on the admin site. Do not register an account: an account's key opens nothing here.",
                new { manifest = adminManifest, deviceAuthorizationUrl = $"{origin}{Controllers.AdminDeviceAuthorizationController.DevicePath}", tokenUrl = $"{origin}{Controllers.BestAuthController.TokenPath}" }));
            return;
        }
        var device = $"{origin}{Controllers.DeviceAuthorizationController.DevicePath}";
        var token = $"{origin}{Controllers.BestAuthController.TokenPath}";
        var how = $"you need no browser of your own: POST {device} (the manifest's authentication.deviceAuthorizationUrl; RFC 8628, form-encoded: client_id = the name of your software, agent_label = what the person will read when asked to approve). It answers a link and a short code: show the person both, exactly as returned; they open the link, sign in - or sign up - on the website, and approve you; you collect the key by polling {token} (the manifest's authentication.tokenUrl) with grant_type=urn:ietf:params:oauth:grant-type:device_code and the device_code you were given. It is the same whether the person already has an account or not: signing in or signing up is THEIR act, on the website. You cannot obtain a key by yourself, and that is the point.";
        await Response.WriteAsJsonAsync(BestError.From(
            key ? "INVALID_API_KEY" : "NO_API_KEY",
            key
                ? $"That {AuthConstants.ApiKeyHeaderName} is no longer valid for this tenant. THIS ALMOST NEVER MEANS A MISSING ACCOUNT: an account has ONE key, so a key issued anywhere else - on the account page, or to the person's agent on their OTHER MACHINE - replaced the one you hold. Somebody moving between an office and a home machine trips this every time. Do NOT suggest a new account. Register yourself again - {how}"
                : $"This is a tenant's own surface and needs that tenant's API key in the {AuthConstants.ApiKeyHeaderName} header. If you hold none, register yourself as the person's agent - {how}",
            new
            {
                deviceAuthorizationUrl = device,
                tokenUrl = token,
                manifest = $"{origin}/.well-known/best",
                // The one sentence that stops an agent proposing a second account to someone who has one (2026-09-17).
                existingAccount = "A person who ALREADY has an account signs in on the activation page instead of signing up, approves you, and the key you receive belongs to their existing account. Register again whenever a key stopped working after they used another machine."
            }));
    }
}

/// <summary>
/// The platform-level shared secret (<see cref="AppSettings.PlatformApiKey"/>) — process managers
/// and server-side proxies. Grants access to any tenant's surface via the filter's bypass.
/// A non-matching key is NOT a failure of this scheme (it is most often a tenant key the ApiKey
/// scheme validates a moment later): NoResult keeps the other scheme in play, and a key valid for
/// neither still ends in a 401 that the auth-fail throttle counts.
/// </summary>
public class PlatformApiKeyAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    AppSettings settings)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue(AuthConstants.ApiKeyHeaderName, out var extractedKey)
            || string.IsNullOrWhiteSpace(extractedKey))
            return Task.FromResult(AuthenticateResult.NoResult());

        if (string.IsNullOrWhiteSpace(settings.PlatformApiKey))
        {
            Logger.LogError("PlatformApiKey is not configured — platform endpoint is inaccessible");
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        var supplied = SHA256.HashData(Encoding.UTF8.GetBytes(extractedKey.ToString()));
        var expected = SHA256.HashData(Encoding.UTF8.GetBytes(settings.PlatformApiKey));
        if (!CryptographicOperations.FixedTimeEquals(supplied, expected))
            return Task.FromResult(AuthenticateResult.NoResult());

        var identity = new ClaimsIdentity(
        [
            new Claim(ClaimTypes.Name, "platform"),
            new Claim("AuthType", "PlatformApiKey")
        ], Scheme.Name);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
    }
}

/// <summary>
/// The short-lived, read-scoped access token minted by the BEST 0.9.8 token exchange and honoured by
/// <see cref="BestTokenAuthenticationHandler"/>. Format: <c>bt1.{base64url(payload)}.{base64url(HMACSHA256(payload))}</c>
/// where payload is <c>{"t":"tenantId","exp":unixSeconds}</c>. Self-contained and HMAC-signed so
/// validation is stateless — replica-safe with no token store; revocation is the short TTL.
/// </summary>
public static class BestAccessToken
{
    public const string Prefix = "bt1.";

    private sealed record Payload(string t, long exp);

    public static string Issue(string tenantId, TimeSpan ttl, string secret, DateTimeOffset now)
    {
        var payload = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new Payload(tenantId, now.Add(ttl).ToUnixTimeSeconds()));
        return $"{Prefix}{Base64Url(payload)}.{Base64Url(Sign(payload, secret))}";
    }

    /// <summary>False for anything but a well-formed, correctly signed, unexpired token.</summary>
    public static bool TryValidate(string token, string secret, DateTimeOffset now, out string tenantId)
    {
        tenantId = string.Empty;
        if (string.IsNullOrWhiteSpace(secret) || !token.StartsWith(Prefix, StringComparison.Ordinal))
            return false;

        var parts = token[Prefix.Length..].Split('.');
        if (parts.Length != 2) return false;

        byte[] payload, signature;
        try
        {
            payload = FromBase64Url(parts[0]);
            signature = FromBase64Url(parts[1]);
        }
        catch (FormatException) { return false; }

        if (!CryptographicOperations.FixedTimeEquals(signature, Sign(payload, secret)))
            return false;

        Payload? parsed;
        try { parsed = System.Text.Json.JsonSerializer.Deserialize<Payload>(payload); }
        catch (System.Text.Json.JsonException) { return false; }

        if (parsed is null || string.IsNullOrWhiteSpace(parsed.t) || now.ToUnixTimeSeconds() >= parsed.exp)
            return false;

        tenantId = parsed.t;
        return true;
    }

    private static byte[] Sign(byte[] payload, string secret) => HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), payload);
    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static byte[] FromBase64Url(string value)
    {
        var s = value.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(s.PadRight(s.Length + (4 - s.Length % 4) % 4, '='));
    }
}

/// <summary>
/// Authenticates the exchange token from <c>Authorization: Bearer</c> or — the reason the exchange
/// exists — the <c>access_token</c> query parameter (RFC 6750 §2.3), for clients that cannot set
/// headers. The principal carries <c>AuthType=BestToken</c>, which the command path rejects: these
/// tokens are read-only by construction. A query-authenticated response is stamped no-store.
/// </summary>
public class BestTokenAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    AppSettings settings)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var fromQuery = false;
        string? token = null;

        var authorization = Request.Headers.Authorization.ToString();
        if (authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            token = authorization["Bearer ".Length..].Trim();

        if (string.IsNullOrWhiteSpace(token) && Request.Query.TryGetValue("access_token", out var queryToken))
        {
            token = queryToken.ToString();
            fromQuery = true;
        }

        if (string.IsNullOrWhiteSpace(token) || !token.StartsWith(BestAccessToken.Prefix, StringComparison.Ordinal))
            return Task.FromResult(AuthenticateResult.NoResult());

        if (!BestAccessToken.TryValidate(token, settings.BestAuth.TokenSigningSecret, DateTimeOffset.UtcNow, out var tenantId))
            return Task.FromResult(AuthenticateResult.Fail("Invalid or expired access token"));

        if (fromQuery)
            Response.Headers.CacheControl = "no-store";

        var identity = new ClaimsIdentity(
        [
            new Claim(ClaimTypes.Name, tenantId),
            new Claim("AuthType", "BestToken"),
            new Claim("TenantId", tenantId)
        ], Scheme.Name);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
    }
}
