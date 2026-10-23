using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace Windlet.Contracts;

/// <summary>One event on an account's stream: a CloudEvent with its place in the stream as its id.</summary>
public sealed record ToldEvent(long Id, JsonObject Envelope);

/// <summary>An open reader of one account's events. Completes when the stream is interrupted: the reader opens it again from the last id it read.</summary>
public interface IEventSubscription : IAsyncDisposable
{
    ChannelReader<ToldEvent> Events { get; }
}

/// <summary>
/// The account's event stream: the facts of its orders and nodes, appended as they happen, kept so a reader resumes from the
/// id it last saw (Last-Event-ID). The spike keeps it in memory; a store that outlives the host takes its place behind this seam.
/// </summary>
public interface IEventFeed
{
    bool IsOn { get; }

    /// <summary>Reading when it returns: the account's events after <paramref name="after"/> (an id an earlier read gave), or from now on when null.</summary>
    Task<IEventSubscription> OpenAsync(string tenantId, long? after, CancellationToken ct);

    /// <summary>The newest events of the account, newest first, at most <paramref name="limit"/>.</summary>
    IReadOnlyList<ToldEvent> Newest(string tenantId, int limit);
}
