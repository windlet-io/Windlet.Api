using Windlet.Contracts;

namespace Windlet.Tests;

/// <summary>
/// Windlet.Telemetry's logs and readings history, as one fake behind the seams the API publishes and reads through: logs
/// published (<see cref="ILogsBus"/>) are kept at once by account, order and seq, one sent twice kept once, and read back as the
/// telemetry store answers (<see cref="ITelemetryReader"/>); a device's readings are the test's (<see cref="Readings"/>), and
/// what each was asked is <see cref="Asked"/>. <see cref="Readable"/> off: every read fails.
/// </summary>
public sealed class FakeTelemetry : ILogsBus, ILogsFeed, IKeyUseBus, IKeyUsesFeed, IPlatformLogsFeed, INodeLogs, ITelemetryReader
{
    private readonly List<System.Threading.Channels.Channel<JobLogs>> _logReaders = [];

    /// <summary>The logs exchange read back: every order's logs published from the read on, as each host reads it.</summary>
    public bool IsOn { get; set; } = true;

    public Task<ILogsSubscription> OpenAsync(CancellationToken ct)
    {
        var channel = System.Threading.Channels.Channel.CreateUnbounded<JobLogs>();
        lock (_gate) _logReaders.Add(channel);
        return Task.FromResult<ILogsSubscription>(new LogsRead(this, channel));
    }

    private sealed class LogsRead(FakeTelemetry telemetry, System.Threading.Channels.Channel<JobLogs> channel) : ILogsSubscription
    {
        public System.Threading.Channels.ChannelReader<JobLogs> Logs => channel.Reader;

        public ValueTask DisposeAsync()
        {
            lock (telemetry._gate) telemetry._logReaders.Remove(channel);
            channel.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }

    private readonly List<System.Threading.Channels.Channel<IReadOnlyList<LogLine>>> _platformReaders = [];

    Task<IPlatformLogsSubscription> IPlatformLogsFeed.OpenAsync(CancellationToken ct)
    {
        var channel = System.Threading.Channels.Channel.CreateUnbounded<IReadOnlyList<LogLine>>();
        lock (_gate) _platformReaders.Add(channel);
        return Task.FromResult<IPlatformLogsSubscription>(new PlatformRead(this, channel));
    }

    private sealed class PlatformRead(FakeTelemetry telemetry, System.Threading.Channels.Channel<IReadOnlyList<LogLine>> channel) : IPlatformLogsSubscription
    {
        public System.Threading.Channels.ChannelReader<IReadOnlyList<LogLine>> Lines => channel.Reader;

        public ValueTask DisposeAsync()
        {
            lock (telemetry._gate) telemetry._platformReaders.Remove(channel);
            channel.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>What the log collector publishes on the platform logs exchange: an OTLP JSON export, read back as each host reads it.</summary>
    public void PublishPlatformLogs(string otlpJson)
    {
        var lines = Windlet.Bus.RabbitMq.RabbitMqPlatformLogsFeed.Read(System.Text.Encoding.UTF8.GetBytes(otlpJson));
        if (lines.Count == 0) return;
        lock (_gate) foreach (var reader in _platformReaders) reader.Writer.TryWrite(lines);
    }

    private readonly List<System.Threading.Channels.Channel<KeyUse>> _useReaders = [];

    Task<IKeyUsesSubscription> IKeyUsesFeed.OpenAsync(CancellationToken ct)
    {
        var channel = System.Threading.Channels.Channel.CreateUnbounded<KeyUse>();
        lock (_gate) _useReaders.Add(channel);
        return Task.FromResult<IKeyUsesSubscription>(new UsesRead(this, channel));
    }

    private sealed class UsesRead(FakeTelemetry telemetry, System.Threading.Channels.Channel<KeyUse> channel) : IKeyUsesSubscription
    {
        public System.Threading.Channels.ChannelReader<KeyUse> Uses => channel.Reader;

        public ValueTask DisposeAsync()
        {
            lock (telemetry._gate) telemetry._useReaders.Remove(channel);
            channel.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }

    private readonly Dictionary<(string Tenant, string Key), DateTime> _keyUses = [];
    private readonly Dictionary<(string Tenant, string Key), int> _keyUsesTold = [];

    public Task PublishAsync(string tenantId, string keyId, DateTime usedAt)
    {
        lock (_gate)
        {
            _keyUses[(tenantId, keyId)] = usedAt;
            _keyUsesTold[(tenantId, keyId)] = _keyUsesTold.GetValueOrDefault((tenantId, keyId)) + 1;
            foreach (var reader in _useReaders) reader.Writer.TryWrite(new KeyUse(tenantId, keyId, usedAt));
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
    private readonly SortedDictionary<(string Tenant, string Order, long Seq), LogChunk> _training = new();
    private readonly List<JobLogs> _published = [];

    public bool NodeLinesTaken { get; set; } = true;
    public List<(string Node, IReadOnlyList<NodeLogLine> Lines)> NodeLines { get; } = [];

    public Task<bool> TryKeepAsync(string node, IReadOnlyList<NodeLogLine> lines)
    {
        if (NodeLinesTaken) lock (_gate) NodeLines.Add((node, lines));
        // As the collector does with what OtlpNodeLogs sends it: a copy on the platform logs exchange.
        if (NodeLinesTaken) PublishPlatformLogs(Windlet.Services.Platform.OtlpNodeLogs.Body(node, lines).ToJsonString());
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
            foreach (var c in logs.Chunks) if (TrainingOf(c) is { } kept) _training.TryAdd((logs.TenantId, logs.Order, c.Seq), kept);
            foreach (var reader in _logReaders) reader.Writer.TryWrite(logs);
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

    /// <summary>What Windlet.Telemetry keeps of a chunk in its training stream: its whole training lines of out, or the run's last.</summary>
    private static LogChunk? TrainingOf(LogChunk chunk)
    {
        var lines = chunk.Stream != "out" ? [] : chunk.Text.Split('\n')[..^1].Select(l => l.EndsWith('\r') ? l[..^1] : l)
            .Where(l => l.StartsWith(Windlet.Services.Platform.TemplateContract.LinePrefix, StringComparison.Ordinal) && l.Length <= Windlet.Services.Platform.TemplateContract.LineMaxChars).ToArray();
        if (lines.Length == 0 && !chunk.Last) return null;
        return chunk with { Text = string.Concat(lines.Select(l => l + "\n")) };
    }

    /// <summary>Lets an order's logs go, as Windlet.Telemetry does past their days; its training lines stay.</summary>
    public void ForgetLogs(string order)
    {
        lock (_gate) foreach (var key in _chunks.Keys.Where(k => k.Order == order).ToList()) _chunks.Remove(key);
    }

    public Task<(bool Success, LogsPage Page)> TryGetTrainingAsync(string tenantId, string order, long after, int limit)
    {
        if (!Readable) return Task.FromResult((false, new LogsPage([], false, 0)));
        lock (_gate)
        {
            var run = _training.Where(c => c.Key.Tenant == tenantId && c.Key.Order == order).Select(c => c.Value).ToList();
            return Task.FromResult((true, new LogsPage(run.Where(c => c.Seq > after).Take(limit).ToList(), run.Any(c => c.Last), run.Count == 0 ? 0 : run.Max(c => c.DroppedBytes))));
        }
    }

    public Task<(bool Success, DeviceReadings? Readings)> TryGetDeviceReadingsAsync(string nodeId, string device, DateTime from, DateTime to, int points)
    {
        if (!Readable) return Task.FromResult<(bool, DeviceReadings?)>((false, null));
        lock (_gate) Asked.Add((nodeId, device, from, to, points));
        return Task.FromResult((true, Readings));
    }
}
