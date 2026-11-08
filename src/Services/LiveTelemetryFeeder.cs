using System.Collections.Concurrent;
using System.Globalization;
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
/// availability or memory, its host memory); told to the streams only when it differs. Every read waits
/// <see cref="Gather"/>, so a burst is one read. A fact asks for the platform index to be refreshed before the read (taken
/// atomically, so none is lost to a read already gathering): the Synchroniser told the fact once it had written it, but its write
/// waits for no refresh. A reading asks for a read <see cref="Settle"/> later and once more after <see cref="Confirm"/>, since
/// the telemetry index shows a write only after its refresh. Each reading is told to its node's own account as get-node shows it, and
/// told again after a menu read whose sizes it moves (spec#280). Each order's logs read back off the logs exchange are told to its
/// account as they land (spec#281), and each agent key's use read back off the key uses exchange to its account, the key named as
/// get-account names it, read only when a stream of the account listens here and the key's last was told a minute ago (spec#284). A read the store could not answer is never told, and is tried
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
    private readonly Dictionary<string, (string Offer, long? FreeDisk)> _offers = new(StringComparer.Ordinal);
    private volatile IReadOnlyDictionary<string, long> _held = new Dictionary<string, long>();
    private volatile IReadOnlyDictionary<string, IReadOnlyList<Order>> _running = new Dictionary<string, IReadOnlyList<Order>>();

    /// <summary>The live orders placed on a node as the last menu read found them, whose images hold its image room (spec#287).</summary>
    private volatile IReadOnlyList<Order> _placed = [];
    private readonly ConcurrentDictionary<string, NodeReadings> _nodes = new(StringComparer.Ordinal);
    private readonly Menu _shipped = menu;

    /// <summary>How long a node's latest readings are kept to be told again with a menu's sizes: past it, the node is long lost.</summary>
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
                var tries = Interlocked.Exchange(ref _refresh, 0);
                var refreshed = tries == 0;
                var again = false;
                try
                {
                    refreshed = refreshed || await market.RefreshAsync();
                    var (read, answer, open, held, shown, placed, mine) = await MenuQueries.TryReadAsync(_shipped, market, accounts, counts: true, open: true);
                    if (read)
                    {
                        _held = held;
                        _running = Running(placed);
                        _placed = placed;
                        _menu = shown;
                        live.TellMenu(answer, open!, clock.GetUtcNow().UtcDateTime, mine);
                        RetellNodes(shown, clock.GetUtcNow().UtcDateTime);
                    }
                    else
                    {
                        logger.LogWarning("The menu could not be read for the streams: read again in {Seconds} s", Reopen.TotalSeconds);
                        again = true;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "The menu could not be read for the streams: read again in {Seconds} s", Reopen.TotalSeconds);
                    again = true;
                }
                // The read after a failed refresh may miss the fact: the refresh is tried again, a few times at most, unless a fact
                // told meanwhile already asked for it afresh.
                if (!refreshed)
                {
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
                live.TellNodeReadings(r.TenantId, r.NodeId, Views.NodeReadingsView(r, _menu, _placed), r.ReceivedAt, clock.GetUtcNow().UtcDateTime);
                live.TellFetching(r, clock.GetUtcNow().UtcDateTime);
                if (_running.TryGetValue(r.NodeId, out var running)) live.TellOrderReadings(r, running, clock.GetUtcNow().UtcDateTime);
                if (!Offers(r)) continue;
                Again(Settle, ct);
                Again(Confirm, ct);
            }
        });
    }

    /// <summary>Each order's new log lines, read back off the logs exchange, told to its account as they land (spec#281).</summary>
    private async Task LogsAsync(CancellationToken ct)
    {
        if (!logs.IsOn) return;
        await ReadAsync("the logs exchange", ct, async () =>
        {
            await using var open = await logs.OpenAsync(ct);
            await foreach (var l in open.Logs.ReadAllAsync(ct)) live.TellOrderLogs(l, clock.GetUtcNow().UtcDateTime);
        });
    }

    /// <summary>The platform's own new log lines, read back off the platform logs exchange, told to the admin lane's streams (spec#281).</summary>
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
            await using var open = await facts.OpenAsync(AdminFeed.Tenant, null, ct);
            await foreach (var _ in open.Events.ReadAllAsync(ct)) Moved(fact: true);
            // Facts missed while it was closed may have moved the menu.
            Moved(fact: true);
        });
    }

    /// <summary>Tells each node's latest readings again with the sizes of the menu just read, to its own account, wherever they moved
    /// (spec#280); forgets the nodes not heard for <see cref="ForgetNode"/>.</summary>
    private void RetellNodes(Menu shown, DateTime now)
    {
        foreach (var (id, r) in _nodes)
        {
            if (now - DateTime.SpecifyKind(r.ReceivedAt, DateTimeKind.Utc) > ForgetNode)
            {
                if (_nodes.TryRemove(new KeyValuePair<string, NodeReadings>(id, r))) live.ForgetNode(id);
                continue;
            }
            live.TellNodeReadings(r.TenantId, id, Views.NodeReadingsView(r, shown, _placed), r.ReceivedAt, now, menuMoved: true);
        }
    }

    /// <summary>The started orders not yet ended, by the node they run on: whose device readings go to their account (spec#279).</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<Order>> Running(IEnumerable<Order> placed) => placed
        .Where(o => o.StartedAt is not null && o.EndedAt is null && o.NodeId is not null && o.Device is not null)
        .GroupBy(o => o.NodeId!, StringComparer.Ordinal)
        .ToDictionary(g => g.Key, g => (IReadOnlyList<Order>)g.ToList(), StringComparer.Ordinal);

    /// <summary>Marks the menu moved; a fact asks for the platform index to be refreshed before the read, <see cref="RefreshTries"/> times at most.</summary>
    private void Moved(bool fact = false)
    {
        if (fact) Volatile.Write(ref _refresh, RefreshTries);
        _moved.Writer.TryWrite(true);
    }

    /// <summary>Marks the menu moved once more after a while.</summary>
    private void Again(TimeSpan after, CancellationToken ct) =>
        _ = Task.Delay(after, clock, ct).ContinueWith(_ => Moved(), ct, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);

    /// <summary>
    /// Whether a node's readings change what it offers since its last: what the menu is read from, and nothing a reading moves every
    /// time, a device's name among it, since an offer matches a card by its name. Its free disk, the last and this one, counts as <see cref="Placement.Count"/> weighs it: by the jobs of each size and offer it
    /// holds after the disk the node's orders hold now (as the last read of the menu saw them; a fact that moves them is read
    /// anyway), and never more jobs than the node has devices, and by the steps <c>disk_most_bytes</c> is told in up to the most the
    /// menu sells, with what is held and without, and by whether it holds each size's disk with nothing held (<c>short_of</c>'s <c>disk</c>), so a disk that hovers
    /// where no count moves reads nothing again. Its room for images counts by the steps <c>image_most_bytes</c> is told in, for the same reason,
    /// and with its link by whether it meets each node floor of what the menu sells (spec#287), an order running on it holding its image room.
    /// </summary>
    private bool Offers(NodeReadings r)
    {
        var devices = r.Devices.Select(d => d is null ? "" : string.Join(",",
            d["id"]?.ToJsonString(), d["name"]?.ToJsonString(), d["availability"]?.ToJsonString(), d["memory"]?["total_bytes"]?.ToJsonString(), d["compute"]?.ToJsonString(), d["slicing"]?.ToJsonString()));
        var offer = string.Join("|", [r.HostMemoryBytes?.ToString() ?? "", r.JobNetwork.ToString(), r.JobPort.ToString(), r.JobLand.ToString(), (Placement.ImageMost(r.ImageBoundBytes, r.ImageRoomBytes) / MenuQueries.ImageMostStep)?.ToString(CultureInfo.InvariantCulture) ?? "", r.Draining.ToString(), r.Held.ToString(), .. devices]);
        var most = Placement.ImageMost(r.ImageBoundBytes, r.ImageRoomBytes);
        var running = _placed.Any(o => o.NodeId == r.NodeId);
        var floors = string.Concat(_menu.AllFloors.Where(s => s.ImageRoomFloorBytes is > 0 || s.DownloadFloorBytesPerSecond is > 0)
            .Select(s => Placement.HasImageRoom(most, running, s) && Placement.HasLink(r.DownloadBytesPerSecond, s) ? '+' : '-'));
        offer = $"{offer}|{floors}";
        var held = _held.GetValueOrDefault(r.NodeId);
        string Jobs(long? freeDisk) => string.Join("|", _menu.AllFloors.Where(s => s.DiskBytes is > 0).Select(s => freeDisk is { } free
            ? $"{Math.Min(r.Devices.Count, Math.Max(0, free - held) / s.DiskBytes!.Value).ToString(CultureInfo.InvariantCulture)}{(free < s.DiskBytes ? "-" : "+")}" : "")
            .Prepend(freeDisk is { } left ? $"{Math.Min(Math.Max(0, left - held), _menu.MaxDiskBytes ?? long.MaxValue) / MenuQueries.ImageMostStep}/{Math.Min(left, _menu.MaxDiskBytes ?? long.MaxValue) / MenuQueries.ImageMostStep}" : ""));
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
