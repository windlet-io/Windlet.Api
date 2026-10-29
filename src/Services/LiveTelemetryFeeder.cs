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
/// availability or memory, its host memory, its smallest size). It is read a little after the change, so the read model and
/// the telemetry have taken it, and at most once per <see cref="Settle"/>; told to the streams only when it differs. A reading's
/// change is read once more after <see cref="Confirm"/>, since the telemetry index shows a write only after its refresh; a read
/// the store could not answer is never told, and is tried again after <see cref="Reopen"/>.
/// </summary>
public sealed class LiveTelemetryFeeder(LiveTelemetry live, IReadingsFeed readings, IEventFeed facts, Menu menu, IMarketStore market, TimeProvider clock, ILogger<LiveTelemetryFeeder> logger) : BackgroundService
{
    /// <summary>How long after a change the menu is read again: the Synchroniser and Windlet.Telemetry take a moment to fold it.</summary>
    public static TimeSpan Settle { get; set; } = TimeSpan.FromSeconds(1);
    /// <summary>How long a read that was interrupted, or a menu the store could not answer, waits before it is tried again.</summary>
    public static TimeSpan Reopen { get; set; } = TimeSpan.FromSeconds(5);
    /// <summary>How long after a reading's change the menu is read a second time: past the telemetry index's refresh (1 s).</summary>
    public static TimeSpan Confirm { get; set; } = TimeSpan.FromSeconds(3);

    private readonly Channel<bool> _moved = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private readonly Dictionary<string, string> _offers = new(StringComparer.Ordinal);

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(MenuAsync(stoppingToken), ReadingsAsync(stoppingToken), FactsAsync(stoppingToken));

    private async Task MenuAsync(CancellationToken ct)
    {
        _moved.Writer.TryWrite(true);
        try
        {
            while (await _moved.Reader.WaitToReadAsync(ct))
            {
                await Task.Delay(Settle, clock, ct);
                _moved.Reader.TryRead(out _);
                try
                {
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
                _moved.Writer.TryWrite(true);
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
            await foreach (var _ in open.Events.ReadAllAsync(ct)) _moved.Writer.TryWrite(true);
            // Facts missed while it was closed may have moved the menu.
            _moved.Writer.TryWrite(true);
        });
    }

    /// <summary>Marks the menu moved once more after a while.</summary>
    private void Again(TimeSpan after, CancellationToken ct) =>
        _ = Task.Delay(after, clock, ct).ContinueWith(_ => _moved.Writer.TryWrite(true), ct, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);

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
