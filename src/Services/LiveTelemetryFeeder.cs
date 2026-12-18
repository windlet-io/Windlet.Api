using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Windlet.Contracts;
using Windlet.Contracts.Model.Platform;
using Windlet.Services.Platform;
using Windlet.Services.Queries;

namespace Windlet.Services;

/// <summary>
/// Feeds <see cref="LiveTelemetry"/> on this host. The readings exchange read back gives every node's readings to the admin lane, and
/// the readings of the device each started order runs on to that order's account (the orders as the last menu read found them placed);
/// the menu is read again (as get-menu reads it) after anything that may move it: a fact on the admin feed (an order placed or
/// ended, a node up, lost, opened or closed, on any account) or a reading that changes what a node offers (its devices, their
/// availability or memory, its host memory, its free disk); told to the streams only when it differs. Every read waits
/// <see cref="Gather"/>, so a burst is one read. A fact asks for the platform index to be refreshed before the read (taken
/// atomically, so none is lost to a read already gathering): the Synchroniser told the fact once it had written it, but its write
/// waits for no refresh. A reading asks for a read <see cref="Settle"/> later and once more after <see cref="Confirm"/>, since
/// the telemetry index shows a write only after its refresh. Each reading is told to its node's own account as get-node shows it (Windlet.Ui#160). With the menu, what each queued order of an account listening here waits for is read and told when it changes (windlet-io/Windlet.Ui#38). Each order's logs read back off the logs exchange are told to its
/// account as they land (Windlet.Ui#161), and each agent key's use read back off the key uses exchange to its account, the key named as
/// get-account names it, read only when a stream of the account listens here and the key's last was told a minute ago (Windlet.Ui#164). A read the store could not answer is never told, and is tried
/// again after <see cref="Reopen"/>; so is a refresh that failed, by the next reads and at most <see cref="RefreshTries"/> times
/// a fact. Only a fact's read and those retries refresh, at most one a <see cref="Gather"/> per host.
/// </summary>
public sealed class LiveTelemetryFeeder(LiveTelemetry live, IReadingsFeed readings, ILogsFeed logs, IPlatformLogsFeed platformLogs, IKeyUsesFeed keyUses, IEventFeed facts, Menu menu, IMarketStore market, IAccountStore accounts, TimeProvider clock, ILogger<LiveTelemetryFeeder> logger) : BackgroundService
{
    /// <summary>How long after a reading's change the menu is read again: Windlet.Telemetry takes a moment to keep it.</summary>
    public static TimeSpan Settle { get; set; } = TimeSpan.FromSeconds(1);
    /// <summary>How long a read waits for the changes told with it, so a burst (queued, placed) is one read and one refresh.</summary>
    public static TimeSpan Gather { get; set; } = TimeSpan.FromMilliseconds(250);
    /// <summary>How long a read that was interrupted, or a menu the store could not answer, waits before it is tried again.</summary>
    public static TimeSpan Reopen { get; set; } = TimeSpan.FromSeconds(5);
    /// <summary>How long after a reading's change the menu is read a second time: past the telemetry index's refresh (1 s).</summary>
    public static TimeSpan Confirm { get; set; } = TimeSpan.FromSeconds(3);
    /// <summary>How many reads try a fact's refresh of the platform index before the read stands as it is: the retry a
    /// <see cref="Reopen"/> later, or a reading's read if one comes first.</summary>
    public const int RefreshTries = 3;

    private readonly Channel<bool> _moved = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private int _refresh;
    /// <summary>The accounts the facts since the last read concern (Windlet.Ui#242), and whether one named none, or facts may have been missed: then everyone listening is read.</summary>
    private readonly HashSet<string> _concerned = new(StringComparer.Ordinal);
    private bool _everyone;
    /// <summary>The accounts a reading moved since their waits were last read, or whose waits could not be read: with those concerned, whose queued orders are read.</summary>
    private readonly HashSet<string> _waited = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Offer, long? FreeDisk)> _offers = new(StringComparer.Ordinal);
    private volatile IReadOnlyDictionary<string, long> _held = new Dictionary<string, long>();
    private volatile IReadOnlyDictionary<string, IReadOnlyList<Order>> _running = new Dictionary<string, IReadOnlyList<Order>>();

    private readonly ConcurrentDictionary<string, NodeReadings> _nodes = new(StringComparer.Ordinal);
    private readonly Menu _shipped = menu;

    /// <summary>How long the streams remember a node's latest readings: past it, the node is long lost.</summary>
    public static TimeSpan ForgetNode { get; set; } = TimeSpan.FromMinutes(10);
    private volatile Menu _menu = menu;

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(MenuAsync(stoppingToken), ReadingsAsync(stoppingToken), LogsAsync(stoppingToken), PlatformLogsAsync(stoppingToken), KeyUsesAsync(stoppingToken), FactsAsync(stoppingToken));

    private async Task MenuAsync(CancellationToken ct)
    {
        Moved(fact: true);
        try
        {
            while (await _moved.Reader.WaitToReadAsync(ct))
            {
                await Task.Delay(Gather, clock, ct);
                // A change told after this is told again: its write finds the channel empty and asks for the next read.
                _moved.Reader.TryRead(out _);
                var (concerned, everyone) = Concerned();
                var tries = Interlocked.Exchange(ref _refresh, 0);
                // What a fact concerns is read only past a refresh: the fact that named it may not have asked for one yet.
                var refreshed = tries == 0 && concerned.Count == 0 && !everyone;
                var again = false;
                try
                {
                    refreshed = refreshed || await market.RefreshAsync();
                    var (read, answer, held, shown, placed, mine) = await MenuQueries.TryReadAsync(_shipped, market, accounts);
                    if (read)
                    {
                        _held = held;
                        _running = Running(placed);
                        _menu = shown;
                        live.TellMenu(answer, clock.GetUtcNow().UtcDateTime, mine);
                        ForgetNodes(clock.GetUtcNow().UtcDateTime);
                        var waitsTold = await TellWaitsAsync(concerned, everyone);
                        if (!await TellWorkspacesAsync(concerned, everyone) || !waitsTold)
                        {
                            Concern(concerned, everyone);
                            again = true;
                        }
                    }
                    else
                    {
                        logger.LogWarning("The menu could not be read for the streams: read again in {Seconds} s", Reopen.TotalSeconds);
                        Concern(concerned, everyone);
                        again = true;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "The menu could not be read for the streams: read again in {Seconds} s", Reopen.TotalSeconds);
                    Concern(concerned, everyone);
                    again = true;
                }
                // The read after a failed refresh may miss the fact: the refresh is tried again, a few times at most, unless a fact
                // told meanwhile already asked for it afresh.
                if (!refreshed)
                {
                    // Read from an index that may not hold the fact yet: what it concerned is read again with the retry.
                    Concern(concerned, everyone);
                    logger.LogWarning("The platform index could not be refreshed before the menu's read: {Left} more tries", tries - 1);
                    if (tries > 1 && Interlocked.CompareExchange(ref _refresh, tries - 1, 0) == 0) again = true;
                }
                if (again) Again(Reopen, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private async Task ReadingsAsync(CancellationToken ct)
    {
        if (!readings.IsOn) return;
        await ReadAsync("the readings exchange", ct, async () =>
        {
            await using var open = await readings.OpenAsync(ct);
            await foreach (var r in open.Readings.ReadAllAsync(ct))
            {
                live.TellReadings(r, clock.GetUtcNow().UtcDateTime);
                _nodes[r.NodeId] = r;
                live.TellNodeReadings(r.TenantId, r.NodeId, Views.NodeReadingsView(r), r.ReceivedAt, clock.GetUtcNow().UtcDateTime);
                live.TellFetching(r, clock.GetUtcNow().UtcDateTime);
                live.TellPulling(r, clock.GetUtcNow().UtcDateTime);
                live.TellStarting(r, clock.GetUtcNow().UtcDateTime);
                if (_running.TryGetValue(r.NodeId, out var running)) live.TellOrderReadings(r, running, clock.GetUtcNow().UtcDateTime);
                if (!Offers(r)) continue;
                Again(Settle, ct, r.TenantId);
                Again(Confirm, ct, r.TenantId);
            }
        });
    }

    /// <summary>Each order's new log lines, read back off the logs exchange, told to its account as they land (Windlet.Ui#161).</summary>
    private async Task LogsAsync(CancellationToken ct)
    {
        if (!logs.IsOn) return;
        await ReadAsync("the logs exchange", ct, async () =>
        {
            await using var open = await logs.OpenAsync(ct);
            await foreach (var l in open.Logs.ReadAllAsync(ct)) live.TellOrderLogs(l, clock.GetUtcNow().UtcDateTime);
        });
    }

    /// <summary>The platform's own new log lines, read back off the platform logs exchange, told to the admin lane's streams (Windlet.Ui#161).</summary>
    private async Task PlatformLogsAsync(CancellationToken ct)
    {
        if (!platformLogs.IsOn) return;
        await ReadAsync("the platform logs exchange", ct, async () =>
        {
            await using var open = await platformLogs.OpenAsync(ct);
            await foreach (var lines in open.Lines.ReadAllAsync(ct))
                if (live.WantsPlatformLogs()) live.TellPlatformLogs(lines, clock.GetUtcNow().UtcDateTime);
        });
    }

    private async Task KeyUsesAsync(CancellationToken ct)
    {
        if (!keyUses.IsOn) return;
        await ReadAsync("the key uses exchange", ct, async () =>
        {
            await using var open = await keyUses.OpenAsync(ct);
            await foreach (var u in open.Uses.ReadAllAsync(ct))
            {
                if (!live.WantsKeyUse(u.TenantId, u.KeyId, u.UsedAt)) continue;
                var (read, account) = await accounts.TryGetAccountAsync(u.TenantId);
                if (read && account?.AgentKeys.FirstOrDefault(k => Account.UseIdOf(k.Hash) == u.KeyId) is { } key)
                    live.TellKeyUsed(u.TenantId, u.KeyId, key.Id, u.UsedAt, clock.GetUtcNow().UtcDateTime);
            }
        });
    }

    private async Task FactsAsync(CancellationToken ct)
    {
        if (!facts.IsOn) return;
        await ReadAsync("the admin feed", ct, async () =>
        {
            // Facts told while it was not open, or while an open one was failing, may have moved the menu and anyone's workspaces.
            Concern([], everyone: true);
            await using var open = await facts.OpenAsync(AdminFeed.Tenant, null, ct);
            // Again once it reads: a read that ran while it opened took the mark, and a fact told meanwhile is not replayed.
            Concern([], everyone: true);
            Moved(fact: true);
            await foreach (var told in open.Events.ReadAllAsync(ct))
            {
                var account = told.Envelope["data"] is JsonObject data && data["account"] is JsonValue named && named.TryGetValue<string>(out var id) ? id : null;
                Concern(account is null ? [] : [account], everyone: account is null);
                Moved(fact: true);
            }
        });
    }

    /// <summary>Forgets the nodes not heard for <see cref="ForgetNode"/>, so a node gone takes no room in what the streams remember.</summary>
    private void ForgetNodes(DateTime now)
    {
        foreach (var (id, r) in _nodes)
            if (now - DateTime.SpecifyKind(r.ReceivedAt, DateTimeKind.Utc) > ForgetNode && _nodes.TryRemove(new KeyValuePair<string, NodeReadings>(id, r)))
                live.ForgetNode(id);
    }

    /// <summary>The started orders not yet ended, by the node they run on: whose device readings go to their account (Windlet.Ui#159).</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<Order>> Running(IEnumerable<Order> placed) => placed
        .Where(o => o.StartedAt is not null && o.EndedAt is null && o.NodeId is not null && o.Device is not null)
        .GroupBy(o => o.NodeId!, StringComparer.Ordinal)
        .ToDictionary(g => g.Key, g => (IReadOnlyList<Order>)g.ToList(), StringComparer.Ordinal);

    private void Concern(IReadOnlyCollection<string> accounts, bool everyone)
    {
        lock (_concerned)
        {
            _concerned.UnionWith(accounts);
            _everyone |= everyone;
        }
    }

    private (IReadOnlyCollection<string> Accounts, bool Everyone) Concerned()
    {
        lock (_concerned)
        {
            var taken = (_concerned.ToList(), _everyone);
            _concerned.Clear();
            _everyone = false;
            return taken;
        }
    }

    /// <summary>
    /// Tells the people listening whose workspaces the facts concern (Windlet.Ui#240, Windlet.Ui#242): the people of each account concerned who listen
    /// on this host, or everyone listening when a fact named no account; each workspace's work read once, whoever of its people listen.
    /// False when a read failed, so what it concerned is read again.
    /// </summary>
    private async Task<bool> TellWorkspacesAsync(IReadOnlyCollection<string> concerned, bool everyone)
    {
        var listening = live.People();
        if (listening.Count == 0 || (!everyone && concerned.Count == 0)) return true;
        var now = clock.GetUtcNow().UtcDateTime;
        var who = new HashSet<string>(everyone ? listening : [], StringComparer.Ordinal);
        var whole = true;
        if (!everyone)
            foreach (var account in concerned)
            {
                var (read, people) = await accounts.TryGetMembersAsync(account);
                whole &= read;
                who.UnionWith(people.Select(p => p.MemberId).Where(listening.Contains));
            }
        var work = new Dictionary<string, Task<WorkspaceQueries.Work?>>(StringComparer.Ordinal);
        Task<WorkspaceQueries.Work?> WorkIn(string workspace) => work.TryGetValue(workspace, out var read) ? read : work[workspace] = WorkspaceQueries.WorkAsync(market, workspace, now);
        foreach (var person in who)
        {
            if (await WorkspaceQueries.ReadAsync(accounts.TryGetMembershipsAsync, person, WorkIn) is { } workspaces) live.TellWorkspaces(person, workspaces, now);
            else whole = false;
        }
        return whole;
    }

    /// <summary>
    /// Tells the accounts listening on this host what their queued orders wait for (windlet-io/Windlet.Ui#38), as get-order answers it: those
    /// the facts concern and those whose own node's readings moved, since an account's orders wait for its own nodes alone. False when a
    /// read failed, so it is read again.
    /// </summary>
    private async Task<bool> TellWaitsAsync(IReadOnlyCollection<string> concerned, bool everyone)
    {
        HashSet<string> moved;
        lock (_waited)
        {
            moved = new HashSet<string>(_waited.Concat(concerned), StringComparer.Ordinal);
            _waited.Clear();
        }
        var whole = true;
        foreach (var account in live.Accounts().Where(a => everyone || moved.Contains(a)))
        {
            var (read, orders) = await market.TryGetOrdersAsync(account, OrderPhases.Queued, liveOnly: true, AccountQueries.MostWorkloads);
            var waits = read ? await AccountQueries.WaitsAsync(market, orders) : null;
            var queued = orders.Where(Views.Waiting).ToList();
            var bound = waits is null || queued.Count == 0 ? null : await AccountQueries.QueueWaitOf(accounts.TryGetPlatformSettingsAsync);
            if (waits is null || (queued.Count > 0 && bound is null))
            {
                Waited(account);
                whole = false;
                continue;
            }
            live.TellWaiting(account, [.. queued.Select(o => (o.Id, o.Attempt, waits[o.Id], Views.GivesUpAt(o, bound)))], clock.GetUtcNow().UtcDateTime);
        }
        return whole;
    }

    private void Waited(string account)
    {
        lock (_waited) _waited.Add(account);
    }

    /// <summary>Marks the menu moved; a fact asks for the platform index to be refreshed before the read, <see cref="RefreshTries"/> times at most.</summary>
    private void Moved(bool fact = false)
    {
        if (fact) Volatile.Write(ref _refresh, RefreshTries);
        _moved.Writer.TryWrite(true);
    }

    /// <summary>Marks the menu moved once more after a while, and with it the waits of the account whose node's readings moved it.</summary>
    private void Again(TimeSpan after, CancellationToken ct, string? account = null) =>
        _ = Task.Delay(after, clock, ct).ContinueWith(_ =>
        {
            if (account is not null) Waited(account);
            Moved();
        }, ct, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);

    /// <summary>
    /// Whether a node's readings change what its account's own_models says since its last (Windlet.Ui#171): what the menu is read from, and
    /// nothing a reading moves every time, a device's name among it, since own_models lists a card by its name. Its free disk, the last
    /// and this one, counts as <see cref="Placement.Count"/> weighs it: by the orders of market.own_disk_bytes it holds after the disk the
    /// node's orders hold now (as the last read of the menu saw them; a fact that moves them is read anyway), never more than the node has
    /// devices; by whether it holds one with nothing held (<c>short_of</c>'s <c>disk</c>); and by the steps of market.menu_step_bytes
    /// <c>disk_most_bytes</c> moves by, up to the most run-job takes, so a disk that hovers within a step reads nothing again.
    /// </summary>
    private bool Offers(NodeReadings r)
    {
        var devices = r.Devices.Select(d => d is null ? "" : string.Join(",",
            d["id"]?.ToJsonString(), d["name"]?.ToJsonString(), d["availability"]?.ToJsonString(), d["memory"]?["total_bytes"]?.ToJsonString(), d["compute"]?.ToJsonString(), d["slicing"]?.ToJsonString()));
        var offer = string.Join("|", [r.HostMemoryBytes?.ToString() ?? "", r.JobNetwork.ToString(), r.JobPort.ToString(), r.JobLand.ToString(), r.Draining.ToString(), r.Held.ToString(), .. devices]);
        var held = _held.GetValueOrDefault(r.NodeId);
        var own = _menu.OwnDiskBytes;
        string Jobs(long? freeDisk) => freeDisk is { } free
            ? string.Join("|", Math.Min(r.Devices.Count, Math.Max(0, free - held) / own).ToString(CultureInfo.InvariantCulture), free < own ? "-" : "+",
                _menu.Steps(Math.Min(Math.Max(0, free - held), _menu.MaxDiskBytes ?? long.MaxValue)).ToString(CultureInfo.InvariantCulture))
            : "";
        var same = _offers.TryGetValue(r.NodeId, out var was) && was.Offer == offer && Jobs(was.FreeDisk) == Jobs(r.FreeDiskBytes);
        _offers[r.NodeId] = (offer, r.FreeDiskBytes);
        return !same;
    }

    private async Task ReadAsync(string what, CancellationToken ct, Func<Task> read)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await read();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "The streams' telemetry lost {What}: opened again in {Seconds} s", what, Reopen.TotalSeconds);
            }
            try
            {
                await Task.Delay(Reopen, clock, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}
