using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Windlet.Contracts;
using Windlet.Contracts.Model.Platform;

namespace Windlet.Services;

/// <summary>One open stream's share of the telemetry: the envelopes to write, oldest dropped when it falls behind.</summary>
public interface ILiveListener : IDisposable
{
    ChannelReader<JsonObject> Envelopes { get; }
}

/// <summary>
/// What an events stream carries besides the facts (Windlet.Ui#50, Windlet.Ui#57): telemetry, told live and never kept. The menu
/// goes on every account's stream (and the admin lane's), first as it stands when the stream opens and then each time it changes,
/// and on no stream without a credential (Windlet.Ui#234);
/// every node's readings go on the admin lane's, at most once a second a node; an order's inputs being fetched go on its account's
/// and the admin lane's, with each reading that names them; the device a started order runs on goes on that order's account's
/// alone, at most once a second an order, naming the order and never the node, the host or the device (Windlet.Ui#159); an account's own nodes'
/// readings go on its streams too, as get-node shows them, at most once a second a node (Windlet.Ui#160);
/// an order's new log lines go on its account's as they land (Windlet.Ui#161); an agent key's use goes on its account's, at most once a minute a
/// key (Windlet.Ui#164). None is a fact: none has an id, so a
/// Last-Event-ID stays the facts' place, and none is in GET /events.
/// </summary>
public sealed class LiveTelemetry
{
    public const string MenuType = "Menu";
    public const string ReadingsType = "NodeReadings";
    public const string OrderReadingsType = "OrderReadings";
    public const string OrderReadingsDescribed = "OrderReadings (telemetry, no id, at most once a second an order: the device a started order of the account runs on, as get-job-stats charts it: order, at, utilisation_pct, memory_used_bytes, memory_total_bytes, power_w, temperature_c, each null where the device reads none; never the node, the host or the device; get-job-stats reads its history)";
    public const string FetchingType = "InputsFetching";
    public const string FetchingDescribed = "InputsFetching (telemetry, no id, told with its node's readings while an order's node fetches its inputs: order, attempt (what it says stops at the next one), objects, objects_fetched, bytes, total_bytes (null when an input is in the account's own store, whose size is not known); nothing of the job runs yet, and its end is InputsFetched or the order's JobFailed)";
    public const string PullProgressType = "PullProgress";
    public const string PullProgressDescribed = "PullProgress (telemetry, no id, told with its node's readings while an order's node pulls its image: order, attempt, phase (downloading, or unpacking once every layer is downloaded; null from an older build), bytes (downloaded so far), total_bytes (what its layers download, as far as the engine has said them), total_final (false while a layer has not said its size, so total_bytes still grows), progress_pct (the share of the download and the unpacking done, of the layers said so far), bytes_per_second (of the download since the node's last reading; null while it unpacks) and seconds_left (null until total_final and a rate are known, and while it unpacks); at most once a second an order; its end is ImagePulled or the order's JobFailed)";
    public const string StartingType = "JobStarting";
    public const string StartingDescribed = "JobStarting (telemetry, no id, told with its node's readings once an order's image is there and until its job starts, while its inputs are not being fetched: order, attempt, step (disk: its disk is being made; network: its closed network; container: its container and card) and seconds (how long that step has taken so far); at most once a second an order; its end is JobStarted or the order's JobFailed)";
    public const string WaitingType = "JobWaiting";
    public const string WaitingDescribed = "JobWaiting (telemetry, no id, told when what a queued order waits for changes, also once a node gave it back and it is queued again: order, attempt, waits_for and gives_up_at, as get-order answers them; waits_for [] is an order a node could take now; told of the orders get-workloads lists; its end is JobPlaced or the order's JobFailed)";
    public const string MenuDescribed = "Menu (telemetry, no id: the menu as get-menu answers it, when the stream opens and each time it changes: the account's own cards (own_models), what each has free (devices_free, short_of, disk_most_bytes), or charged (Windlet.Ui#188, Windlet.Ui#234))";
    public const string ReadingsDescribed = "NodeReadings (telemetry, no id: a node's latest readings as get-fleet-node shows them, node_id, node, account, driver, build, host_memory_bytes, devices, download_bytes_per_second, download_measured_at, link_mbps, observed_at; at most once a second a node)";
    public const string OrderLogsType = "OrderLogs";
    public const string OrderLogsDescribed = "OrderLogs (telemetry, no id: new lines an order of the account's job wrote, as its node sent them, told as they land, each seq once: order, lines (each seq, stream, at, text, as get-job-logs reads them), dropped_bytes, the bytes of the run its node dropped so far, and last, true with the run's last line; a stream with 8 or more of them waiting is told instead lines [] and missed_through, the highest seq it missed; a stream that was away, or told missed_through, reads what it missed with get-job-logs after the last seq it holds)";
    public const string NodeReadingsDescribed = "NodeReadings (telemetry, no id, at most once a second a node: one of the account's own nodes' latest readings as get-node shows its node, correlated by the node's correlation_id, node (its name), driver, build, wanted_build (the released build: another than build is a node behind), observed_at, devices, host_memory_bytes, draining, job_network, job_port, job_land, contract, held, failed_build, image_bound_bytes, image_room_bytes, free_disk_bytes, download_bytes_per_second and download_measured_at (only from an older build, since nothing measures a download now) and settings_said (what it runs on of its settings, with what it refused and why, and whether a change waits for its orders: how a set-node-setting ends); never its state or status, which facts move, nor another account's node)";
    public const string PlatformLogsType = "PlatformLogs";
    public const string PlatformLogsDescribed = "PlatformLogs (telemetry, no id: new lines the platform's services and nodes logged, as the log collector sent them to the log store, told as they come: lines, each as list-log-lines answers it; a stream with 8 or more of them waiting is told instead lines [] and missed, true, so it reads list-log-lines again; a stream that was away reads what it missed with list-log-lines)";
    public const string WorkspacesType = "Workspaces";
    public const string WorkspacesDescribed = "Workspaces (telemetry, no id: the person's workspaces as list-workspaces answers them, workspaces, each with its machines and the work going on in it now, orders_queued, orders_running and machines_onboarding, told to the person's own streams, on their account's route or a workspace's, each time that work changes (a startup script that runs out unclaimed is no change told: the next one says it); a stream that opens reads list-workspaces, and so does one told WorkspaceChanged, which is how who is in a workspace moves)";
    public const string KeyUsedType = "KeyUsed";
    public const string KeyUsedDescribed = "KeyUsed (telemetry, no id, at most once a minute a key: one of the account's agent keys was used, key, its id as get-account's keys name it, and last_used_at; a node key's use is its node's NodeReadings observed_at)";
    private const int Held = 256;
    /// <summary>The most OrderLogs a stream may have waiting for an order's lines still to be told to it: a stream further behind is told only the highest seq it missed, and reads them with get-job-logs.</summary>
    public const int LogsBehind = 8;
    /// <summary>The most PlatformLogs a stream may have waiting: a stream further behind is told only that it missed lines, and reads them with list-log-lines.</summary>
    public const int PlatformLogsBehind = 8;
    /// <summary>The most seqs of one order remembered as told, the latest: a report sent again tells none of them twice.</summary>
    public const int LogsRemembered = 4096;

    /// <summary>The least time between two of one node's readings on the streams: a node may report every second, a page needs no more.</summary>
    public static TimeSpan ReadingsEvery { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>The least time between two of one key's uses on the streams, as get-account's last_used_at lags.</summary>
    public static TimeSpan KeyUseEvery { get; set; } = TimeSpan.FromMinutes(1);

    private readonly object _gate = new();
    private readonly List<Listener> _listeners = [];
    private readonly Dictionary<string, DateTime> _toldAt = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Type, string Order), DateTime> _stepToldAt = new();
    private readonly Dictionary<string, Dictionary<(string Order, int Attempt), string>> _waitsTold = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTime> _orderToldAt = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (DateTime At, string Text, DateTime Observed)> _nodeTold = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (DateTime At, HashSet<long> Seqs)> _logsTold = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Account, string Use), DateTime> _keyUseToldAt = new();
    private JsonObject? _menu;
    private string? _menuText;
    /// <summary>Each account's own menu (Windlet.Ui#170, Windlet.Ui#171): the cards on its own nodes, from the latest read, and the last told to its streams.</summary>
    private Func<string, object>? _mine;
    private readonly Dictionary<string, (string Text, JsonObject Envelope)> _accountMenus = new(StringComparer.Ordinal);

    /// <summary>A stream's share: the menu; on the admin lane every node's readings and every order's inputs being fetched; on an
    /// account's its own orders' inputs being fetched, their devices' readings and its own nodes' readings. The menu as it stands is its first envelope.</summary>
    public ILiveListener Listen(bool admin, string? account = null, string? person = null) => Add(new Listener(this, admin, account, person));

    private readonly Dictionary<string, string> _workspacesTold = new(StringComparer.Ordinal);

    /// <summary>The people whose streams listen on this host, on their own account's route or a workspace's: who Workspaces is read for.</summary>
    public IReadOnlyList<string> People()
    {
        lock (_gate) return _listeners.Where(l => !l.Admin && l.Person is not null).Select(l => l.Person!).Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>Tells a person's streams their workspaces (Windlet.Ui#240), as list-workspaces answers them, when they differ from the last
    /// told to that person; whether it was. Never kept past the person's last stream: one that opens reads list-workspaces.</summary>
    public bool TellWorkspaces(string person, object workspaces, DateTime now)
    {
        var data = new JsonObject { ["workspaces"] = JsonSerializer.SerializeToNode(workspaces) };
        var text = data.ToJsonString();
        lock (_gate)
        {
            var mine = _listeners.Where(l => !l.Admin && string.Equals(l.Person, person, StringComparison.Ordinal)).ToList();
            if (mine.Count == 0) return false;
            if (_workspacesTold.TryGetValue(person, out var told) && told == text) return false;
            _workspacesTold[person] = text;
            var envelope = Envelope(WorkspacesType, data, now);
            foreach (var l in mine) l.Channel.Writer.TryWrite((JsonObject)envelope.DeepClone());
            return true;
        }
    }

    private Listener Add(Listener listener)
    {
        lock (_gate)
        {
            if (MenuFor(listener, DateTime.UtcNow) is { } menu) listener.Channel.Writer.TryWrite((JsonObject)menu.DeepClone());
            _listeners.Add(listener);
        }
        return listener;
    }

    /// <summary>An account's own stream: signed in, on an account's route, not the admin lane's.</summary>
    private static bool OwnStream(Listener l) => !l.Admin && l.Account is not null;

    /// <summary>The menu a stream is told as it opens: the account's own (Windlet.Ui#170, Windlet.Ui#171) once a read gave one, else the signed-in one.</summary>
    private JsonObject? MenuFor(Listener listener, DateTime now)
    {
        if (_mine is null || !OwnStream(listener)) return _menu;
        if (!_accountMenus.TryGetValue(listener.Account!, out var told))
        {
            var data = JsonSerializer.SerializeToNode(_mine(listener.Account!)) ?? new JsonObject();
            told = (data.ToJsonString(), Envelope(MenuType, data, now));
            _accountMenus[listener.Account!] = told;
        }
        return told.Envelope;
    }

    /// <summary>Tells the menu to the signed-in streams when it differs from the last told to them; whether it was. With mine, each
    /// account's own stream is told its account's menu, with the cards on its own nodes (Windlet.Ui#171), and the admin lane's the menu with none.</summary>
    public bool TellMenu(object answer, DateTime now, Func<string, object>? mine = null)
    {
        var data = JsonSerializer.SerializeToNode(answer) ?? new JsonObject();
        var text = data.ToJsonString();
        lock (_gate)
        {
            var told = false;
            var wasMine = _mine is not null;
            _mine = mine;
            if (mine is null) _accountMenus.Clear();
            if (text != _menuText || wasMine != (mine is not null))
            {
                _menuText = text;
                _menu = Envelope(MenuType, data, now);
                foreach (var l in _listeners.Where(l => mine is null || !OwnStream(l))) l.Channel.Writer.TryWrite((JsonObject)_menu.DeepClone());
                told = true;
            }
            if (mine is not null)
            {
                var listening = _listeners.Where(OwnStream).Select(l => l.Account!).ToHashSet(StringComparer.Ordinal);
                // An account no stream listens for is read afresh when one opens, never from a menu an older read made.
                foreach (var gone in _accountMenus.Keys.Where(a => !listening.Contains(a)).ToList()) _accountMenus.Remove(gone);
                foreach (var account in listening)
                {
                    var own = JsonSerializer.SerializeToNode(mine(account)) ?? new JsonObject();
                    var ownText = own.ToJsonString();
                    if (_accountMenus.TryGetValue(account, out var was) && was.Text == ownText) continue;
                    var envelope = Envelope(MenuType, own, now);
                    _accountMenus[account] = (ownText, envelope);
                    foreach (var l in _listeners.Where(l => OwnStream(l) && l.Account == account)) l.Channel.Writer.TryWrite((JsonObject)envelope.DeepClone());
                    told = true;
                }
            }
            return told;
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
            }, now, r.NodeId);
            foreach (var l in _listeners.Where(l => l.Admin)) l.Channel.Writer.TryWrite((JsonObject)envelope.DeepClone());
            return true;
        }
    }

    /// <summary>
    /// Tells the readings of each device a started order runs on to that order's account's streams alone, at most once every
    /// <see cref="ReadingsEvery"/> an order, as get-job-stats' series has them, naming the order and never the node, the host or the
    /// device (Windlet.Ui#159). Never kept: a stream that opens later hears the next reading, and get-job-stats reads the history.
    /// </summary>
    public void TellOrderReadings(NodeReadings r, IReadOnlyList<Order> running, DateTime now)
    {
        foreach (var o in running)
        {
            if (o.Device is not { } id || !string.Equals(o.NodeId, r.NodeId, StringComparison.Ordinal)) continue;
            if (r.Devices.OfType<JsonObject>().FirstOrDefault(d => d["id"] is JsonValue v && v.TryGetValue<string>(out var s) && s == id) is not { } device) continue;
            long? total = Whole(device["memory"]?["total_bytes"]);
            long? free = Whole(device["memory"]?["free_bytes"]);
            var data = new JsonObject
            {
                ["order"] = o.Id,
                ["at"] = r.ReceivedAt.ToUniversalTime().ToString("O"),
                ["utilisation_pct"] = Number(device["utilisation_pct"]),
                ["memory_used_bytes"] = total is { } t && free is { } f && f <= t ? t - f : null,
                ["memory_total_bytes"] = total,
                ["power_w"] = Number(device["power_w"]),
                ["temperature_c"] = Number(device["temperature_c"])
            };
            lock (_gate)
            {
                if (_orderToldAt.TryGetValue(o.Id, out var at) && now - at < ReadingsEvery) continue;
                _orderToldAt[o.Id] = now;
                foreach (var key in _orderToldAt.Where(e => now - e.Value > Forget).Select(e => e.Key).ToList()) _orderToldAt.Remove(key);
                var envelope = Envelope(OrderReadingsType, data, now, o.Id);
                foreach (var l in _listeners.Where(l => !l.Admin && string.Equals(l.Account, o.AccountId, StringComparison.Ordinal)))
                    l.Channel.Writer.TryWrite((JsonObject)envelope.DeepClone());
            }
        }
    }

    /// <summary>
    /// Tells one of an account's own nodes' readings, as get-node shows them (<see cref="Platform.Views.NodeReadingsView"/>), to that
    /// account's streams alone (Windlet.Ui#160): a reading at most once every <see cref="ReadingsEvery"/> a node, never readings older than the
    /// last told. Never kept: a stream that opens later hears the next reading, and get-node reads the node as it stands. Whether it was told.
    /// </summary>
    public bool TellNodeReadings(string account, string nodeId, JsonObject view, DateTime observedAt, DateTime now)
    {
        var text = view.ToJsonString();
        lock (_gate)
        {
            if (_nodeTold.TryGetValue(nodeId, out var last) && (last.Text == text || observedAt < last.Observed || now - last.At < ReadingsEvery)) return false;
            _nodeTold[nodeId] = (now, text, observedAt);
            var envelope = Envelope(ReadingsType, view.DeepClone(), now, nodeId);
            foreach (var l in _listeners.Where(l => !l.Admin && string.Equals(l.Account, account, StringComparison.Ordinal)))
                l.Channel.Writer.TryWrite((JsonObject)envelope.DeepClone());
            return true;
        }
    }

    /// <summary>
    /// Tells an order's new log lines to that order's account's streams alone (Windlet.Ui#161), as get-job-logs reads them, with what its node
    /// dropped so far and whether the run's last line is among them; never the node. Each seq is told once, so a report its node sent
    /// again tells nothing more, and is remembered only where a stream hears the order. A stream with <see cref="LogsBehind"/> OrderLogs
    /// waiting is told instead no lines and missed_through, the highest seq it missed, so it reads them with get-job-logs. Never kept:
    /// a stream that was away reads what it missed with get-job-logs.
    /// </summary>
    public void TellOrderLogs(JobLogs logs, DateTime now)
    {
        if (logs.Chunks.Count == 0) return;
        lock (_gate)
        {
            var hearing = _listeners.Where(l => !l.Admin && string.Equals(l.Account, logs.TenantId, StringComparison.Ordinal)).ToList();
            if (hearing.Count == 0) return;
            foreach (var key in _logsTold.Where(e => now - e.Value.At > Forget).Select(e => e.Key).ToList()) _logsTold.Remove(key);
            if (!_logsTold.TryGetValue(logs.Order, out var told)) _logsTold[logs.Order] = told = (now, []);
            var fresh = logs.Chunks.Where(c => told.Seqs.Add(c.Seq)).OrderBy(c => c.Seq).ToList();
            _logsTold[logs.Order] = (now, told.Seqs);
            if (told.Seqs.Count > LogsRemembered)
            {
                var least = told.Seqs.Max() - LogsRemembered;
                told.Seqs.RemoveWhere(s => s <= least);
            }
            if (fresh.Count == 0) return;
            var dropped = logs.Chunks.Max(c => c.DroppedBytes);
            var last = logs.Chunks.Any(c => c.Last);
            JsonObject? full = null, missed = null;
            foreach (var l in hearing)
            {
                if (l.LogsWaiting < LogsBehind)
                    l.Write((JsonObject)(full ??= Envelope(OrderLogsType, new JsonObject
                    {
                        ["order"] = logs.Order,
                        ["lines"] = new JsonArray([.. fresh.Select(c => (JsonNode)new JsonObject { ["seq"] = c.Seq, ["stream"] = c.Stream, ["at"] = c.At.ToUniversalTime().ToString("O"), ["text"] = c.Text })]),
                        ["dropped_bytes"] = dropped,
                        ["last"] = last
                    }, now, logs.Order)).DeepClone());
                else
                    l.Write((JsonObject)(missed ??= Envelope(OrderLogsType, new JsonObject
                    {
                        ["order"] = logs.Order,
                        ["lines"] = new JsonArray(),
                        ["dropped_bytes"] = dropped,
                        ["last"] = last,
                        ["missed_through"] = fresh[^1].Seq
                    }, now, logs.Order)).DeepClone());
            }
        }
    }

    /// <summary>Whether a stream of the admin lane listens on this host, so the platform's new log lines are worth telling.</summary>
    public bool WantsPlatformLogs()
    {
        lock (_gate) return _listeners.Any(l => l.Admin);
    }

    /// <summary>
    /// Tells the platform's new log lines to the admin lane's streams alone (Windlet.Ui#161), each as list-log-lines answers it; never to an
    /// account's or the public surface's. A stream with <see cref="PlatformLogsBehind"/> PlatformLogs waiting is told instead no lines and
    /// missed, so it reads list-log-lines again. Never kept: a stream that was away reads what it missed with list-log-lines.
    /// </summary>
    public void TellPlatformLogs(IReadOnlyList<LogLine> lines, DateTime now)
    {
        if (lines.Count == 0) return;
        lock (_gate)
        {
            JsonObject? full = null, missed = null;
            foreach (var l in _listeners.Where(l => l.Admin))
            {
                if (l.PlatformLogsWaiting < PlatformLogsBehind)
                    l.Write((JsonObject)(full ??= Envelope(PlatformLogsType, new JsonObject
                    {
                        ["lines"] = JsonSerializer.SerializeToNode(lines.OrderBy(x => x.At).Select(Queries.LogQueries.ToWire).ToList())
                    }, now)).DeepClone());
                else
                    l.Write((JsonObject)(missed ??= Envelope(PlatformLogsType, new JsonObject { ["lines"] = new JsonArray(), ["missed"] = true }, now)).DeepClone());
            }
        }
    }

    /// <summary>Whether a key's use would be told: a stream of its account listens on this host, and the use is
    /// <see cref="KeyUseEvery"/> or more after the last one told of the key. Uses are compared by when they were used, as the host that
    /// saw them stamped them, never by when they arrived here, so a use published a minute after the last is told however the bus
    /// spaced their delivery. Asked before the account is read to name the key.</summary>
    public bool WantsKeyUse(string account, string useId, DateTime usedAt)
    {
        lock (_gate)
            return _listeners.Any(l => !l.Admin && string.Equals(l.Account, account, StringComparison.Ordinal))
                && !TooSoon(account, useId, usedAt);
    }

    private bool TooSoon(string account, string useId, DateTime usedAt) =>
        _keyUseToldAt.TryGetValue((account, useId), out var told) && usedAt - told < KeyUseEvery;

    /// <summary>
    /// Tells an agent key's use to its account's streams alone (Windlet.Ui#164), naming the key by its id as get-account does, at most once
    /// every <see cref="KeyUseEvery"/> of use a key (see <see cref="WantsKeyUse"/>). Never kept: a stream that opens later reads
    /// get-account. Whether it was told.
    /// </summary>
    public bool TellKeyUsed(string account, string useId, string keyId, DateTime usedAt, DateTime now)
    {
        lock (_gate)
        {
            if (TooSoon(account, useId, usedAt)) return false;
            foreach (var key in _keyUseToldAt.Where(e => now - e.Value > Forget).Select(e => e.Key).ToList()) _keyUseToldAt.Remove(key);
            _keyUseToldAt[(account, useId)] = usedAt;
            var envelope = Envelope(KeyUsedType, new JsonObject { ["key"] = keyId, ["last_used_at"] = usedAt.ToUniversalTime().ToString("O") }, now);
            foreach (var l in _listeners.Where(l => !l.Admin && string.Equals(l.Account, account, StringComparison.Ordinal)))
                l.Channel.Writer.TryWrite((JsonObject)envelope.DeepClone());
            return true;
        }
    }

    /// <summary>Forgets a node no longer heard of, so a node gone takes no room.</summary>
    public void ForgetNode(string nodeId)
    {
        lock (_gate) _nodeTold.Remove(nodeId);
    }

    /// <summary>How long an order is remembered after its last readings told, past which it no longer runs.</summary>
    private static readonly TimeSpan Forget = TimeSpan.FromMinutes(10);

    private static double? Number(JsonNode? node) =>
        node is JsonValue v && v.GetValueKind() == JsonValueKind.Number
        && double.TryParse(v.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d) ? d : null;

    private static long? Whole(JsonNode? node) =>
        node is JsonValue v && v.GetValueKind() == JsonValueKind.Number
        && long.TryParse(v.ToJsonString(), NumberStyles.None, CultureInfo.InvariantCulture, out var l) ? l : null;

    /// <summary>Tells each order's inputs being fetched to its account's streams and the admin lane's. Never kept: a stream that opens later hears the next reading.</summary>
    public void TellFetching(NodeReadings r, DateTime now) => TellSteps(FetchingType, r.Fetching, now);

    /// <summary>Tells each order's image being pulled to its account's streams and the admin lane's (Windlet.Ui#36).</summary>
    public void TellPulling(NodeReadings r, DateTime now) => TellSteps(PullProgressType, r.Pulling, now, data =>
        data["seconds_left"] = data["total_final"]?.GetValue<bool>() == true ? SecondsLeft(Whole(data["bytes"]), Whole(data["total_bytes"]), Whole(data["bytes_per_second"])) : null);

    /// <summary>Tells each order being set up to start to its account's streams and the admin lane's (windlet-io/Windlet.Ui#38).</summary>
    public void TellStarting(NodeReadings r, DateTime now) => TellSteps(StartingType, r.Starting, now);

    /// <summary>Tells how far each order of a reading is on its way to its start, at most once every <see cref="ReadingsEvery"/> an order and a type. Never kept.</summary>
    private void TellSteps(string type, JsonArray? entries, DateTime now, Action<JsonObject>? complete = null)
    {
        foreach (var entry in (entries ?? []).OfType<JsonObject>())
        {
            var data = (JsonObject)entry.DeepClone();
            var account = data["account"]?.GetValue<string>();
            data.Remove("account");
            complete?.Invoke(data);
            var order = data["order"]?.GetValue<string>() ?? string.Empty;
            var envelope = Envelope(type, data, now, order);
            lock (_gate)
            {
                if (_stepToldAt.TryGetValue((type, order), out var at) && now - at < ReadingsEvery) continue;
                foreach (var stale in _stepToldAt.Where(p => now - p.Value > TimeSpan.FromMinutes(1)).Select(p => p.Key).ToList()) _stepToldAt.Remove(stale);
                _stepToldAt[(type, order)] = now;
                foreach (var l in _listeners.Where(l => l.Admin || string.Equals(l.Account, account, StringComparison.Ordinal)))
                    l.Channel.Writer.TryWrite((JsonObject)envelope.DeepClone());
            }
        }
    }

    /// <summary>How many streams of an account listen on this host.</summary>
    internal int Listening(string account)
    {
        lock (_gate) return _listeners.Count(l => OwnStream(l) && l.Account == account);
    }

    /// <summary>The accounts whose streams listen on this host: whose queued orders' waits may be read for JobWaiting.</summary>
    public IReadOnlyList<string> Accounts()
    {
        lock (_gate) return _listeners.Where(OwnStream).Select(l => l.Account!).Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// Tells an account's streams what each of its queued orders waits for (windlet-io/Windlet.Ui#38), as get-order answers it, when it differs from
    /// the last told of that attempt; an attempt that waits for nothing is told only once it waited. Remembered while the order is queued
    /// and a stream of its account listens: one that opens reads the order once.
    /// </summary>
    public void TellWaiting(string account, IReadOnlyList<(string Order, int Attempt, IReadOnlyList<string> WaitsFor, DateTime? GivesUpAt)> queued, DateTime now)
    {
        lock (_gate)
        {
            // Its last stream may have gone while the orders were read: what nobody heard is never kept as told.
            if (!_listeners.Any(l => OwnStream(l) && l.Account == account)) return;
            var was = _waitsTold.GetValueOrDefault(account) ?? [];
            var told = new Dictionary<(string, int), string>();
            foreach (var o in queued)
            {
                var data = new JsonObject
                {
                    ["order"] = o.Order,
                    ["attempt"] = o.Attempt,
                    ["waits_for"] = new JsonArray([.. o.WaitsFor.Select(w => (JsonNode)w)]),
                    ["gives_up_at"] = o.GivesUpAt?.ToUniversalTime().ToString("O")
                };
                var text = data.ToJsonString();
                var before = was.GetValueOrDefault((o.Order, o.Attempt));
                if (before is null && o.WaitsFor.Count == 0) continue;
                told[(o.Order, o.Attempt)] = text;
                if (before == text) continue;
                var envelope = Envelope(WaitingType, data, now, o.Order);
                foreach (var l in _listeners.Where(l => OwnStream(l) && l.Account == account)) l.Channel.Writer.TryWrite((JsonObject)envelope.DeepClone());
            }
            if (told.Count == 0) _waitsTold.Remove(account);
            else _waitsTold[account] = told;
        }
    }

    /// <summary>The seconds a pull's download has left at its rate so far; null while no rate or no size is known, and once it is downloaded, while the engine unpacks it.</summary>
    public static long? SecondsLeft(long? bytes, long? total, long? rate) =>
        bytes is { } done && total is { } all && done < all && rate is > 0 ? (all - done) / rate.Value : null;

    /// <summary>One envelope of telemetry: no id, and the order or the node it is about as its correlationid, which a stream filtered to one carries it by.</summary>
    private static JsonObject Envelope(string type, JsonNode data, DateTime now, string? about = null)
    {
        var envelope = new JsonObject
        {
            ["specversion"] = "1.0",
            ["source"] = BestEvents.Source,
            ["type"] = type,
            ["datacontenttype"] = "application/json",
            ["time"] = now.ToUniversalTime().ToString("O"),
            ["data"] = data
        };
        if (about is not null) envelope["correlationid"] = about;
        return envelope;
    }

    private void Remove(Listener listener)
    {
        lock (_gate)
        {
            _listeners.Remove(listener);
            if (listener.Account is { } account && !_listeners.Any(l => OwnStream(l) && l.Account == account)) _waitsTold.Remove(account);
            // What a person was last told goes with their last stream: one that opens later reads list-workspaces, and is told the next change whatever was told before.
            if (listener.Person is { } person && !_listeners.Any(l => !l.Admin && string.Equals(l.Person, person, StringComparison.Ordinal))) _workspacesTold.Remove(person);
        }
        listener.Channel.Writer.TryComplete();
    }

    private sealed class Listener : ILiveListener
    {
        private readonly LiveTelemetry _live;
        private int _logsWaiting;
        private int _platformLogsWaiting;

        public Listener(LiveTelemetry live, bool admin, string? account, string? person)
        {
            _live = live;
            Admin = admin;
            Account = account;
            Person = person;
            Channel = System.Threading.Channels.Channel.CreateBounded<JsonObject>(
                new BoundedChannelOptions(Held) { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest }, Gone);
            Envelopes = new Counted(this, Channel.Reader);
        }

        public bool Admin { get; }
        public string? Account { get; }
        public string? Person { get; }
        public Channel<JsonObject> Channel { get; }
        public ChannelReader<JsonObject> Envelopes { get; }
        public int LogsWaiting => Volatile.Read(ref _logsWaiting);
        public int PlatformLogsWaiting => Volatile.Read(ref _platformLogsWaiting);
        public void Dispose() => _live.Remove(this);

        public void Write(JsonObject envelope)
        {
            switch (TypeOf(envelope))
            {
                case OrderLogsType: Interlocked.Increment(ref _logsWaiting); break;
                case PlatformLogsType: Interlocked.Increment(ref _platformLogsWaiting); break;
            }
            Channel.Writer.TryWrite(envelope);
        }

        public void Gone(JsonObject envelope)
        {
            switch (TypeOf(envelope))
            {
                case OrderLogsType: Interlocked.Decrement(ref _logsWaiting); break;
                case PlatformLogsType: Interlocked.Decrement(ref _platformLogsWaiting); break;
            }
        }

        private static string? TypeOf(JsonObject envelope) => envelope["type"] is JsonValue v && v.TryGetValue<string>(out var type) ? type : null;
    }

    private sealed class Counted(Listener listener, ChannelReader<JsonObject> inner) : ChannelReader<JsonObject>
    {
        public override bool CanCount => inner.CanCount;
        public override int Count => inner.Count;
        public override bool CanPeek => inner.CanPeek;
        public override Task Completion => inner.Completion;
        public override ValueTask<bool> WaitToReadAsync(CancellationToken cancellationToken = default) => inner.WaitToReadAsync(cancellationToken);
        public override bool TryPeek([System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out JsonObject item) => inner.TryPeek(out item);

        public override bool TryRead([System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out JsonObject item)
        {
            if (!inner.TryRead(out item)) return false;
            listener.Gone(item);
            return true;
        }
    }
}
