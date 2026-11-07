using System.Threading.Channels;

namespace Windlet.Contracts;

/// <summary>An open read of the platform logs exchange: each message the log collector published, as the lines it holds. Completes when it is interrupted: the reader opens it again, and reads from now on.</summary>
public interface IPlatformLogsSubscription : IAsyncDisposable
{
    ChannelReader<IReadOnlyList<LogLine>> Lines { get; }
}

/// <summary>
/// The platform's own log lines read back live by this host (behavioralstate/spec#281): what every service of the platform logged,
/// and what its nodes sent of their own, as the log collector published a copy of them beside the log store, so the admin Logs page
/// follows new lines with no read again. Telemetry: read from now on, never replayed; a line missed here is still in the log store,
/// and list-log-lines reads it.
/// </summary>
public interface IPlatformLogsFeed
{
    bool IsOn { get; }

    /// <summary>Reading when it returns: every line the collector publishes from now on.</summary>
    Task<IPlatformLogsSubscription> OpenAsync(CancellationToken ct);
}
