using System.Text.Json.Nodes;

namespace Windlet.Contracts;

/// <summary>
/// Where a node's readings go: telemetry, never a command and never an event. Published to the readings exchange, which
/// Windlet.Telemetry consumes into its index (each node's latest) and market-pm reads live, and which nobody waits on: a reading
/// that finds no consumer is gone, and the node's next one says the same.
/// </summary>
public interface IReadingsBus
{
    Task PublishAsync(NodeReadings readings);

    /// <summary>
    /// The edge's pulse on the same exchange: this host is up and takes readings. A reader of the exchange counts a node's silence
    /// only while the pulse is fresh, so an outage of the edge, when no node can report, never reads as every node gone silent.
    /// </summary>
    Task PublishPulseAsync(DateTime at);
}

/// <summary>
/// One report of a node's, as the edge received it: the node (its account, id and name), its driver and devices verbatim, when the
/// edge took it, the host memory the node's jobs share (null when it said none), the build it runs (null when it said none); and its link (Windlet.Ui#64): its network interface's nominal speed, and how fast it
/// downloaded from the platform's registry and when, which only an older build measured (each null when it said none); its free disk, and the most an
/// order's image may take on it (Windlet.Ui#62), each null when it said none; whether it drains to upgrade itself; the node's contract it
/// speaks, as the edge read it, whether the edge holds it from placement for it (Windlet.Ui#34: market-pm places by that, never by the
/// contract), the last build its installer put back (null when it said none), and whether it offers an order a network and a port (Windlet.Ui#104);
/// the orders it sets up to start, and the build the platform wants it on (windlet-io/Windlet.Ui#38), null when none is known.
/// </summary>
public sealed record NodeReadings(string TenantId, string NodeId, string Node, string? Driver, JsonArray Devices, DateTime ReceivedAt, long? HostMemoryBytes = null, string? Build = null,
    long? DownloadBytesPerSecond = null, DateTime? DownloadMeasuredAt = null, long? LinkMbps = null, long? FreeDiskBytes = null, long? ImageBoundBytes = null, bool Draining = false,
    int? Contract = null, bool Held = false, string? FailedBuild = null, bool JobNetwork = false, bool JobPort = false, bool JobLand = false, JsonArray? Fetching = null, long? ImageRoomBytes = null, JsonObject? Settings = null, JsonArray? Pulling = null, JsonArray? Starting = null, string? WantedBuild = null);

/// <summary>
/// Whether Windlet.Telemetry is keeping up: when it last said so, and whether it had read every reading the exchange held
/// then. A node silent in the telemetry is silent only while the telemetry itself is current.
/// </summary>
public sealed record TelemetryPulse(DateTime PulseAt, bool CaughtUp);
