using System.Security.Claims;
using Contracts.Model;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace Api.Baas.Auth;

/// <summary>
/// The signed-in person's own session on the tenant surface (2026-09-25). The studio assistant on the page acts as the person
/// who opened it: the Api host forwards the Hanko session it was called with, and this host gives it exactly the gates an
/// account key gets: the allow-list, the scopes, the payload tenant and the rate limit. The session IS the person, so no second
/// key is minted (one key per account stays). The Hanko user id is the tenant id, as on the Api host.
/// </summary>
public static class SessionAuthentication
{
    public const string SchemeName = "Session";

    public static AuthenticationBuilder AddSession(this AuthenticationBuilder builder, JwtSettings jwt)
    {
        builder.AddJwtBearer(SchemeName, options =>
        {
            options.MapInboundClaims = false;
            options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidIssuer = jwt.Issuer,
                ValidateAudience = true,
                // The setting lists every audience Hanko's sessions may carry, comma-separated (synion.io and sudio.io, Synion.Docs#110).
                ValidAudiences = jwt.Audience.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                ValidateLifetime = true,
                ValidateIssuerSigningKey = true
            };
            options.Events = new JwtBearerEvents
            {
                // Only a JWT is a session: the read-only bt1. token and the connector's syn1. Bearer belong to other schemes, and
                // a host without Hanko settings has no sessions at all.
                OnMessageReceived = context =>
                {
                    if (string.IsNullOrWhiteSpace(jwt.Issuer) || !context.Request.Headers.Authorization.ToString().StartsWith("Bearer eyJ", StringComparison.Ordinal))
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
                    identity.AddClaims([new Claim(ClaimTypes.Name, subject), new Claim("AuthType", SchemeName), new Claim("TenantId", subject)]);
                    return Task.CompletedTask;
                }
            };
        });
        builder.Services.AddSingleton(jwt);
        // A slow Hanko must never hold a request: its key set is read in the background, bounded by this client.
        builder.Services.AddHttpClient(HankoKeys.ClientName, client => client.Timeout = TimeSpan.FromSeconds(5));
        builder.Services.AddSingleton<HankoKeys>();
        builder.Services.AddSingleton<IHankoKeys>(sp => sp.GetRequiredService<HankoKeys>());
        // Read at start, so the first session after a restart finds the keys already there.
        builder.Services.AddHostedService(sp => new HankoKeysAtStart(sp.GetRequiredService<HankoKeys>()));
        builder.Services.AddOptions<JwtBearerOptions>(SchemeName).Configure<IHankoKeys>((options, keys) =>
            options.TokenValidationParameters.IssuerSigningKeyResolver = (_, _, kid, _) => keys.Get(kid));
        return builder;
    }
}

/// <summary>The keys Hanko signs sessions with.</summary>
public interface IHankoKeys
{
    IEnumerable<SecurityKey> Get(string? keyId);
}

/// <summary>
/// Hanko's signing keys, read once and kept. The studio assistant makes several BEST calls per turn with one session, so reading
/// the key set on every request (as a naive resolver would) is a request to Hanko per tool call. With keys in hand, a request is
/// answered from them and a refresh (every six hours, or for a key id not seen yet, at most once a minute) runs behind it; only
/// the sessions that find no keys at all, right after a start, wait for Hanko, and for no longer than the client's timeout.
/// </summary>
public sealed class HankoKeys(JwtSettings jwt, IHttpClientFactory http, ILogger<HankoKeys> logger) : IHankoKeys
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
        // With no keys at all, a session waits for the read that is running, the one started with the host included, as the
        // Synchroniser's handshake does (Synion.Docs#79): after a deploy the assistant's first calls come at once, and refusing them
        // during that read would answer every one of them 401. The client's timeout bounds that read, so nobody waits past it.
        if (keys.Count > 0 || refresh is null) return keys;
        try
        {
            refresh!.Wait(TimeSpan.FromSeconds(6));
        }
        catch (AggregateException)
        {
            // Logged by the refresh itself; the request fails validation and the next one tries again.
        }
        return _keys;
    }

    /// <summary>Starts a read of the key set unless one is running or one was tried in the last minute.</summary>
    public (Task? Refresh, bool Started) Refresh()
    {
        lock (_gate)
        {
            if (_refresh is { IsCompleted: false }) return (_refresh, false);
            if (DateTime.UtcNow - _triedAt < TimeSpan.FromMinutes(1)) return (null, false);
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
public sealed class HankoKeysAtStart(HankoKeys keys) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        keys.Refresh();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
