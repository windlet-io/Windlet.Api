using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Windlet.Contracts;

namespace Windlet.Services;

/// <summary>One open stream's share of the telemetry: the envelopes to write, oldest dropped when it falls behind.</summary>
public interface ILiveListener : IDisposable
{
    ChannelReader<JsonObject> Envelopes { get; }
}

/// <summary>
/// What an events stream carries besides the facts (behavioralstate/spec#151, #158): telemetry, told live and never kept. The menu
/// goes on every account's stream (and the admin lane's), first as it stands when the stream opens and then each time it changes;
/// every node's readings go on the admin lane's, at most once a second a node; an order's inputs being fetched go on its account's
/// and the admin lane's, with each reading that names them. None is a fact: none has an id, so a
/// Last-Event-ID stays the facts' place, and none is in GET /events.
/// </summary>
public sealed class LiveTelemetry
{
    public const string MenuType = "Menu";
    public const string ReadingsType = "NodeReadings";
    public const string FetchingType = "InputsFetching";
    public const string FetchingDescribed = "InputsFetching (telemetry, no id, told with its node's readings while an order's node fetches its inputs: order, attempt (what it says stops at the next one), objects, objects_fetched, bytes, total_bytes; nothing of the job runs yet, and its end is InputsFetched or the order's JobFailed)";
    public const string MenuDescribed = "Menu (telemetry, no id: the menu as get-menu answers it, when the stream opens and each time a size's, an offer's or a filter's offered, available_now, free_share, short_of, disk_most_bytes or image_most_bytes changes, or what job_network, job_port or job_land list (spec#251, #267); a stream is signed in, so it carries the counts)";
    public const string ReadingsDescribed = "NodeReadings (telemetry, no id: a node's latest readings as get-fleet-node shows them, node_id, node, account, driver, build, host_memory_bytes, devices, download_bytes_per_second, download_measured_at, link_mbps, observed_at; at most once a second a node)";
    private const int Held = 256;

    /// <summary>The least time between two of one node's readings on the streams: a node may report every second, a page needs no more.</summary>
    public static TimeSpan ReadingsEvery { get; set; } = TimeSpan.FromSeconds(1);

    private readonly object _gate = new();
    private readonly List<Listener> _listeners = [];
    private readonly Dictionary<string, DateTime> _toldAt = new(StringComparer.Ordinal);
    private JsonObject? _menu;
    private string? _menuText;

    /// <summary>A stream's share: the menu, and the readings too on the admin lane. The menu as it stands is its first envelope.</summary>
    public ILiveListener Listen(bool admin, string? account = null)
    {
        var listener = new Listener(this, admin, account);
        lock (_gate)
        {
            if (_menu is not null) listener.Channel.Writer.TryWrite((JsonObject)_menu.DeepClone());
            _listeners.Add(listener);
        }
        return listener;
    }

    /// <summary>Tells the menu to every stream when it differs from the last told; whether it did.</summary>
    public bool TellMenu(object answer, DateTime now)
    {
        var data = JsonSerializer.SerializeToNode(answer) ?? new JsonObject();
        var text = data.ToJsonString();
        lock (_gate)
        {
            if (text == _menuText) return false;
            _menuText = text;
            _menu = Envelope(MenuType, data, now);
            foreach (var l in _listeners) l.Channel.Writer.TryWrite((JsonObject)_menu.DeepClone());
            return true;
        }
    }

    /// <summary>Tells a node's readings to the admin lane's streams, unless the node's last were told less than <see cref="ReadingsEvery"/> ago.</summary>
    public bool TellReadings(NodeReadings r, DateTime now)
    {
        lock (_gate)
        {
            if (_toldAt.TryGetValue(r.NodeId, out var at) && now - at < ReadingsEvery) return false;
            _toldAt[r.NodeId] = now;
            var envelope = Envelope(ReadingsType, new JsonObject
            {
                ["node_id"] = r.NodeId,
                ["node"] = r.Node,
                ["account"] = r.TenantId,
                ["driver"] = r.Driver,
                ["build"] = r.Build,
                ["host_memory_bytes"] = r.HostMemoryBytes,
                ["devices"] = r.Devices.DeepClone(),
                ["download_bytes_per_second"] = r.DownloadBytesPerSecond,
                ["download_measured_at"] = r.DownloadMeasuredAt?.ToUniversalTime().ToString("O"),
                ["link_mbps"] = r.LinkMbps,
                ["observed_at"] = r.ReceivedAt.ToUniversalTime().ToString("O")
            }, now);
            foreach (var l in _listeners.Where(l => l.Admin)) l.Channel.Writer.TryWrite((JsonObject)envelope.DeepClone());
            return true;
        }
    }

    /// <summary>Tells each order's inputs being fetched to its account's streams and the admin lane's. Never kept: a stream that opens later hears the next reading.</summary>
    public void TellFetching(NodeReadings r, DateTime now)
    {
        foreach (var entry in (r.Fetching ?? []).OfType<JsonObject>())
        {
            var data = (JsonObject)entry.DeepClone();
            var account = data["account"]?.GetValue<string>();
            data.Remove("account");
            var envelope = Envelope(FetchingType, data, now);
            lock (_gate)
            {
                foreach (var l in _listeners.Where(l => l.Admin || string.Equals(l.Account, account, StringComparison.Ordinal)))
                    l.Channel.Writer.TryWrite((JsonObject)envelope.DeepClone());
            }
        }
    }

    private static JsonObject Envelope(string type, JsonNode data, DateTime now) => new()
    {
        ["specversion"] = "1.0",
        ["source"] = BestEvents.Source,
        ["type"] = type,
        ["datacontenttype"] = "application/json",
        ["time"] = now.ToUniversalTime().ToString("O"),
        ["data"] = data
    };

    private void Remove(Listener listener)
    {
        lock (_gate) _listeners.Remove(listener);
        listener.Channel.Writer.TryComplete();
    }

    private sealed class Listener(LiveTelemetry live, bool admin, string? account) : ILiveListener
    {
        public bool Admin { get; } = admin;
        public string? Account { get; } = account;
        public Channel<JsonObject> Channel { get; } = System.Threading.Channels.Channel.CreateBounded<JsonObject>(
            new BoundedChannelOptions(Held) { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest });
        public ChannelReader<JsonObject> Envelopes => Channel.Reader;
        public void Dispose() => live.Remove(this);
    }
}
