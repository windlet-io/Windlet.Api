using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using Windlet.Contracts.Model;
using Windlet.Services;

namespace Windlet.Api.Auth;

/// <summary>
/// The signed-in person's own session on their account's surface: the UI's server forwards the Hanko session it was called with
/// as <c>Authorization: Bearer</c>, and this host gives it exactly the gates an account key gets (the allow-list, the scopes, the
/// payload tenant, the rate limit) plus what only a person may do (approve an agent, mint a key, register a node). The Hanko
/// user id (<c>sub</c>) IS the tenant id; the first call of a session creates the account (<see cref="PersonsDoor"/>).
///
/// An ADMINISTRATOR'S session comes from the administrators' Hanko project (<c>AdminJwtSettings</c>; none, no admin lane), every
/// person of which is an administrator: on the admin route (the platform tenant's) it opens the admin lane as the administrator
/// (<c>AuthType=AdminSession</c>, the <c>AdminId</c> claim, no tenant). A session of a project of their own opens nothing else,
/// never an account; on the local testbed their project is the people's, so a session there is a person's on any other route.
/// The route picks the lane.
///
/// Someone their company's directory signed in (Windlet.Ui#41) carries a session Windlet issued itself (<see cref="DirectoryKeys"/>): the same
/// person's surface, and the one a workspace connected to that directory opens to.
/// </summary>
public static class SessionAuthentication
{
    public const string SchemeName = "Session";

    public static AuthenticationBuilder AddSession(this AuthenticationBuilder builder, JwtSettings jwt, JwtSettings administrators, DirectoryKeys directory)
    {
        builder.AddJwtBearer(SchemeName, options =>
        {
            options.MapInboundClaims = false;
            options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidIssuers = new[] { jwt.Issuer, administrators.Issuer, directory.Enabled ? DirectorySession.Issuer : string.Empty }.Where(i => !string.IsNullOrWhiteSpace(i)).Distinct(StringComparer.Ordinal).ToArray(),
                ValidateAudience = true,
                ValidAudiences = Audiences(jwt).Concat(Audiences(administrators)).Concat(directory.Enabled ? [DirectorySession.Audience] : []).Distinct(StringComparer.Ordinal).ToArray(),
                ValidateLifetime = true,
                ValidateIssuerSigningKey = true
            };
            options.Events = new JwtBearerEvents
            {
                // Only a JWT is a session: the read-only bt1. token belongs to another scheme, and a host without Hanko settings has no sessions.
                OnMessageReceived = context =>
                {
                    if ((string.IsNullOrWhiteSpace(jwt.Issuer) && string.IsNullOrWhiteSpace(administrators.Issuer) && !directory.Enabled)
                        || !context.Request.Headers.Authorization.ToString().StartsWith("Bearer eyJ", StringComparison.Ordinal))
                        context.NoResult();
                    return Task.CompletedTask;
                },
                OnTokenValidated = context =>
                {
                    var subject = context.Principal?.FindFirst("sub")?.Value;
                    if (string.IsNullOrWhiteSpace(subject) || context.Principal!.Identity is not ClaimsIdentity identity)
                    {
                        context.Fail("The session names no one.");
                        return Task.CompletedTask;
                    }
                    var settings = context.HttpContext.RequestServices.GetRequiredService<AppSettings>();
                    var issuer = context.Principal.FindFirst("iss")?.Value;
                    var audiences = context.Principal.FindAll("aud").Select(c => c.Value).ToHashSet(StringComparer.Ordinal);
                    // Each project's sessions carry its own audience: a session is the project's whose issuer AND audience it carries.
                    bool From(JwtSettings project) => !string.IsNullOrWhiteSpace(project.Issuer) && string.Equals(issuer, project.Issuer, StringComparison.Ordinal)
                        && Audiences(project).Any(audiences.Contains);
                    if (From(administrators) && AdminLane.IsAdminRoute(context.HttpContext, settings) && settings.HasAdministrators)
                    {
                        // No TenantId: an administrator owns no account on this route. The lane is the claim the filters and the controller read.
                        identity.AddClaims([new Claim(ClaimTypes.Name, subject), new Claim("AuthType", AuthTypes.AdminSession), new Claim("AdminId", subject)]);
                        if (Email(context.Principal) is { } email) identity.AddClaim(new Claim("AdminEmail", email));
                        return Task.CompletedTask;
                    }
                    // Windlet's own session, for someone their company's directory signed in (Windlet.Ui#41): a person's, and never an administrator's.
                    var byDirectory = issuer == DirectorySession.Issuer && audiences.Contains(DirectorySession.Audience);
                    if (!byDirectory && !From(jwt))
                    {
                        context.Fail("An administrator's session opens the admin lane alone, never an account.");
                        return Task.CompletedTask;
                    }
                    identity.AddClaims([new Claim(ClaimTypes.Name, subject), new Claim("AuthType", AuthTypes.Session), new Claim("TenantId", subject)]);
                    return Task.CompletedTask;
                }
            };
        });
        builder.Services.AddSingleton(jwt);
        builder.Services.AddHttpClient(HankoKeys.ClientName, client => client.Timeout = TimeSpan.FromSeconds(5));
        builder.Services.AddSingleton(sp =>
        {
            HankoKeys Of(JwtSettings project) => new(project, sp.GetRequiredService<IHttpClientFactory>(), sp.GetRequiredService<ILogger<HankoKeys>>());
            return new HankoKeySets(Of(jwt), string.IsNullOrWhiteSpace(administrators.Issuer) || string.Equals(administrators.Issuer, jwt.Issuer, StringComparison.Ordinal) ? null : Of(administrators), administrators.Issuer);
        });
        builder.Services.AddSingleton<IHankoKeys>(sp => sp.GetRequiredService<HankoKeySets>());
        builder.Services.AddHostedService(sp => new HankoKeysAtStart(sp.GetRequiredService<HankoKeySets>()));
        builder.Services.AddOptions<JwtBearerOptions>(SchemeName).Configure<IHankoKeys>((options, keys) =>
            options.TokenValidationParameters.IssuerSigningKeyResolver = (_, token, kid, _) => token.Issuer == DirectorySession.Issuer ? directory.SessionKeys : keys.Get(token.Issuer, kid));
        return builder;
    }

    private static string[] Audiences(JwtSettings project) => project.Audience.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>The session's verified email, as Hanko puts it: a plain string, or an object with its <c>address</c>.</summary>
    private static string? Email(ClaimsPrincipal principal)
    {
        var raw = principal.FindFirst("email")?.Value;
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (!raw.TrimStart().StartsWith('{')) return raw;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(raw);
            return doc.RootElement.TryGetProperty("address", out var address) && address.ValueKind == System.Text.Json.JsonValueKind.String ? address.GetString() : null;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }
}

/// <summary>The keys Hanko signs sessions with, by the project (its issuer) that signed them.</summary>
public interface IHankoKeys
{
    IEnumerable<SecurityKey> Get(string? issuer, string? keyId);
}

/// <summary>The people's project's keys, and the administrators' when theirs is a project of its own.</summary>
public sealed class HankoKeySets(HankoKeys people, HankoKeys? administrators, string administratorsIssuer) : IHankoKeys
{
    public IEnumerable<SecurityKey> Get(string? issuer, string? keyId) =>
        administrators is not null && string.Equals(issuer, administratorsIssuer, StringComparison.Ordinal) ? administrators.Get(keyId) : people.Get(keyId);

    public void Refresh()
    {
        people.Refresh();
        administrators?.Refresh();
    }
}

/// <summary>
/// Hanko's signing keys, read once and kept: a request is answered from them and a refresh (every six hours, or for a key id
/// not seen yet, at most once a minute) runs behind it. Only the sessions that find no keys at all, right after a start, wait
/// for Hanko, and for no longer than the client's timeout.
/// </summary>
public sealed class HankoKeys(JwtSettings jwt, IHttpClientFactory http, ILogger<HankoKeys> logger)
{
    public const string ClientName = "hanko";

    private readonly object _gate = new();
    private volatile IList<SecurityKey> _keys = [];
    private DateTime _readAt = DateTime.MinValue;
    private DateTime _triedAt = DateTime.MinValue;
    private Task? _refresh;

    public IEnumerable<SecurityKey> Get(string? keyId)
    {
        var keys = _keys;
        var known = keys.Count > 0 && (keyId is null || keys.Any(k => k.KeyId == keyId));
        if (known && DateTime.UtcNow - _readAt < TimeSpan.FromHours(6)) return keys;
        var (refresh, _) = Refresh();
        if (keys.Count > 0 || refresh is null) return keys;
        try { refresh!.Wait(TimeSpan.FromSeconds(6)); }
        catch (AggregateException) { /* logged by the refresh; the request fails validation and the next one tries again */ }
        return _keys;
    }

    public (Task? Refresh, bool Started) Refresh()
    {
        lock (_gate)
        {
            if (_refresh is { IsCompleted: false }) return (_refresh, false);
            if (DateTime.UtcNow - _triedAt < TimeSpan.FromMinutes(1)) return (null, false);
            if (string.IsNullOrWhiteSpace(jwt.JwksEndpoint)) return (null, false);
            _triedAt = DateTime.UtcNow;
            return (_refresh = Task.Run(async () =>
            {
                try
                {
                    var body = await http.CreateClient(ClientName).GetStringAsync(jwt.JwksEndpoint);
                    _keys = new JsonWebKeySet(body).GetSigningKeys();
                    _readAt = DateTime.UtcNow;
                    logger.LogInformation("Hanko's signing keys read: {Count} from {JwksEndpoint}", _keys.Count, jwt.JwksEndpoint);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Hanko's signing keys could not be read from {JwksEndpoint}", jwt.JwksEndpoint);
                }
            }), true);
        }
    }
}

/// <summary>Starts the first read of Hanko's keys as the host starts, without holding the start up.</summary>
public sealed class HankoKeysAtStart(HankoKeySets keys) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        keys.Refresh();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
