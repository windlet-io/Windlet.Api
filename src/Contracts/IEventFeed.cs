using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace Windlet.Contracts;

/// <summary>One event on an account's stream: a CloudEvent with its place in the stream as its id.</summary>
public sealed record ToldEvent(long Id, JsonObject Envelope);

/// <summary>A read of the newest events stopped before the end of the stream, so what it held cannot be said to be all of them.</summary>
public sealed class EventsNotReadException(string message) : Exception(message);

/// <summary>An open reader of one account's events. Completes when the stream is interrupted: the reader opens it again from the last id it read.</summary>
public interface IEventSubscription : IAsyncDisposable
{
    ChannelReader<ToldEvent> Events { get; }
}

/// <summary>
/// The account's event stream: the facts of its orders and nodes, appended as they happen, kept so a reader resumes from the
/// id it last saw (Last-Event-ID). Windlet.Synchroniser appends it to a RabbitMQ stream (behavioralstate/spec#124), kept a day;
/// the API reads it behind this seam.
/// </summary>
public interface IEventFeed
{
    bool IsOn { get; }

    /// <summary>Reading when it returns: the account's events after <paramref name="after"/> (an id an earlier read gave), or from now on when null.</summary>
    Task<IEventSubscription> OpenAsync(string tenantId, long? after, CancellationToken ct);

    /// <summary>
    /// The newest events of the account the stream still keeps, newest first, at most <paramref name="limit"/>; with <paramref name="where"/>,
    /// the newest of those it accepts, the filter applied before the cut. A read that cannot reach the end of the stream throws
    /// <see cref="EventsNotReadException"/> and never answers as if the account were quiet.
    /// </summary>
    Task<IReadOnlyList<ToldEvent>> NewestAsync(string tenantId, int limit, CancellationToken ct, Func<JsonObject, bool>? where = null);
}

public static class AdminFeed
{
    /// <summary>
    /// The reserved tenant the admin feed is told to on the change stream (Windlet.Synchroniser's <c>AdminFeed</c>): every order fact
    /// and node change across accounts, read on the admin lane by an administrator's credential. Never an account's id.
    /// </summary>
    public const string Tenant = "admin-001";

    /// <summary>Whether a route's tenant is the feed's, as the Synchroniser reads a partition: trimmed and in lower case.</summary>
    public static bool Is(string? tenantId) => string.Equals(tenantId?.Trim(), Tenant, StringComparison.OrdinalIgnoreCase);
}
