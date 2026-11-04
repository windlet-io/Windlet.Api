using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Windlet.Contracts;
using Windlet.Contracts.Model;
using Windlet.Contracts.Model.Platform;

namespace Windlet.Services.Platform;

/// <summary>
/// An agent key's use, told at most once for a key in <see cref="AppSettings.KeyUseSeconds"/> and never in the request's way: telemetry,
/// so no event and no write of the read model comes of a request. A use that cannot be told is logged once when they stop and once
/// when they are back. What a host remembers goes when it restarts, which costs one more message.
/// </summary>
public sealed class KeyUses(IKeyUseBus bus, AppSettings settings, TimeProvider clock, ILogger<KeyUses> logger)
{
    private const int MostRemembered = 100_000;
    private readonly ConcurrentDictionary<(string Tenant, string Key), DateTime> _told = new();
    private volatile bool _failing;

    /// <summary>The task of the message told, for a test to wait on; completed when none was due.</summary>
    public Task Note(string tenantId, string keyHash)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var key = (Tenant: tenantId, Key: Account.UseIdOf(keyHash));
        var due = false;
        var every = TimeSpan.FromSeconds(Math.Max(1, settings.KeyUseSeconds));
        _told.AddOrUpdate(key, _ => { due = true; return now; }, (_, was) =>
        {
            due = now - was >= every;
            return due ? now : was;
        });
        if (!due) return Task.CompletedTask;
        if (_told.Count > MostRemembered) _told.Clear();
        return TellAsync(key.Tenant, key.Key, now);
    }

    private async Task TellAsync(string tenantId, string keyId, DateTime at)
    {
        await Task.Yield();
        try
        {
            await bus.PublishAsync(tenantId, keyId, at);
            if (_failing) logger.LogInformation("Keys' uses reach '{Exchange}' again", settings.KeyUsesExchange);
            _failing = false;
        }
        catch (Exception ex)
        {
            if (!_failing) logger.LogError("A key's use could not reach '{Exchange}': {Reason}", settings.KeyUsesExchange, ex.GetType().Name);
            _failing = true;
        }
    }
}
