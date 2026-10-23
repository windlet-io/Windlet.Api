using System.Threading.Channels;

namespace Services;

/// <summary>
/// A running job's readings for one account (Sudio.Docs#144): still waiting for a GPU, a studio setting up, still drawing, still
/// shooting. Never stored, so they have no place in the change stream: an agent hears them while its events stream is open, and a
/// reconnect never replays them. The seam the BEST events stream reads, with its adapter (the live hub's bridge) in the BaaS host.
/// </summary>
public interface ILiveReadings
{
    /// <summary>The account's readings from now on, or null when they cannot be followed here (no hub, or it is down): the stream goes
    /// on with the stored changes alone.</summary>
    Task<IReadingSubscription?> FollowAsync(string tenantId, CancellationToken ct);
}

public interface IReadingSubscription : IAsyncDisposable
{
    ChannelReader<ToldChange> Readings { get; }
}

/// <summary>No live hub configured: nothing is followed.</summary>
public sealed class NoLiveReadings : ILiveReadings
{
    public Task<IReadingSubscription?> FollowAsync(string tenantId, CancellationToken ct) => Task.FromResult<IReadingSubscription?>(null);
}
