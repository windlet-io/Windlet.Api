using System.Text.Json.Nodes;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Windlet.Contracts.Model;
using Windlet.Contracts.Model.Platform;

namespace Windlet.Services.Platform;

/// <summary>
/// The market's clock: places queued orders on a node with room (a registered node that is up and holds a key, else the
/// platform's simulated capacity after a moment), advances the simulated runs through pulling, running and ended, stops a
/// job past its deadline, and loses a node silent past the bound, failing the orders that ran on it. Every step is a fact on
/// the ordering account's stream; what a node must act on (a placement, a stop) is told on the node's account's stream too,
/// since a node reads its own account's stream and may serve another account's order.
/// </summary>
public sealed class Market(InMemoryPlatform platform, AppSettings settings, ILogger<Market> logger) : BackgroundService
{
    /// <summary>How many orders the simulated capacity runs at once, and the device memory it stands for.</summary>
    public const int SimulatedSlots = 2;
    public const long SimulatedMemoryBytes = 32L * 1024 * 1024 * 1024;
    public const string SimulatedNodeId = "sim";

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
            foreach (var order in platform.OrdersOn(node.Id).Where(o => o.IsLive).ToList())
                End(platform, order, OrderOutcomes.Lost, "the node that ran it was lost", now);
        }
    }

    private void PlaceQueued(DateTime now)
    {
        foreach (var order in platform.Orders().Where(o => o.Phase == OrderPhases.Queued && o.NodeId is null).ToList())
        {
            var size = platform.Menu.Find(order.Size);
            if (size is null) { End(platform, order, OrderOutcomes.Failed, "its size left the menu", now); continue; }
            if (FreeDevice(size) is { } placed)
            {
                Place(order, placed.Node, placed.Device, size, now);
                continue;
            }
            if (now - order.QueuedAt >= TimeSpan.FromSeconds(settings.Fake.PlaceAfterSeconds) && SimulatedRoom(size))
                Place(order, null, "gpu-0", size, now);
        }
    }

    /// <summary>A registered node that is up and still holds a key, with a device that meets the size's floors, is free and runs no live order.</summary>
    private (NodeRecord Node, string Device)? FreeDevice(Size size)
    {
        foreach (var node in platform.Nodes().Where(n => n.State == NodeStates.Up && n.KeyHash is { Length: > 0 }))
            foreach (var device in node.Devices.OfType<JsonObject>())
            {
                var id = BestEvents.Text(device, "id");
                if (id is null || !Fits(device, size)) continue;
                if (device["availability"] is JsonObject a && BestEvents.Text(a, "state") == "busy") continue;
                if (platform.OrdersOn(node.Id).Any(o => o.IsLive && string.Equals(o.Device, id, StringComparison.Ordinal))) continue;
                return (node, id);
            }
        return null;
    }

    /// <summary>
    /// Whether a reported device meets the size's floors it can be held to: its memory, and the compute API at the size's version
    /// or newer. The host's memory and disk are not in a device's readings, so a size's host_memory_bytes and disk_bytes are not
    /// checked here; placement by them comes with the node's own report of them.
    /// </summary>
    public static bool Fits(JsonObject device, Size size)
    {
        var total = device["memory"] is JsonObject m && m["total_bytes"] is JsonValue t && t.TryGetValue<long>(out var bytes) ? bytes : 0;
        if (total < size.MemoryBytes) return false;
        if (device["compute"] is not JsonArray apis) return false;
        return apis.OfType<JsonObject>().Any(c =>
            string.Equals(BestEvents.Text(c, "api"), size.Compute.Api, StringComparison.OrdinalIgnoreCase)
            && VersionAtLeast(BestEvents.Text(c, "version"), size.Compute.Version));
    }

    /// <summary>Dotted numbers compared part by part: 13.0 is at least 12.8, 12 is not; a size that names no version takes any; a device that names none meets only that.</summary>
    public static bool VersionAtLeast(string? offered, string? wanted)
    {
        if (string.IsNullOrWhiteSpace(wanted)) return true;
        if (string.IsNullOrWhiteSpace(offered)) return false;
        var have = offered.Split('.').Select(p => int.TryParse(p, out var n) ? n : -1).ToArray();
        var need = wanted.Split('.').Select(p => int.TryParse(p, out var n) ? n : -1).ToArray();
        if (have.Any(n => n < 0) || need.Any(n => n < 0)) return false;
        for (var i = 0; i < Math.Max(have.Length, need.Length); i++)
        {
            var h = i < have.Length ? have[i] : 0;
            var n = i < need.Length ? need[i] : 0;
            if (h != n) return h > n;
        }
        return true;
    }

    public bool SimulatedRoom(Size size) =>
        size.MemoryBytes <= SimulatedMemoryBytes && platform.Orders().Count(o => o.Simulated && o.IsLive) < SimulatedSlots;

    /// <summary>Whether any device of the platform could ever hold the size, and whether one has room now: get-menu's offered and available_now.</summary>
    public (bool Offered, bool AvailableNow) Room(Size size) => platform.Locked(() =>
    {
        var realEver = platform.Nodes().Any(n => n.KeyHash is { Length: > 0 } && n.Devices.OfType<JsonObject>().Any(d => Fits(d, size)));
        var simulated = size.MemoryBytes <= SimulatedMemoryBytes;
        return (realEver || simulated, FreeDevice(size) is not null || SimulatedRoom(size));
    });

    private void Place(Order order, NodeRecord? node, string device, Size size, DateTime now)
    {
        order.Node = node?.Name ?? PlatformCommands.SimulatedNode;
        order.NodeId = node?.Id ?? SimulatedNodeId;
        order.Device = device;
        order.Simulated = node is null;
        order.PlacedAt = now;
        var placed = new JsonObject
        {
            ["job"] = order.Id,
            ["order"] = order.Id,
            ["peer"] = order.Node,
            ["device"] = device,
            ["image"] = order.Image,
            ["args"] = new JsonArray(order.Args.Select(a => (JsonNode)a).ToArray()),
            ["memory_bytes"] = size.MemoryBytes,
            ["size"] = order.Size,
            ["deadline_seconds"] = order.DeadlineSeconds,
            ["receipt"] = PlatformCommands.Receipt(order)
        };
        TellNode(order, node, "JobPlaced", placed, now);
    }

    /// <summary>
    /// A fact addressed to a node goes on the ordering account's stream; addressed by the node's id when the node is that account's
    /// own, else told a second time on the node's account, kept to the node's credential alone: the node's account's person and
    /// agent never read another account's order, its image or its arguments.
    /// </summary>
    public static void TellNode(InMemoryPlatform platform, Order order, NodeRecord? node, string type, JsonObject data, DateTime now)
    {
        var sameAccount = node is not null && string.Equals(node.AccountId, order.AccountId, StringComparison.Ordinal);
        platform.Events.Tell(order.AccountId, type, data, order.Id, now, node: sameAccount ? node!.Id : null);
        if (node is not null && !sameAccount)
            platform.Events.Tell(node.AccountId, type, (JsonObject)data.DeepClone(), order.Id, now, node: node.Id, nodeOnly: true);
    }

    private void TellNode(Order order, NodeRecord? node, string type, JsonObject data, DateTime now) => TellNode(platform, order, node, type, data, now);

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
                else AskToStop(platform, o, "past its deadline_seconds", now);
            }
        }
    }

    /// <summary>Asks the node to stop the job: JobStopping, addressed to it; its JobStopped ends the order. Called under the platform's lock.</summary>
    public static void AskToStop(InMemoryPlatform platform, Order o, string reason, DateTime now)
    {
        if (o.StoppingSince is not null) return;
        o.StoppingSince = now;
        TellNode(platform, o, o.NodeId is null ? null : platform.NodeById(o.NodeId), "JobStopping",
            new JsonObject { ["job"] = o.Job ?? o.Id, ["order"] = o.Id, ["peer"] = o.Node, ["reason"] = reason }, now);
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
        // The node that ran it hears the end too (a stop it never confirmed, its own loss): it stops what it still runs.
        TellNode(platform, o, o.Simulated || o.NodeId is null ? null : platform.NodeById(o.NodeId), type, data, now);
    }

    /// <summary>
    /// What a node's fact says of its order: the phase it moved to, timed by the platform's clock (a node's clock is its own, and
    /// the bill is the platform's). Called under the platform's lock.
    /// </summary>
    public static void Apply(Order o, string type, JsonObject? data, DateTime now)
    {
        if (!o.IsLive) return;
        switch (type)
        {
            case "ImagePulling":
                if (o.Phase == OrderPhases.Queued) o.Phase = OrderPhases.Pulling;
                break;
            case "JobStarted":
                o.Phase = OrderPhases.Running;
                o.StartedAt ??= now;
                o.Job = data is not null ? BestEvents.Text(data, "job") ?? o.Id : o.Id;
                break;
            case "JobFinished":
                Close(o, OrderOutcomes.Finished, null, now);
                break;
            case "JobFailed":
                Close(o, OrderOutcomes.Failed, data is not null ? BestEvents.Text(data, "reason") : null, now);
                break;
            case "JobStopped":
                Close(o, OrderOutcomes.Stopped, data is not null ? BestEvents.Text(data, "reason") ?? "stopped by its client" : "stopped by its client", now);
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
