using System.Text.Json.Nodes;
using Windlet.Contracts.Model.Platform;

namespace Windlet.Services.Platform;

/// <summary>
/// What get-menu's own_models says of a card, from its floors (<see cref="OwnCard"/>), read off the account's nodes the index holds: offered when some node holding a key has the floors' host memory in the pool its jobs share and a device that meets its floors, available now when such a device is on a node that is up
/// and neither draining to upgrade itself nor held for a contract below the platform's (Windlet.Ui#34), is free and runs no live order, and the node's pool, less the host memory floors of its live orders, still holds the floors'. The
/// same rules market-pm places by (Windlet.ProcessManagers, its Fit), on the nodes on the market (a node of the fleet once opened, one
/// registered on an account until closed); market-pm decides, this only answers the menu.
/// </summary>
public static class Placement
{
    /// <summary>Whether some node on the market gives the floors' host memory and has a device that meets them, up or not: what <see cref="ShortOf"/> answers for.</summary>
    public static bool Offered(Size size, IReadOnlyList<NodeRecord> keyedNodes) =>
        keyedNodes.Where(n => n.OnMarket && Gives(n, size)).Any(n => n.Devices.OfType<JsonObject>().Any(d => Fits(d, size)));

    /// <summary>
    /// Whether a node may ever be given an order of a size: on the market, holding a key and giving its host memory (<see cref="Gives"/>),
    /// with a device that meets its floors (up or not).
    /// </summary>
    public static bool Serves(NodeRecord node, Size size) =>
        node.OnMarket && node.KeyHash is not null && Gives(node, size) && node.Devices.OfType<JsonObject>().Any(d => Fits(d, size));

    /// <summary>
    /// Whether a node has the disk a size includes free, with nothing held (Windlet.Ui#153): what <see cref="ShortOf"/> counts as <see cref="ShortDisk"/>,
    /// and market-pm's Fit.HasDisk for an order of the size's own disk. A node that said no free disk is not held to it, as Fit does not hold it.
    /// </summary>
    public static bool HasDiskRoom(NodeRecord node, Size size) => size.DiskBytes is not > 0 || node.FreeDiskBytes is not { } free || free >= size.DiskBytes;

    /// <summary>
    /// Whether a node pulls an image of this size (Windlet.Ui#62): one that said no image bound pulls any; one that did, an image whose layers,
    /// as the platform's registry holds them, are not larger. The same as market-pm's Fit.
    /// </summary>
    public static bool HoldsImage(NodeRecord node, long? imageBytes) => imageBytes is not > 0 || node.ImageBoundBytes is not { } bound || bound >= imageBytes;

    /// <summary>
    /// What a node says when it had no room on its disk for the order (Windlet.Ui#14): Windlet.Node's NO_DISK_ROOM, the inputs' words an
    /// earlier node said for it too, and NO_ROOM, its engine's disk short of room for the image.
    /// </summary>
    public static readonly IReadOnlySet<string> DiskRoomReasons = new HashSet<string>(StringComparer.Ordinal)
    {
        "the node has no room for the order's disk", "its inputs need more disk than the node has free", "the node has no room for its image"
    };

    /// <summary>What a node says when the order's image unpacks past its image bound (Windlet.Node's IMAGE_LARGE).</summary>
    public const string ImageLargeReason = "its image is larger than the node allows";

    /// <summary>
    /// The image an order needs a node to pull (Windlet.Ui#16): its layers as the registry holds them, compressed, or, once a node gave it back
    /// because it unpacked past that node's image bound, more than the largest such bound, since a node with no larger bound fails it the same
    /// way. market-pm places by it (the market board's image_bytes) and waits_for says image while no node takes that much.
    /// </summary>
    public static long? ImageNeedBytes(Order order, IReadOnlyList<NodeRecord> nodes)
    {
        var refused = order.Attempts
            .Where(a => a.NodeId is not null && string.Equals(a.Reason, ImageLargeReason, StringComparison.Ordinal))
            .Select(a => nodes.FirstOrDefault(n => string.Equals(n.Id, a.NodeId, StringComparison.Ordinal))?.ImageBoundBytes)
            .OfType<long>()
            .ToList();
        return refused.Count == 0 ? order.ImageBytes : Math.Max(order.ImageBytes ?? 0, refused.Max() + 1);
    }

    /// <summary>
    /// Whether a node gives an order the network it asked for (Windlet.Ui#104): any node for an order that asked for none; for one that did, only a
    /// node whose readings said it offers one. A node that said nothing offers nothing. The same as market-pm's Fit.
    /// </summary>
    public static bool GivesNetwork(NodeRecord node, string? network) => network is null || node.JobNetwork;

    /// <summary>Whether a node gives an order the landing it asked for (Windlet.Ui#108): any node for an order that did not ask; for one that did, only a node whose readings said so. The same as market-pm's Fit.</summary>
    public static bool GivesLand(NodeRecord node, bool land) => !land || node.JobLand;

    /// <summary>
    /// Whether a node gives an order the port it asked for (Windlet.Ui#104): any node for an order that asked for none; for one that did, only a
    /// node whose readings said it offers ports, which it says while it holds its tunnel to the gateway. A node that said nothing offers none.
    /// The same as market-pm's Fit.
    /// </summary>
    public static bool GivesPort(NodeRecord node, int? port) => port is null || node.JobPort;

    /// <summary>
    /// How much room a card's floors have now, what own_models' devices_free is made of (Windlet.Ui#80): the devices that serve
    /// them, on the nodes on the market that are up, and of those the ones that could start an order at once, as market-pm places. A free
    /// device is not busy with its owner and runs no live order, and its node's host memory and disk, less what its live orders hold,
    /// still hold one more of the size: two free cards on a node whose pool holds one more job are one free.
    /// </summary>
    public static (int Devices, int Free) Count(Size size, IReadOnlyList<NodeRecord> keyedNodes, IReadOnlyList<Order> livePlaced, IReadOnlyList<Order>? pendingOutputs = null)
    {
        var (devices, free) = (0, 0);
        foreach (var node in keyedNodes.Where(n => n.OnMarket && n.State == NodeStates.Up && Gives(n, size)))
        {
            var serving = node.Devices.OfType<JsonObject>().Where(d => Fits(d, size) && BestEvents.Text(d, "id") is not null).ToList();
            devices += serving.Count;
            free += FreeOn(node, serving, size, livePlaced, pendingOutputs ?? []);
        }
        return (devices, free);
    }

    private static int FreeOn(NodeRecord node, IReadOnlyList<JsonObject> serving, Size size, IReadOnlyList<Order> livePlaced, IReadOnlyList<Order> pendingOutputs)
    {
        if (node.Draining || NodeContract.Held(node)) return 0;
        return (int)Math.Min(OpenOn(node, serving, livePlaced), JobsLeft(node, size, livePlaced, pendingOutputs));
    }

    /// <summary>How many of a node's serving devices are not busy with their owner and run no live order.</summary>
    private static int OpenOn(NodeRecord node, IReadOnlyList<JsonObject> serving, IReadOnlyList<Order> livePlaced) => serving.Count(d =>
        !(d["availability"] is JsonObject a && BestEvents.Text(a, "state") == "busy")
        && !livePlaced.Any(o => o.NodeId == node.Id && o.Device == BestEvents.Text(d, "id")));

    /// <summary>
    /// Why an offered size has no free device, what get-menu's short_of tells (Windlet.Ui#130): empty when it has one or is not offered. Reasons
    /// only, never a node or a figure. <see cref="ShortBooked"/> and <see cref="ShortOwner"/> pass by themselves; <see cref="ShortDisk"/> is a
    /// node's free disk under the size's with nothing held, which waits on its host. Host memory is no reason of its own: a node whose pool
    /// is under the size's floor does not serve it (<see cref="Gives"/>), so only its running orders can hold it short, which is booked, as
    /// disk they hold is.
    /// </summary>
    public static IReadOnlyList<string> ShortOf(Size size, IReadOnlyList<NodeRecord> keyedNodes, IReadOnlyList<Order> livePlaced, IReadOnlyList<Order>? pendingOutputs = null)
    {
        if (!Offered(size, keyedNodes) || Count(size, keyedNodes, livePlaced, pendingOutputs).Free > 0) return [];
        var reasons = new HashSet<string>(StringComparer.Ordinal);
        var up = keyedNodes.Where(n => n.OnMarket && n.State == NodeStates.Up && Gives(n, size)).ToList();
        foreach (var node in up)
        {
            var serving = node.Devices.OfType<JsonObject>().Where(d => Fits(d, size) && BestEvents.Text(d, "id") is not null).ToList();
            if (serving.Count == 0) continue;
            var shortOfDisk = size.DiskBytes is > 0 and var disk && node.FreeDiskBytes < disk;
            if (shortOfDisk) reasons.Add(ShortDisk);
            if (node.Draining) reasons.Add(ShortDraining);
            else if (NodeContract.Held(node)) reasons.Add(ShortContract);
            else
            {
                foreach (var device in serving)
                {
                    if (device["availability"] is JsonObject a && BestEvents.Text(a, "state") == "busy") reasons.Add(ShortOwner);
                    else if (livePlaced.Any(o => o.NodeId == node.Id && o.Device == BestEvents.Text(device, "id"))) reasons.Add(ShortBooked);
                    // A device nothing runs on, on a node with no room for one more: its orders hold the rest, unless its disk was short anyway.
                    else if (!shortOfDisk) reasons.Add(ShortBooked);
                }
            }
        }
        if (reasons.Count == 0) reasons.Add(ShortDown);
        return [.. ShortOrder.Where(reasons.Contains)];
    }

    /// <summary>
    /// What a queued order waits for (Windlet.Ui#153), in get-menu's words, from the floors it was queued with (its device memory, compute, host
    /// memory and disk, and the device names of the offers it accepts) and what it asked, on the nodes it has not tried (a
    /// node that failed an earlier attempt is never given it again, as market-pm's Tried): <see cref="WaitNotOffered"/> when no such
    /// node on the market serves those floors; else each of <see cref="WaitNetwork"/>, <see cref="WaitPort"/>, <see cref="WaitLand"/> and
    /// <see cref="WaitImage"/> that no node serving them gives; else <see cref="ShortDisk"/> when some of those are up and none of those up has its disk free
    /// (a node that is not up is down, whatever its last reading said of its disk, as <see cref="ShortOf"/> counts it); else why
    /// they have no free device (<see cref="ShortOf"/>). Empty while one could take it now, which market-pm does within moments. Reasons
    /// only, never a node or a figure.
    /// </summary>
    public static IReadOnlyList<string> WaitsFor(Order order, IReadOnlyList<NodeRecord> keyedNodes, IReadOnlyList<Order> livePlaced, IReadOnlyList<Order>? pendingOutputs = null)
    {
        var names = order.Accepted.SelectMany(a => a.DeviceNames ?? []).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var floors = new Size(order.Asked ?? order.Size, null, order.MemoryBytes, new Compute(order.ComputeApi, order.ComputeVersion), order.HostMemoryBytes, 1, 0,
            order.DiskBytes, order.Accepted.Count > 0 ? names : null);
        var tried = order.Attempts.Select(a => a.NodeId).OfType<string>().ToHashSet();
        var serving = keyedNodes.Where(n => (order.HeldToNode is null || string.Equals(n.Name, order.HeldToNode, StringComparison.Ordinal)) && !tried.Contains(n.Id) && Serves(n, floors)).ToList();
        var image = ImageNeedBytes(order, keyedNodes);
        if (serving.Count == 0)
            return [image != order.ImageBytes ? WaitImage : order.Attempts.Any(a => DiskRoomReasons.Contains(a.Reason)) ? ShortDisk : WaitNotOffered];
        var missing = new List<string>();
        if (!serving.Any(n => GivesNetwork(n, order.Network))) missing.Add(WaitNetwork);
        if (!serving.Any(n => GivesPort(n, order.Port))) missing.Add(WaitPort);
        if (!serving.Any(n => GivesLand(n, order.Land))) missing.Add(WaitLand);
        if (!serving.Any(n => HoldsImage(n, image))) missing.Add(WaitImage);
        if (missing.Count > 0) return missing;
        var giving = serving.Where(n => GivesNetwork(n, order.Network) && GivesPort(n, order.Port) && GivesLand(n, order.Land) && HoldsImage(n, image)).ToList();
        var up = giving.Where(n => n.OnMarket && n.State == NodeStates.Up).ToList();
        if (up.Count > 0 && !up.Any(n => HasDiskRoom(n, floors))) return [ShortDisk];
        return ShortOf(floors, giving, livePlaced, pendingOutputs);
    }

    /// <summary>
    /// The nodes an account's orders may go to (Windlet.Ui#170, Windlet.Ui#234): only those registered on the account, a person's or a workspace's.
    /// market-pm places by the same rule.
    /// </summary>
    public static IReadOnlyList<NodeRecord> Own(IReadOnlyList<NodeRecord> nodes, string account) =>
        [.. nodes.Where(n => string.Equals(n.AccountId, account, StringComparison.Ordinal))];

    /// <summary>
    /// The accepted offer an order by its account's own card is written with (Windlet.Ui#171): run-job's Model, a card a node of the account
    /// reports, at no price. An order is placed only on a node of its own account (<see cref="Own"/>), as market-pm places it.
    /// </summary>
    public const string OwnOffer = "own";

    /// <summary>
    /// The card models on an account's own nodes (Windlet.Ui#171), what get-menu's own_models lists and run-job's Model takes: one per device name the
    /// nodes on the market that hold a key report, whitespace at either end and case aside, with the least device memory and the compute API
    /// those cards report, up or not. A device that reports no id, name or compute API is none.
    /// </summary>
    public static IReadOnlyList<OwnModel> OwnModels(IReadOnlyList<NodeRecord> own) =>
    [
        .. own.Where(n => n.OnMarket && n.KeyHash is not null)
            .SelectMany(n => n.Devices.OfType<JsonObject>())
            .Select(d => (Id: BestEvents.Text(d, "id"), Name: BestEvents.Text(d, "name")?.Trim(),
                Memory: d["memory"] is JsonObject m && m["total_bytes"] is JsonValue t && t.TryGetValue<long>(out var bytes) ? bytes : 0,
                Api: d["compute"] is JsonArray apis ? apis.OfType<JsonObject>().Select(c => BestEvents.Text(c, "api")).FirstOrDefault(a => a is { Length: > 0 }) : null))
            .Where(d => d.Id is not null && d.Name is { Length: > 0 } && d.Api is not null)
            .GroupBy(d => d.Name!, StringComparer.OrdinalIgnoreCase)
            .Select(g => new OwnModel(g.First().Name!, g.Min(d => d.Memory), g.First().Api!))
            .OrderBy(m => m.Name, StringComparer.Ordinal)
    ];

    /// <summary>
    /// The floors an order by an own card is held to (Windlet.Ui#171): the card by its name, its device memory and compute API as its readings say,
    /// the host memory its job holds of the node's job memory (market.own_job_memory_bytes, Windlet.Ui#185), which the node gives it and placement
    /// counts as it counts any order's, the disk the order holds and no price.
    /// </summary>
    public static Size OwnCard(OwnModel model, long? diskBytes, long hostMemoryBytes) =>
        new(OwnOffer, null, model.MemoryBytes, new Compute(model.Api, null), hostMemoryBytes, 1, 0, diskBytes, [model.Name]);

    /// <summary>
    /// The disk an order by an own card takes unless its DiskBytes names another (Windlet.Ui#171): market.own_disk_bytes (Windlet.Ui#181). get-menu's
    /// own_models states it and counts by it.
    /// </summary>
    public static long OwnDisk(Menu menu) => menu.OwnDiskBytes;

    public const string WaitNotOffered = "not_offered";
    public const string WaitNetwork = "network";
    public const string WaitPort = "port";
    public const string WaitLand = "land";
    public const string WaitImage = "image";

    /// <summary>The order short_of tells its reasons in.</summary>
    public static readonly IReadOnlyList<string> ShortOrder = [ShortBooked, ShortOwner, ShortDisk, ShortDraining, ShortContract, ShortDown];

    public const string ShortBooked = "booked";
    public const string ShortOwner = "owner";
    public const string ShortDisk = "disk";
    public const string ShortDraining = "draining";
    public const string ShortContract = "contract";
    public const string ShortDown = "down";

    /// <summary>
    /// How many more jobs of a size a node's host memory and disk hold after its live orders (<see cref="HeldDisk"/>). An order
    /// queued before the floors holds no host memory here, and a node that names no host memory or disk counts nothing (<see cref="Gives"/>).
    /// </summary>
    private static long JobsLeft(NodeRecord node, Size size, IReadOnlyList<Order> livePlaced, IReadOnlyList<Order> pendingOutputs)
    {
        var left = long.MaxValue;
        if (size.HostMemoryBytes is > 0 and var host && node.HostMemoryBytes is { } pool)
            left = Math.Min(left, Math.Max(0, pool - livePlaced.Where(o => o.NodeId == node.Id).Sum(o => o.HostMemoryBytes ?? 0)) / host);
        if (size.DiskBytes is > 0 and var disk && node.FreeDiskBytes is { } room)
            left = Math.Min(left, Math.Max(0, room - HeldDisk(node.Id, livePlaced, pendingOutputs)) / disk);
        return left;
    }

    /// <summary>
    /// Whether a node can ever give a job the host memory the size promises: always for a size with no host floor; for one with a
    /// floor, when the node's readings said how much host memory its jobs share and that is the floor or more. A node that said none
    /// gives none: a build from before it said, which is held anyway (<see cref="NodeContract"/>). The same as market-pm's Fit.
    /// </summary>
    public static bool Gives(NodeRecord node, Size size) =>
        size.HostMemoryBytes is not > 0 || node.HostMemoryBytes is { } pool && pool >= size.HostMemoryBytes;

    /// <summary>
    /// The disk a node's orders hold of its free disk: those running and those whose output is not yet stored or failed (the device is
    /// freed at the end while the upload still holds the disk). The same as market-pm's Fit.
    /// </summary>
    public static long HeldDisk(string nodeId, IReadOnlyList<Order> livePlaced, IReadOnlyList<Order> pendingOutputs) =>
        livePlaced.Where(o => o.NodeId == nodeId).Sum(o => o.DiskBytes ?? 0) + pendingOutputs.Where(o => o.NodeId == nodeId).Sum(o => o.DiskBytes ?? 0);

    /// <summary>
    /// How far short of a size's device memory floor a device may report and still meet it, in percent: what the driver and the
    /// system reserve never keeps a card from its size (a 32 GB card reports 31.84 GiB, an 80 GB one 79 GiB; Windlet.Ui#52),
    /// and the menu keeps its round numbers. The same as market-pm's Fit.
    /// </summary>
    public const int MemoryTolerancePercent = 3;

    /// <summary>Whether a device's memory meets a floor: the floor less <see cref="MemoryTolerancePercent"/> or more.</summary>
    public static bool MeetsMemory(long totalBytes, long floorBytes) => totalBytes * 100 >= floorBytes * (100 - MemoryTolerancePercent);

    /// <summary>
    /// Whether a reported device meets the size's floors a device is held to: its memory (<see cref="MeetsMemory"/>), and the compute
    /// API at the size's version or newer. The host memory and the disk are the node's (<see cref="Gives"/>, <see cref="HeldDisk"/>). An
    /// offer's floors also hold the device to its name: one the offer names, whitespace and case aside (<see cref="Named"/>).
    /// </summary>
    public static bool Fits(JsonObject device, Size size)
    {
        if (size.DeviceNames is { } names && !Named(device, names)) return false;
        var total = device["memory"] is JsonObject m && m["total_bytes"] is JsonValue t && t.TryGetValue<long>(out var bytes) ? bytes : 0;
        if (!MeetsMemory(total, size.MemoryBytes)) return false;
        if (device["compute"] is not JsonArray apis) return false;
        return apis.OfType<JsonObject>().Any(c =>
            string.Equals(BestEvents.Text(c, "api"), size.Compute.Api, StringComparison.OrdinalIgnoreCase)
            && VersionAtLeast(BestEvents.Text(c, "version"), size.Compute.Version));
    }

    /// <summary>Whether a reported device's name is one of <paramref name="names"/>, whitespace at either end and case aside: a device that reports none is none of them.</summary>
    public static bool Named(JsonObject device, IReadOnlyList<string> names) =>
        BestEvents.Text(device, "name")?.Trim() is { Length: > 0 } name && names.Any(n => string.Equals(n.Trim(), name, StringComparison.OrdinalIgnoreCase));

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
}

/// <summary>A card model on an account's own nodes (Windlet.Ui#171): its name as they report it, the least device memory of its cards and their compute API.</summary>
public sealed record OwnModel(string Name, long MemoryBytes, string Api);
