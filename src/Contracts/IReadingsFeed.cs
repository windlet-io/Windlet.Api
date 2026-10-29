using System.Threading.Channels;

namespace Windlet.Contracts;

/// <summary>An open read of the readings exchange. Completes when it is interrupted: the reader opens it again, and reads from now on.</summary>
public interface IReadingsSubscription : IAsyncDisposable
{
    ChannelReader<NodeReadings> Readings { get; }
}

/// <summary>
/// The readings exchange read back live by this host (behavioralstate/spec#151): every node's readings as an edge published them,
/// whichever host took them, so a page open on this host follows a node another host heard. Telemetry: read from now on, never
/// replayed, and a reading missed is said again by the node's next one.
/// </summary>
public interface IReadingsFeed
{
    bool IsOn { get; }

    /// <summary>Reading when it returns: every reading published from now on.</summary>
    Task<IReadingsSubscription> OpenAsync(CancellationToken ct);
}
