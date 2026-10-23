using System.Text.Json.Nodes;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Windlet.Contracts.Model;
using Windlet.Contracts.Model.Platform;

namespace Windlet.Services.Platform;

/// <summary>
/// The market's clock: places queued orders on a node with room (a registered node that is up, else the platform's simulated
/// capacity after a moment), advances the simulated runs through pulling, running and ended, stops a job past its deadline,
/// and loses a node silent past the bound, failing the orders that ran on it. Every step is a fact on the account's stream.
/// </summary>
public sealed class Market(InMemoryPlatform platform, AppSettings settings, ILogger<Market> logger) : BackgroundService
{
    /// <summary>How many orders the simulated capacity runs at once, and the device memory it stands for.</summary>
    public const int SimulatedSlots = 2;
    public const long SimulatedMemoryBytes = 32L * 1024 * 1024 * 1024;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(Math.Max(20, settings.Fake.TickMilliseconds)));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try { Tick(DateTime.UtcNow); }
                catch (Exception ex) { logger.LogError(ex, "The market's tick failed"); }
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>One look at the orders and the nodes, at <paramref name="now"/>.</summary>
    public void Tick(DateTime now) => platform.Locked(() =>
    {
        LoseSilentNodes(now);
        PlaceQueued(now);
        AdvanceSimulated(now);
        StopOverdue(now);
    });

    private void LoseSilentNodes(DateTime now)
    {
        var bound = TimeSpan.FromSeconds(settings.Fake.NodeSilenceSeconds);
        foreach (var node in platform.Nodes().Where(n => n.State == NodeStates.Up && n.ObservedAt is { } at && now - at > bound).ToList())
        {
            node.State = NodeStates.Lost;
            platform.Events.Tell(node.AccountId, "NodeStateChanged", new JsonObject { ["node"] = node.Name, ["state"] = NodeStates.Lost }, node.Id, now);
            // An account's order never names its node, so the platform ends what ran there with the order's own terminal event.
            foreach (var order in platform.OrdersOn(node.Name).Where(o => o.IsLive && !o.Simulated).ToList())
                End(platform, order, OrderOutcomes.Lost, "the node that ran it was lost", now);
        }
    }

    private void PlaceQueued(DateTime now)
    {
        foreach (var order in platform.Orders().Where(o => o.Phase == OrderPhases.Queued && o.Node is null).ToList())
        {
            var size = platform.Menu.Find(order.Size);
            if (size is null) { End(platform, order, OrderOutcomes.Failed, "its size left the menu", now); continue; }
            if (FreeDevice(size, now) is { } placed)
            {
                Place(order, placed.Node.Name, placed.Device, size, now, simulated: false);
                continue;
            }
            if (now - order.QueuedAt >= TimeSpan.FromSeconds(settings.Fake.PlaceAfterSeconds) && SimulatedRoom(size))
                Place(order, PlatformCommands.SimulatedNode, "gpu-0", size, now, simulated: true);
        }
    }

    /// <summary>A registered node that is up, with a device whose memory holds the size and no live order on it.</summary>
    private (NodeRecord Node, string Device)? FreeDevice(Size size, DateTime now)
    {
        foreach (var node in platform.Nodes().Where(n => n.State == NodeStates.Up))
            foreach (var device in node.Devices.OfType<JsonObject>())
            {
                var id = BestEvents.Text(device, "id");
                if (id is null || !Fits(device, size)) continue;
                if (device["availability"] is JsonObject a && BestEvents.Text(a, "state") == "busy") continue;
                if (platform.OrdersOn(node.Name).Any(o => o.IsLive && string.Equals(o.Device, id, StringComparison.Ordinal))) continue;
                return (node, id);
            }
        return null;
    }

    /// <summary>Whether a reported device meets the size's floors: its memory, and the compute API it names.</summary>
    public static bool Fits(JsonObject device, Size size)
    {
        var total = device["memory"] is JsonObject m && m["total_bytes"] is JsonValue t && t.TryGetValue<long>(out var bytes) ? bytes : 0;
        if (total < size.MemoryBytes) return false;
        if (device["compute"] is not JsonArray apis) return true;
        return apis.OfType<JsonObject>().Any(c => string.Equals(BestEvents.Text(c, "api"), size.Compute.Api, StringComparison.OrdinalIgnoreCase));
    }

    public bool SimulatedRoom(Size size) =>
        size.MemoryBytes <= SimulatedMemoryBytes && platform.Orders().Count(o => o.Simulated && o.IsLive) < SimulatedSlots;

    /// <summary>Whether any device of the platform could ever hold the size, and whether one has room now: get-menu's offered and available_now.</summary>
    public (bool Offered, bool AvailableNow) Room(Size size) => platform.Locked(() =>
    {
        var realEver = platform.Nodes().Any(n => n.Devices.OfType<JsonObject>().Any(d => Fits(d, size)));
        var simulated = size.MemoryBytes <= SimulatedMemoryBytes;
        return (realEver || simulated, FreeDevice(size, DateTime.UtcNow) is not null || SimulatedRoom(size));
    });

    private void Place(Order order, string node, string device, Size size, DateTime now, bool simulated)
    {
        order.Node = node;
        order.Device = device;
        order.Simulated = simulated;
        order.PlacedAt = now;
        platform.Events.Tell(order.AccountId, "JobPlaced", new JsonObject
        {
            ["job"] = order.Id,
            ["order"] = order.Id,
            ["peer"] = node,
            ["device"] = device,
            ["image"] = order.Image,
            ["args"] = new JsonArray(order.Args.Select(a => (JsonNode)a).ToArray()),
            ["memory_bytes"] = size.MemoryBytes,
            ["size"] = order.Size,
            ["deadline_seconds"] = order.DeadlineSeconds,
            ["receipt"] = PlatformCommands.Receipt(order)
        }, order.Id, now);
    }

    private void AdvanceSimulated(DateTime now)
    {
        var step = TimeSpan.FromSeconds(settings.Fake.StepSeconds);
        foreach (var o in platform.Orders().Where(o => o.Simulated && o.IsLive).ToList())
        {
            var placed = o.PlacedAt ?? now;
            if (o.Phase == OrderPhases.Queued && now - placed >= step)
            {
                o.Phase = OrderPhases.Pulling;
                platform.Events.Tell(o.AccountId, "ImagePulling", new JsonObject { ["job"] = o.Id, ["peer"] = o.Node, ["image"] = o.Image, ["progress_pct"] = 0 }, o.Id, now);
            }
            else if (o.Phase == OrderPhases.Pulling && now - placed >= step + step)
            {
                platform.Events.Tell(o.AccountId, "ImagePulled", new JsonObject { ["job"] = o.Id, ["peer"] = o.Node, ["image"] = o.Image }, o.Id, now);
                o.Phase = OrderPhases.Running;
                o.StartedAt = now;
                o.Job = o.Id;
                platform.Events.Tell(o.AccountId, "JobStarted", new JsonObject
                {
                    ["job"] = o.Id, ["order"] = o.Id, ["peer"] = o.Node, ["device"] = o.Device, ["image"] = o.Image, ["receipt"] = PlatformCommands.Receipt(o)
                }, o.Id, now);
            }
            else if (o.Phase == OrderPhases.Running && o.StartedAt is { } started && now - started >= TimeSpan.FromSeconds(settings.Fake.JobSeconds))
            {
                End(platform, o, OrderOutcomes.Finished, null, now, exitCode: 0);
            }
        }
    }

    /// <summary>A job running past its deadline is stopped; a stop a real node never confirmed is ended here after a grace.</summary>
    private void StopOverdue(DateTime now)
    {
        foreach (var o in platform.Orders().Where(o => o.IsLive).ToList())
        {
            if (o.StoppingSince is { } since && now - since > TimeSpan.FromSeconds(30))
                End(platform, o, OrderOutcomes.Stopped, "stopped by its client; the node did not confirm in time", now);
            else if (o.StartedAt is { } started && o.DeadlineSeconds is { } deadline && now - started > TimeSpan.FromSeconds(deadline) && o.StoppingSince is null)
            {
                if (o.Simulated) End(platform, o, OrderOutcomes.Stopped, "past its deadline_seconds", now);
                else
                {
                    o.StoppingSince = now;
                    platform.Events.Tell(o.AccountId, "JobStopping", new JsonObject { ["job"] = o.Job ?? o.Id, ["order"] = o.Id, ["peer"] = o.Node, ["reason"] = "past its deadline_seconds" }, o.Id, now);
                }
            }
        }
    }

    /// <summary>Ends an order with its terminal event. Called under the platform's lock.</summary>
    public static void End(InMemoryPlatform platform, Order o, string outcome, string? reason, DateTime now, int? exitCode = null)
    {
        if (!o.IsLive) return;
        o.Phase = OrderPhases.Ended;
        o.EndedAt = now;
        o.Outcome = outcome;
        o.Reason = reason;
        var data = new JsonObject { ["job"] = o.Job ?? o.Id, ["order"] = o.Id, ["peer"] = o.Node };
        if (reason is not null) data["reason"] = reason;
        if (exitCode is { } code) data["exit_code"] = code;
        var type = outcome switch
        {
            OrderOutcomes.Finished => "JobFinished",
            OrderOutcomes.Stopped => "JobStopped",
            _ => "JobFailed"
        };
        platform.Events.Tell(o.AccountId, type, data, o.Id, now);
    }

    /// <summary>What a node's fact says of its order: the phase it moved to. Called under the platform's lock.</summary>
    public static void Apply(Order o, string type, JsonObject? data, DateTime at)
    {
        if (!o.IsLive) return;
        switch (type)
        {
            case "ImagePulling":
                if (o.Phase == OrderPhases.Queued) o.Phase = OrderPhases.Pulling;
                break;
            case "JobStarted":
                o.Phase = OrderPhases.Running;
                o.StartedAt ??= at;
                o.Job = data is not null ? BestEvents.Text(data, "job") ?? o.Id : o.Id;
                break;
            case "JobFinished":
                Close(o, OrderOutcomes.Finished, null, at);
                break;
            case "JobFailed":
                Close(o, OrderOutcomes.Failed, data is not null ? BestEvents.Text(data, "reason") : null, at);
                break;
            case "JobStopped":
                Close(o, OrderOutcomes.Stopped, data is not null ? BestEvents.Text(data, "reason") ?? "stopped by its client" : "stopped by its client", at);
                break;
        }
    }

    private static void Close(Order o, string outcome, string? reason, DateTime at)
    {
        o.Phase = OrderPhases.Ended;
        o.EndedAt = at;
        o.Outcome = outcome;
        o.Reason = reason;
    }
}
