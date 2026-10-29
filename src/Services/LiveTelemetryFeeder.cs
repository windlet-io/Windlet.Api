using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Windlet.Contracts;
using Windlet.Services.Platform;
using Windlet.Services.Queries;

namespace Windlet.Services;

/// <summary>
/// Feeds <see cref="LiveTelemetry"/> on this host. The readings exchange read back gives every node's readings to the admin lane;
/// the menu is read again (as get-menu reads it) after anything that may move it: a fact on the admin feed (an order placed or
/// ended, a node up, lost, opened or closed, on any account) or a reading that changes what a node offers (its devices, their
/// availability or memory, its host memory, its smallest size); told to the streams only when it differs. After a fact it is read
/// at once (a burst gathered over <see cref="Gather"/>), with the platform index refreshed first, since the Synchroniser told the
/// fact once it had written it but its write waits for no refresh. After a reading it is read <see cref="Settle"/> later and
/// once more after <see cref="Confirm"/>, since the telemetry index shows a write only after its refresh. A read the store could
/// not answer is never told, and is tried again after <see cref="Reopen"/>.
/// </summary>
public sealed class LiveTelemetryFeeder(LiveTelemetry live, IReadingsFeed readings, IEventFeed facts, Menu menu, IMarketStore market, TimeProvider clock, ILogger<LiveTelemetryFeeder> logger) : BackgroundService
{
    /// <summary>How long after a reading's change the menu is read again: Windlet.Telemetry takes a moment to keep it.</summary>
    public static TimeSpan Settle { get; set; } = TimeSpan.FromSeconds(1);
    /// <summary>How long a fact's read waits for the facts told with it, so a burst (queued, placed) is one read.</summary>
    public static TimeSpan Gather { get; set; } = TimeSpan.FromMilliseconds(100);
    /// <summary>How long a read that was interrupted, or a menu the store could not answer, waits before it is tried again.</summary>
    public static TimeSpan Reopen { get; set; } = TimeSpan.FromSeconds(5);
    /// <summary>How long after a reading's change the menu is read a second time: past the telemetry index's refresh (1 s).</summary>
    public static TimeSpan Confirm { get; set; } = TimeSpan.FromSeconds(3);

    private readonly Channel<bool> _moved = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private volatile bool _byReading;
    private readonly Dictionary<string, string> _offers = new(StringComparer.Ordinal);

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(MenuAsync(stoppingToken), ReadingsAsync(stoppingToken), FactsAsync(stoppingToken));

    private async Task MenuAsync(CancellationToken ct)
    {
        Moved();
        try
        {
            while (await _moved.Reader.WaitToReadAsync(ct))
            {
                var byReading = _byReading;
                await Task.Delay(byReading ? Settle : Gather, clock, ct);
                _byReading = false;
                _moved.Reader.TryRead(out _);
                try
                {
                    if (!byReading) await market.RefreshAsync();
                    var (read, answer) = await MenuQueries.TryReadAsync(menu, market);
                    if (read) live.TellMenu(answer, clock.GetUtcNow().UtcDateTime);
                    else
                    {
                        logger.LogWarning("The menu could not be read for the streams: read again in {Seconds} s", Reopen.TotalSeconds);
                        Again(Reopen, ct);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "The menu could not be read for the streams: read again in {Seconds} s", Reopen.TotalSeconds);
                    Again(Reopen, ct);
                }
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
                if (!Offers(r)) continue;
                Moved(byReading: true);
                Again(Confirm, ct);
            }
        });
    }

    private async Task FactsAsync(CancellationToken ct)
    {
        if (!facts.IsOn) return;
        await ReadAsync("the admin feed", ct, async () =>
        {
            await using var open = await facts.OpenAsync(AdminFeed.Tenant, null, ct);
            await foreach (var _ in open.Events.ReadAllAsync(ct)) Moved();
            // Facts missed while it was closed may have moved the menu.
            Moved();
        });
    }

    /// <summary>Marks the menu moved: by a reading, read after <see cref="Settle"/>; otherwise at once.</summary>
    private void Moved(bool byReading = false)
    {
        if (byReading) _byReading = true;
        _moved.Writer.TryWrite(true);
    }

    /// <summary>Marks the menu moved once more after a while.</summary>
    private void Again(TimeSpan after, CancellationToken ct) =>
        _ = Task.Delay(after, clock, ct).ContinueWith(_ => Moved(), ct, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);

    /// <summary>Whether a node's readings change what it offers since its last: what the menu is read from, and nothing a reading moves every time.</summary>
    private bool Offers(NodeReadings r)
    {
        var devices = r.Devices.Select(d => d is null ? "" : string.Join(",",
            d["id"]?.ToJsonString(), d["availability"]?.ToJsonString(), d["memory"]?["total_bytes"]?.ToJsonString(), d["compute"]?.ToJsonString(), d["slicing"]?.ToJsonString()));
        var offer = string.Join("|", [r.HostMemoryBytes?.ToString() ?? "", r.SmallestSize ?? "", .. devices]);
        if (_offers.TryGetValue(r.NodeId, out var was) && was == offer) return false;
        _offers[r.NodeId] = offer;
        return true;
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
