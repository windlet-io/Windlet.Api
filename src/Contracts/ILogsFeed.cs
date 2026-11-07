using System.Threading.Channels;

namespace Windlet.Contracts;

/// <summary>An open read of the logs exchange. Completes when it is interrupted: the reader opens it again, and reads from now on.</summary>
public interface ILogsSubscription : IAsyncDisposable
{
    ChannelReader<JobLogs> Logs { get; }
}

/// <summary>
/// The logs exchange read back live by this host (behavioralstate/spec#281): every order's logs as an edge published them, whichever
/// host took them, so an order's page open on this host follows lines another host took. Telemetry: read from now on, never
/// replayed; a line missed here is still kept by Windlet.Telemetry, and get-job-logs reads it.
/// </summary>
public interface ILogsFeed
{
    bool IsOn { get; }

    /// <summary>Reading when it returns: every order's logs published from now on.</summary>
    Task<ILogsSubscription> OpenAsync(CancellationToken ct);
}
