using System.Text.Json.Nodes;
using System.Threading.Channels;
using Windlet.Contracts;

namespace Windlet.Services.Platform;

/// <summary>
/// Every account's event stream, in this host's memory: the facts of its orders and nodes, each with an id that is its place
/// in the stream (monotonic per account, opaque to the reader), kept so a reader resumes from the id it last saw. A real
/// platform keeps it in a log that outlives the host; the seam (<see cref="IEventFeed"/>) is the same.
/// </summary>
public sealed class AccountEventLog : IEventFeed
{
    /// <summary>How many events an account keeps: past it, the oldest go, and a reader whose Last-Event-ID is older than the oldest reads on from what is kept.</summary>
    public const int Kept = 10_000;

    private readonly object _gate = new();
    private readonly Dictionary<string, Log> _logs = new(StringComparer.Ordinal);

    public bool IsOn => true;

    /// <summary>
    /// Appends one of the platform's own facts to the account's stream. <paramref name="node"/> addresses it to one node (the
    /// node's id, as the CloudEvents extension <see cref="BestEvents.NodeAttribute"/>); <paramref name="nodeOnly"/> keeps it to
    /// that node's credential, for a copy told on the node's account about another account's order.
    /// </summary>
    public ToldEvent Tell(string tenantId, string type, JsonObject data, string? correlationId, DateTime? time = null, string source = BestEvents.Source, string? node = null, bool nodeOnly = false)
    {
        var envelope = new JsonObject
        {
            ["specversion"] = "1.0",
            ["source"] = source,
            ["type"] = type,
            ["datacontenttype"] = "application/json",
            ["time"] = (time ?? DateTime.UtcNow).ToString("O"),
            ["data"] = data
        };
        if (correlationId is not null) envelope["correlationid"] = correlationId;
        if (node is not null) envelope[BestEvents.NodeAttribute] = node;
        if (nodeOnly) envelope[BestEvents.AudienceAttribute] = BestEvents.NodeAudience;
        return Append(tenantId, envelope);
    }

    /// <summary>
    /// Re-tells a node's own fact on the account's stream, verbatim, under the order's correlation: the id becomes the stream's.
    /// <paramref name="node"/> addresses it to the node that told it, when that node reads this account's stream.
    /// </summary>
    public ToldEvent Retell(string tenantId, JsonObject fact, string correlationId, string? node = null)
    {
        var envelope = (JsonObject)fact.DeepClone();
        envelope["specversion"] = "1.0";
        envelope["correlationid"] = correlationId;
        envelope.Remove(BestEvents.AudienceAttribute);
        envelope.Remove(BestEvents.NodeAttribute);
        if (node is not null) envelope[BestEvents.NodeAttribute] = node;
        if (envelope["time"] is null) envelope["time"] = DateTime.UtcNow.ToString("O");
        return Append(tenantId, envelope);
    }

    private ToldEvent Append(string tenantId, JsonObject envelope)
    {
        lock (_gate)
        {
            var log = LogOf(tenantId);
            var id = log.Next++;
            envelope["id"] = id.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var told = new ToldEvent(id, envelope);
            log.Events.Add(told);
            if (log.Events.Count > Kept) log.Events.RemoveRange(0, log.Events.Count - Kept);
            foreach (var reader in log.Readers) reader.Writer.TryWrite(told);
            return told;
        }
    }

    public Task<IEventSubscription> OpenAsync(string tenantId, long? after, CancellationToken ct)
    {
        lock (_gate)
        {
            var log = LogOf(tenantId);
            var channel = Channel.CreateUnbounded<ToldEvent>(new UnboundedChannelOptions { SingleReader = true });
            if (after is { } from)
                foreach (var told in log.Events.Where(e => e.Id > from)) channel.Writer.TryWrite(told);
            log.Readers.Add(channel);
            return Task.FromResult<IEventSubscription>(new Subscription(this, tenantId, channel));
        }
    }

    public IReadOnlyList<ToldEvent> Newest(string tenantId, int limit)
    {
        lock (_gate)
            return _logs.TryGetValue(tenantId, out var log) ? log.Events.AsEnumerable().Reverse().Take(limit).ToList() : [];
    }

    /// <summary>Every event of the account, oldest first: for the tests and the fake node's checks.</summary>
    public IReadOnlyList<ToldEvent> All(string tenantId)
    {
        lock (_gate)
            return _logs.TryGetValue(tenantId, out var log) ? log.Events.ToList() : [];
    }

    private void Close(string tenantId, Channel<ToldEvent> channel)
    {
        lock (_gate)
            if (_logs.TryGetValue(tenantId, out var log)) log.Readers.Remove(channel);
        channel.Writer.TryComplete();
    }

    private Log LogOf(string tenantId)
    {
        if (!_logs.TryGetValue(tenantId, out var log)) _logs[tenantId] = log = new Log();
        return log;
    }

    private sealed class Log
    {
        public long Next = 1;
        public readonly List<ToldEvent> Events = [];
        public readonly List<Channel<ToldEvent>> Readers = [];
    }

    private sealed class Subscription(AccountEventLog log, string tenantId, Channel<ToldEvent> channel) : IEventSubscription
    {
        public ChannelReader<ToldEvent> Events => channel.Reader;

        public ValueTask DisposeAsync()
        {
            log.Close(tenantId, channel);
            return ValueTask.CompletedTask;
        }
    }
}
