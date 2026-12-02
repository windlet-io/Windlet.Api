namespace Windlet.Contracts;

/// <summary>
/// One piece of what an order's job wrote, as its node sent it: numbered from 0 in its run (one sent twice is kept once), its
/// output (<c>out</c> or <c>err</c>), when the node read it, its text, the bytes of the run the node dropped before it (past its
/// bound, or while the platform was slow), and whether it is the run's last.
/// </summary>
public sealed record LogChunk(long Seq, string Stream, DateTime At, string Text, long DroppedBytes, bool Last);

/// <summary>
/// One order's chunks since its node last sent, under the account that ordered the job: never the node's. Where they hold training
/// lines or the run's end, the days the platform keeps training lines (its setting jobs.training_days), which Windlet.Telemetry keeps them by.
/// </summary>
public sealed record JobLogs(string TenantId, string Order, IReadOnlyList<LogChunk> Chunks, int? TrainingDays = null);

/// <summary>
/// The jobs' logs on their own fan-out exchange (<see cref="Model.AppSettings.LogsExchange"/>), apart from the readings, so
/// nothing that reads the readings sees their volume: telemetry, never an event. Windlet.Telemetry keeps them.
/// </summary>
public interface ILogsBus
{
    Task PublishAsync(JobLogs logs);
}

/// <summary>
/// That an agent key was used, on its own fan-out exchange (<see cref="Model.AppSettings.KeyUsesExchange"/>): telemetry, never an
/// event nor a field of the read model. Windlet.Telemetry keeps it.
/// </summary>
public interface IKeyUseBus
{
    Task PublishAsync(string tenantId, string keyId, DateTime usedAt);
}

/// <summary>A page of an order's logs, its lines in order; whether the run's last chunk has landed; the most bytes its node said it dropped.</summary>
public sealed record LogsPage(IReadOnlyList<LogChunk> Lines, bool LastLanded, long DroppedBytes);

/// <summary>A reading's figure over a window: its mean and its highest, each null when no reading had it.</summary>
public sealed record Spread(double? Avg, double? Max);

/// <summary>One point of a device's series: the mean of its readings in the point's interval (the highest temperature).</summary>
public sealed record DevicePoint(DateTime At, double? UtilisationPct, double? MemoryUsedBytes, double? PowerW, double? TemperatureC);

/// <summary>
/// What one device read over a window: how many readings were kept, each figure's spread, its memory's total, the energy it used
/// (its count's rise across the window: null with fewer than two readings of it), and its series at <see cref="IntervalSeconds"/>.
/// </summary>
public sealed record DeviceReadings(long Kept, Spread UtilisationPct, Spread MemoryUsedBytes, double? MemoryTotalBytes, Spread PowerW, double? TemperatureMax,
    double? EnergyJ, int IntervalSeconds, IReadOnlyList<DevicePoint> Series);

/// <summary>
/// What Windlet.Telemetry keeps beside each node's latest: the jobs' logs and each device's readings over time, on the telemetry
/// store. Every method answers <c>(Success, value)</c>: Success=false means the store could not answer, never that there is none.
/// </summary>
public interface ITelemetryReader
{
    /// <summary>
    /// An order's lines of the account that ordered it: after <paramref name="after"/> in order, or with <paramref name="fromEnd"/>
    /// its last <paramref name="limit"/>. The last-landed and dropped figures are the whole run's.
    /// </summary>
    Task<(bool Success, LogsPage Page)> TryGetLogsAsync(string tenantId, string order, long after, bool fromEnd, int limit);

    /// <summary>
    /// An order's training lines of the account that ordered it, after <paramref name="after"/> in order: each chunk of its
    /// standard output that held windlet-training/1 lines, with only those, and its last chunk, kept by Windlet.Telemetry past its logs.
    /// </summary>
    Task<(bool Success, LogsPage Page)> TryGetTrainingAsync(string tenantId, string order, long after, int limit);

    /// <summary>When each of these keys of the account was last used, as far back as Windlet.Telemetry keeps it, by the id of its hash.</summary>
    Task<(bool Success, IReadOnlyDictionary<string, DateTime> Uses)> TryGetKeyUsesAsync(string tenantId, IReadOnlyCollection<string> keyIds, CancellationToken cancellationToken);

    /// <summary>A device's readings from <paramref name="from"/> to <paramref name="to"/>, in at most <paramref name="points"/> points.</summary>
    Task<(bool Success, DeviceReadings? Readings)> TryGetDeviceReadingsAsync(string nodeId, string device, DateTime from, DateTime to, int points);
}
