using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.Extensions.Options;
using Windlet.Contracts;
using Windlet.Contracts.Model;
using Windlet.Contracts.Model.Platform;
using Windlet.Services;
using Windlet.Services.Platform;

namespace Windlet.Api.Auth;

public static class AuthConstants
{
    public const string ApiKeyHeaderName = "X-Api-Key";

    public static string Sha256Hex(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}

/// <summary>
/// A key in <c>X-Api-Key</c>, hashed and compared against the route tenant's own: the account's agent key opens the account
/// (<c>AuthType=ApiKey</c>); a key its operator minted with register-node opens the account as that node
/// (<c>AuthType=NodeKey</c>, the <c>Node</c> claim). A key resolves against THAT tenant alone, so authentication already binds
/// the credential to the route; <see cref="TenantAuthorizationFilter"/> re-checks the claim. A person's agent key also opens every
/// workspace that person is in, as that person (their account the TenantId, the workspace and their role the grant). On the admin route (the platform
/// tenant's) an account's key is nothing: that route is the admin lane's (<see cref="AdminKeyAuthenticationHandler"/>).
/// </summary>
public class ApiKeyAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    IDataReader dataReader,
    KeyUses keyUses,
    AppSettings settings)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "ApiKey";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue(AuthConstants.ApiKeyHeaderName, out var extractedApiKey) || string.IsNullOrWhiteSpace(extractedApiKey))
            return AuthenticateResult.NoResult();
        if (!Request.RouteValues.TryGetValue("tenantId", out var tenantIdObj) || tenantIdObj is not string tenantId || string.IsNullOrWhiteSpace(tenantId))
            return AuthenticateResult.NoResult();
        if (AdminLane.IsAdminRoute(Context, settings))
            return AuthenticateResult.NoResult();

        var hash = AuthConstants.Sha256Hex(extractedApiKey.ToString());
        AgentKey? key;
        try { key = await dataReader.TryGetAgentKeyAsync(tenantId, hash); }
        catch (PlatformUnavailableException) { return Unavailable(); }
        if (key is not null)
            _ = keyUses.Note(tenantId, hash);
        if (key is not null)
            return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.Name, tenantId),
                new Claim("AuthType", AuthTypes.ApiKey),
                new Claim("TenantId", tenantId),
                new Claim(CommandSenders.KeyIdClaim, key.Id),
                new Claim(CommandSenders.KeyLabelClaim, key.Label)
            ], Scheme.Name)), Scheme.Name));

        var (read, node) = await dataReader.TryFindNodeByKeyHashAsync(tenantId, hash);
        if (!read) return Unavailable();
        if (node is not null)
            return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.Name, $"{tenantId}/{node.Name}"),
                new Claim("AuthType", AuthTypes.NodeKey),
                new Claim("TenantId", tenantId),
                new Claim("Node", node.Name),
                new Claim("NodeId", node.Id)
            ], Scheme.Name)), Scheme.Name));

        // Read at every call: a member removed is refused from their next call on.
        (bool Read, string? Person, string? Role) inWorkspace;
        try { inWorkspace = await WorkspaceAccess.KeyInWorkspaceAsync(dataReader, tenantId, hash); }
        catch (PlatformUnavailableException) { return Unavailable(); }
        if (!inWorkspace.Read) return Unavailable();
        if (inWorkspace is { Person: { } holder, Role: not null })
            _ = keyUses.Note(holder, hash);
        if (inWorkspace is { Person: { } person, Role: { } role })
        {
            AgentKey? held;
            try { held = await dataReader.TryGetAgentKeyAsync(person, hash); }
            catch (PlatformUnavailableException) { return Unavailable(); }
            if (held is null) return AuthenticateResult.Fail("Invalid API key");
            return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.Name, person),
                new Claim("AuthType", AuthTypes.ApiKey),
                new Claim("TenantId", person),
                new Claim(WorkspaceAccess.WorkspaceIdClaim, tenantId),
                new Claim(WorkspaceAccess.WorkspaceRoleClaim, role),
                new Claim(CommandSenders.KeyIdClaim, held.Id),
                new Claim(CommandSenders.KeyLabelClaim, held.Label)
            ], Scheme.Name)), Scheme.Name));
        }
        if (inWorkspace.Person is not null) Context.Items[AnotherAccountsKey] = true;

        return AuthenticateResult.Fail("Invalid API key");
    }

    /// <summary>Set on the request when the key is a person's, and good, but not for this account: the challenge says so, and never to register again.</summary>
    private const string AnotherAccountsKey = "windlet:another-accounts-key";

    /// <summary>Set on the request when the key could not be checked; <see cref="KeyStoreUnavailableResultHandler"/> answers it.</summary>
    public const string StoreUnavailable = "windlet:key-store-unavailable";

    /// <summary>The store did not answer: the request is answered 503, never as a key that is no longer valid, which would send the agent to register again.</summary>
    private AuthenticateResult Unavailable()
    {
        Context.Items[StoreUnavailable] = true;
        return AuthenticateResult.Fail("The account store could not be read");
    }

    /// <summary>The admin route's 401: whose lane it is, and how an administrator's agent gets its key.</summary>
    private static object AdminChallenge(string origin, bool key)
    {
        var device = $"{origin}{Controllers.AdminDeviceAuthorizationController.DevicePath}";
        var token = $"{origin}{Controllers.BestAuthController.TokenPath}";
        var how = $"POST {device} (the admin manifest's authentication.deviceAuthorizationUrl; RFC 8628, form-encoded: client_id = the name of your software, agent_label = what the administrator will read when asked to approve), show the administrator the link and the code exactly as returned, and poll {token} with grant_type=urn:ietf:params:oauth:grant-type:device_code and your device_code. Only an administrator of this service, signed in on the admin site, can approve you.";
        return BestError.From(
            key ? "INVALID_API_KEY" : "NO_API_KEY",
            key
                ? $"That {AuthConstants.ApiKeyHeaderName} opens no administrator's lane: it was revoked or replaced, or it is an account's key, which opens only its account's route. To act as an administrator, register as their agent - {how}"
                : $"This is the administrators' lane and needs an administrator's agent key in the {AuthConstants.ApiKeyHeaderName} header, or the administrator's own session. Register as an administrator's agent - {how}",
            new { deviceAuthorizationUrl = device, tokenUrl = token, manifest = $"{origin}/.well-known/best/{Controllers.WellKnownController.AdminManifestId}" });
    }

    /// <summary>
    /// A 401 THAT SAYS HOW TO GET A KEY. An empty body is where a first-time agent stops: this names what the manifest
    /// declares, the device authorization endpoint (RFC 8628), so the next call is the right one, and says plainly that the
    /// agent cannot get a key by itself, because the person approving it once is the point.
    /// </summary>
    protected override async Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        var origin = $"{Request.Scheme}://{Request.Host}";
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers.WWWAuthenticate = $"ApiKey realm=\"windlet\", header=\"{AuthConstants.ApiKeyHeaderName}\"";
        Response.ContentType = "application/json";
        var key = Request.Headers.ContainsKey(AuthConstants.ApiKeyHeaderName);
        if (AdminLane.IsAdminRoute(Context, settings))
        {
            await Response.WriteAsJsonAsync(AdminChallenge(origin, key));
            return;
        }
        if (Context.Items.ContainsKey(AnotherAccountsKey))
        {
            await Response.WriteAsJsonAsync(BestError.From("NOT_A_MEMBER",
                $"That {AuthConstants.ApiKeyHeaderName} is good, but it opens its own account and the workspaces its person is in, and this is neither. If this is a workspace they were in, they are no longer, or it is closed: read list-workspaces on their own account's route for the ones they are in; one still open takes them back when its owner sends invite-member. Do NOT register again: the key still opens their own account."));
            return;
        }
        var device = $"{origin}{Controllers.DeviceAuthorizationController.DevicePath}";
        var token = $"{origin}{Controllers.BestAuthController.TokenPath}";
        var how = $"you need no browser of your own: POST {device} (the manifest's authentication.deviceAuthorizationUrl; RFC 8628, form-encoded: client_id = the name of your software, connection = the name the person gave this service, agent_label = what the person will read when asked to approve). It answers a link and a short code: show the person both, exactly as returned; they open the link, sign in - or sign up - on the website, and approve you; you collect the key by polling {token} (the manifest's authentication.tokenUrl) with grant_type=urn:ietf:params:oauth:grant-type:device_code and the device_code you were given. Signing in or signing up is THEIR act, on the website. You cannot obtain a key by yourself, and that is the point.";
        await Response.WriteAsJsonAsync(BestError.From(
            key ? "INVALID_API_KEY" : "NO_API_KEY",
            key
                ? $"That {AuthConstants.ApiKeyHeaderName} is no longer valid for this account: it was revoked, or the account was closed. An account holds up to {Windlet.Contracts.Model.Platform.Account.MaxAgentKeys} agent keys, and a new sign-in elsewhere cuts off none of them; a node's key that was revoked or replaced opens nothing either. Do NOT suggest a new account. Register yourself again - {how}"
                : $"This is an account's own surface and needs that account's key in the {AuthConstants.ApiKeyHeaderName} header, or the person's own session. If you hold none, register yourself as the person's agent - {how}",
            new
            {
                deviceAuthorizationUrl = device,
                tokenUrl = token,
                manifest = $"{origin}/.well-known/best",
                existingAccount = "A person who ALREADY has an account signs in on the activation page instead of signing up, approves you, and the key you receive belongs to their existing account."
            }));
    }
}

/// <summary>
/// A key that could not be checked (the account store did not answer) is a 503 with a retry, in place of the challenge: every
/// scheme of a route challenges in turn, so only the authorization step can answer it whole, before any of them says 401.
/// </summary>
public sealed class KeyStoreUnavailableResultHandler : IAuthorizationMiddlewareResultHandler
{
    private readonly AuthorizationMiddlewareResultHandler _default = new();

    public async Task HandleAsync(RequestDelegate next, HttpContext context, AuthorizationPolicy policy, PolicyAuthorizationResult authorizeResult)
    {
        if (authorizeResult.Challenged && context.Items.ContainsKey(ApiKeyAuthenticationHandler.StoreUnavailable))
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            context.Response.Headers.RetryAfter = "5";
            await context.Response.WriteAsJsonAsync(BestError.From("UNAVAILABLE",
                $"The {AuthConstants.ApiKeyHeaderName} could not be checked just now: the account store did not answer. Retry in a few seconds with the same key; the key is not the problem, so do not register again."));
            return;
        }
        await _default.HandleAsync(next, context, policy, authorizeResult);
    }
}

/// <summary>
/// The platform's own shared secret (<see cref="AppSettings.PlatformApiKey"/>): process managers, operators, the fake node's
/// script. Acts for any tenant (the filter's bypass). A non-matching key is NOT a failure of this scheme: it is most often an
/// account's key the ApiKey scheme validates a moment later.
/// </summary>
public class PlatformApiKeyAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    AppSettings settings)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "PlatformApiKey";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue(AuthConstants.ApiKeyHeaderName, out var extractedKey) || string.IsNullOrWhiteSpace(extractedKey))
            return Task.FromResult(AuthenticateResult.NoResult());
        if (string.IsNullOrWhiteSpace(settings.PlatformApiKey))
            return Task.FromResult(AuthenticateResult.NoResult());

        var supplied = SHA256.HashData(Encoding.UTF8.GetBytes(extractedKey.ToString()));
        var expected = SHA256.HashData(Encoding.UTF8.GetBytes(settings.PlatformApiKey));
        if (!CryptographicOperations.FixedTimeEquals(supplied, expected))
            return Task.FromResult(AuthenticateResult.NoResult());

        var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, "platform"), new Claim("AuthType", AuthTypes.PlatformApiKey)], Scheme.Name);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
    }
}

/// <summary>
/// The short-lived, read-scoped access token minted by the BEST 0.9.8 token exchange. Format:
/// <c>bt1.{base64url(payload)}.{base64url(HMACSHA256(payload))}</c> where payload is <c>{"t":"tenantId","exp":unixSeconds}</c>.
/// Self-contained and HMAC-signed: stateless validation, revocation by the short TTL.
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

    public static bool TryValidate(string token, string secret, DateTimeOffset now, out string tenantId)
    {
        tenantId = string.Empty;
        if (string.IsNullOrWhiteSpace(secret) || !token.StartsWith(Prefix, StringComparison.Ordinal)) return false;
        var parts = token[Prefix.Length..].Split('.');
        if (parts.Length != 2) return false;
        byte[] payload, signature;
        try
        {
            payload = FromBase64Url(parts[0]);
            signature = FromBase64Url(parts[1]);
        }
        catch (FormatException) { return false; }
        if (!CryptographicOperations.FixedTimeEquals(signature, Sign(payload, secret))) return false;
        Payload? parsed;
        try { parsed = System.Text.Json.JsonSerializer.Deserialize<Payload>(payload); }
        catch (System.Text.Json.JsonException) { return false; }
        if (parsed is null || string.IsNullOrWhiteSpace(parsed.t) || now.ToUnixTimeSeconds() >= parsed.exp) return false;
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
/// The exchange token from <c>Authorization: Bearer</c> or, the reason the exchange exists, the <c>access_token</c> query
/// parameter (RFC 6750 §2.3) for clients that cannot set headers. <c>AuthType=BestToken</c> is read-only by construction: the
/// command path refuses it.
/// </summary>
public class BestTokenAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    AppSettings settings)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "BestToken";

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
        if (fromQuery) Response.Headers.CacheControl = "no-store";

        var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, tenantId), new Claim("AuthType", AuthTypes.BestToken), new Claim("TenantId", tenantId)], Scheme.Name);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
    }
}
