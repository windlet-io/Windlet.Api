using Windlet.Contracts;

namespace Windlet.Tests;

/// <summary>
/// Windlet.Telemetry's logs and readings history, as one fake behind the seams the API publishes and reads through: logs
/// published (<see cref="ILogsBus"/>) are kept at once by account, order and seq, one sent twice kept once, and read back as the
/// telemetry store answers (<see cref="ITelemetryReader"/>); a device's readings are the test's (<see cref="Readings"/>), and
/// what each was asked is <see cref="Asked"/>. <see cref="Readable"/> off: every read fails.
/// </summary>
public sealed class FakeTelemetry : ILogsBus, IKeyUseBus, INodeLogs, ITelemetryReader
{
    private readonly Dictionary<(string Tenant, string Key), DateTime> _keyUses = [];
    private readonly Dictionary<(string Tenant, string Key), int> _keyUsesTold = [];

    public Task PublishAsync(string tenantId, string keyId, DateTime usedAt)
    {
        lock (_gate)
        {
            _keyUses[(tenantId, keyId)] = usedAt;
            _keyUsesTold[(tenantId, keyId)] = _keyUsesTold.GetValueOrDefault((tenantId, keyId)) + 1;
        }
        return Task.CompletedTask;
    }

    /// <summary>How many times a key's use was told.</summary>
    public int KeyUsesOf(string tenantId, string keyId) { lock (_gate) return _keyUsesTold.GetValueOrDefault((tenantId, keyId)); }

    /// <summary>The read of keys' uses never answers.</summary>
    public bool KeyUsesStall { get; set; }
    public volatile bool KeyUsesReadCancelled;

    public Task<(bool Success, IReadOnlyDictionary<string, DateTime> Uses)> TryGetKeyUsesAsync(string tenantId, IReadOnlyCollection<string> keyIds, CancellationToken cancellationToken)
    {
        if (KeyUsesStall)
        {
            cancellationToken.Register(() => KeyUsesReadCancelled = true);
            return new TaskCompletionSource<(bool, IReadOnlyDictionary<string, DateTime>)>().Task;
        }
        lock (_gate)
            return Task.FromResult<(bool, IReadOnlyDictionary<string, DateTime>)>((Readable,
                Readable ? _keyUses.Where(u => u.Key.Tenant == tenantId && keyIds.Contains(u.Key.Key)).ToDictionary(u => u.Key.Key, u => u.Value) : new Dictionary<string, DateTime>()));
    }

    private readonly object _gate = new();
    private readonly SortedDictionary<(string Tenant, string Order, long Seq), LogChunk> _chunks = new();
    private readonly List<JobLogs> _published = [];

    public bool NodeLinesTaken { get; set; } = true;
    public List<(string Node, IReadOnlyList<NodeLogLine> Lines)> NodeLines { get; } = [];

    public Task<bool> TryKeepAsync(string node, IReadOnlyList<NodeLogLine> lines)
    {
        if (NodeLinesTaken) lock (_gate) NodeLines.Add((node, lines));
        return Task.FromResult(NodeLinesTaken);
    }

    public bool Readable { get; set; } = true;
    /// <summary>What a device's readings read, whatever window is asked.</summary>
    public DeviceReadings? Readings { get; set; }
    public List<(string NodeId, string Device, DateTime From, DateTime To, int Points)> Asked { get; } = [];
    public IReadOnlyList<JobLogs> Published { get { lock (_gate) return _published.ToList(); } }

    public Task PublishAsync(JobLogs logs)
    {
        lock (_gate)
        {
            _published.Add(logs);
            foreach (var c in logs.Chunks) _chunks.TryAdd((logs.TenantId, logs.Order, c.Seq), c);
        }
        return Task.CompletedTask;
    }

    public Task<(bool Success, LogsPage Page)> TryGetLogsAsync(string tenantId, string order, long after, bool fromEnd, int limit)
    {
        if (!Readable) return Task.FromResult((false, new LogsPage([], false, 0)));
        lock (_gate)
        {
            var run = _chunks.Where(c => c.Key.Tenant == tenantId && c.Key.Order == order).Select(c => c.Value).ToList();
            var lines = fromEnd ? run.TakeLast(limit).ToList() : run.Where(c => c.Seq > after).Take(limit).ToList();
            return Task.FromResult((true, new LogsPage(lines, run.Any(c => c.Last), run.Count == 0 ? 0 : run.Max(c => c.DroppedBytes))));
        }
    }

    public Task<(bool Success, DeviceReadings? Readings)> TryGetDeviceReadingsAsync(string nodeId, string device, DateTime from, DateTime to, int points)
    {
        if (!Readable) return Task.FromResult<(bool, DeviceReadings?)>((false, null));
        lock (_gate) Asked.Add((nodeId, device, from, to, points));
        return Task.FromResult((true, Readings));
    }
}
