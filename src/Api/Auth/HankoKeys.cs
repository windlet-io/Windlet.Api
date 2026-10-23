using Contracts.Model;
using Microsoft.IdentityModel.Tokens;

namespace Api.Auth;

/// <summary>
/// Hanko's signing keys for the Api host, read once and kept (2026-10-07, Synion.Docs#5): the BaaS's way (Api.Baas/Auth/
/// SessionAuthentication.cs) and the Synchroniser's. Until now every signed-in request built an HttpClient and BLOCKED on Hanko's
/// key set, so each page read paid a round trip to Hanko and held a thread, and a slow Hanko stalled the studio. With keys in hand
/// a request is answered from them and a refresh (every six hours, or for a key id not seen yet, at most once a minute) runs behind
/// it; only the requests that find no keys at all, right after a start, wait for Hanko, and for no longer than the client's timeout.
/// </summary>
public sealed class HankoKeys(JwtSettings jwt, IHttpClientFactory http, ILogger<HankoKeys> logger, TimeProvider? clock = null)
{
    public const string ClientName = "hanko";

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly object _gate = new();
    private volatile IList<SecurityKey> _keys = [];
    private DateTimeOffset _readAt = DateTimeOffset.MinValue;
    private DateTimeOffset _triedAt = DateTimeOffset.MinValue;
    private Task? _refresh;

    public IEnumerable<SecurityKey> Get(string? keyId)
    {
        var keys = _keys;
        var known = keys.Count > 0 && (keyId is null || keys.Any(k => k.KeyId == keyId));
        if (known && _clock.GetUtcNow() - _readAt < TimeSpan.FromHours(6)) return keys;
        var (refresh, _) = Refresh();
        // With no keys at all, a request waits for the read that is running, the one started with the host included, as the
        // Synchroniser's handshake does (Copilot review): after a deploy the open pages read again at once, and refusing them during
        // that read would answer every one of them 401.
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
            var now = _clock.GetUtcNow();
            if (now - _triedAt < TimeSpan.FromMinutes(1)) return (null, false);
            _triedAt = now;
            return (_refresh = Task.Run(async () =>
            {
                try
                {
                    var body = await http.CreateClient(ClientName).GetStringAsync(jwt.JwksEndpoint);
                    _keys = new JsonWebKeySet(body).GetSigningKeys();
                    _readAt = _clock.GetUtcNow();
                    // One line per read (Synion.Docs#5): the pod log shows the keys read at start and again only on a refresh, never per request.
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
