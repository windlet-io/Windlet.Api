using System.Text.Json.Nodes;
using Windlet.Contracts.Model.Platform;

namespace Windlet.Services.Platform;

/// <summary>
/// What get-menu says of a size, read off the nodes the index holds: offered when some node holding a key sells the size (it is not
/// below the node's smallest), has the size's host memory in the pool its jobs share and a device that meets its floors, available now when such a device is on a node that is up
/// and neither draining to upgrade itself nor held for a contract below the platform's (spec#134), is free and runs no live order, and the node's pool, less the host memory floors of its live orders, still holds the size's. The
/// same rules market-pm places by (Windlet.ProcessManagers, its Fit), on the nodes on the market (a node of the fleet once opened, one
/// registered on an account until closed); market-pm decides, this only answers the menu.
/// </summary>
public static class Placement
{
    public static (bool Offered, bool AvailableNow) Room(Size size, Menu menu, IReadOnlyList<NodeRecord> keyedNodes, IReadOnlyList<Order> livePlaced, IReadOnlyList<Order>? pendingOutputs = null)
    {
        var offered = keyedNodes.Where(n => n.OnMarket && Sells(n, size, menu) && Gives(n, size)).Any(n => n.Devices.OfType<JsonObject>().Any(d => Fits(d, size)));
        return (offered, Count(size, menu, keyedNodes, livePlaced, pendingOutputs).Free > 0);
    }

    /// <summary>
    /// Whether a node may ever be given an order of a size: on the market, holding a key, selling the size, giving its host memory, with a
    /// device that meets its floors (up or not).
    /// </summary>
    public static bool Serves(NodeRecord node, Size size, Menu menu) =>
        node.OnMarket && node.KeyHash is not null && Sells(node, size, menu) && Gives(node, size) && node.Devices.OfType<JsonObject>().Any(d => Fits(d, size));

    /// <summary>
    /// Whether a node pulls an image of this size (spec#163): one that said no image bound pulls any; one that did, an image whose layers,
    /// as the platform's registry holds them, are not larger. The same as market-pm's Fit.
    /// </summary>
    public static bool HoldsImage(NodeRecord node, long? imageBytes) => imageBytes is not > 0 || node.ImageBoundBytes is not { } bound || bound >= imageBytes;

    /// <summary>
    /// The largest image a node pulls now, the lower of its bound and the room past its disk floor (spec#215), for telling; placement holds
    /// an image only to the bound, since a node pulls nothing for an image its engine holds, and the platform does not know which those are.
    /// Null: it said neither.
    /// </summary>
    public static long? ImageMost(NodeRecord node) => ImageMost(node.ImageBoundBytes, node.ImageRoomBytes);

    /// <summary>The lower of a node's bound and its room, as it said them.</summary>
    public static long? ImageMost(long? imageBound, long? imageRoom) => imageBound is { } bound
        ? Math.Min(bound, imageRoom ?? bound)
        : imageRoom;

    /// <summary>
    /// Whether a node gives an order the network it asked for (spec#211): any node for an order that asked for none; for one that did, only a
    /// node whose readings said it offers one. A node that said nothing offers nothing. The same as market-pm's Fit.
    /// </summary>
    public static bool GivesNetwork(NodeRecord node, string? network) => network is null || node.JobNetwork;

    /// <summary>Whether a node gives an order the landing it asked for (spec#218): any node for an order that did not ask; for one that did, only a node whose readings said so. The same as market-pm's Fit.</summary>
    public static bool GivesLand(NodeRecord node, bool land) => !land || node.JobLand;

    /// <summary>
    /// Whether a node gives an order the port it asked for (spec#211): any node for an order that asked for none; for one that did, only a
    /// node whose readings said it offers ports, which it says while it holds its tunnel to the gateway. A node that said nothing offers none.
    /// The same as market-pm's Fit.
    /// </summary>
    public static bool GivesPort(NodeRecord node, int? port) => port is null || node.JobPort;

    /// <summary>
    /// How much room a size has now, what get-menu's free_share is made of (behavioralstate/spec#187): the devices that serve it, on
    /// the nodes on the market that are up and sell it, and of those the ones that could start it at once. A device serves every size
    /// whose floors it and its node meet, so a card booked for small is gone from medium and large too, as market-pm places. A free
    /// device is not busy with its owner and runs no live order, and its node's host memory and disk, less what its live orders hold,
    /// still hold one more of the size: two free cards on a node whose pool holds one more job are one free.
    /// </summary>
    public static (int Devices, int Free) Count(Size size, Menu menu, IReadOnlyList<NodeRecord> keyedNodes, IReadOnlyList<Order> livePlaced, IReadOnlyList<Order>? pendingOutputs = null)
    {
        var (devices, free) = (0, 0);
        foreach (var node in keyedNodes.Where(n => n.OnMarket && n.State == NodeStates.Up && Sells(n, size, menu) && Gives(n, size)))
        {
            var serving = node.Devices.OfType<JsonObject>().Where(d => Fits(d, size) && BestEvents.Text(d, "id") is not null).ToList();
            devices += serving.Count;
            free += FreeOn(node, serving, size, livePlaced, pendingOutputs ?? []);
        }
        return (devices, free);
    }

    /// <summary>Whether a node that serves a size could start one of it at once: what <see cref="Count"/> counts of it.</summary>
    public static bool StartsNow(NodeRecord node, Size size, IReadOnlyList<Order> livePlaced, IReadOnlyList<Order>? pendingOutputs = null) =>
        FreeOn(node, [.. node.Devices.OfType<JsonObject>().Where(d => Fits(d, size) && BestEvents.Text(d, "id") is not null)], size, livePlaced, pendingOutputs ?? []) > 0;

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
    /// How much room a filter has now (spec#251): the devices of every offer it accepts, apart since a card sells as one offer, and of
    /// those the ones that could start an order at once. On a node with cards of several of its offers, its orders share the node's host
    /// memory and disk, so its free cards are the most orders of those offers its open cards and what is left of its pool hold together
    /// (<see cref="MostJobs"/>): a free 3090 and a free 5090 on a node with 120 GiB of disk free are one, since either order leaves too little
    /// for the other.
    /// </summary>
    public static (int Devices, int Free) CountAny(IReadOnlyList<Size> floors, Menu menu, IReadOnlyList<NodeRecord> keyedNodes, IReadOnlyList<Order> livePlaced, IReadOnlyList<Order>? pendingOutputs = null)
    {
        var (devices, free) = (0, 0);
        foreach (var node in keyedNodes.Where(n => n.OnMarket && n.State == NodeStates.Up))
        {
            var parts = floors.Where(f => Sells(node, f, menu) && Gives(node, f))
                .Select(f => (Floors: f, Open: OpenOn(node, [.. node.Devices.OfType<JsonObject>().Where(d => Fits(d, f) && BestEvents.Text(d, "id") is not null)], livePlaced),
                    Serving: node.Devices.OfType<JsonObject>().Count(d => Fits(d, f) && BestEvents.Text(d, "id") is not null)))
                .Where(p => p.Serving > 0).ToList();
            devices += parts.Sum(p => p.Serving);
            if (node.Draining || NodeContract.Held(node)) continue;
            var hostLeft = node.HostMemoryBytes is { } pool ? Math.Max(0, pool - livePlaced.Where(o => o.NodeId == node.Id).Sum(o => o.HostMemoryBytes ?? 0)) : (long?)null;
            var diskLeft = node.FreeDiskBytes is { } room ? Math.Max(0, room - HeldDisk(node.Id, livePlaced, pendingOutputs ?? [])) : (long?)null;
            free += MostJobs([.. parts.Where(p => p.Open > 0).Select(p => (p.Open,
                Host: hostLeft is null ? 0 : p.Floors.HostMemoryBytes is > 0 and var h ? h : 0,
                Disk: diskLeft is null ? 0 : p.Floors.DiskBytes is > 0 and var d ? d : 0))], hostLeft ?? 0, diskLeft ?? 0);
        }
        return (devices, free);
    }

    /// <summary>
    /// The most orders that fit at once: up to <c>Open</c> of each kind, each taking its host memory and disk of what is left (0 for a
    /// floor that is not checked, as <see cref="JobsLeft"/> does not check it). Exact, by trying each count of the first kind and the
    /// best of the rest: a node has a few cards.
    /// </summary>
    private static int MostJobs(IReadOnlyList<(int Open, long Host, long Disk)> kinds, long hostLeft, long diskLeft)
    {
        if (kinds.Count == 0) return 0;
        var (open, host, disk) = kinds[0];
        var best = 0;
        for (var n = 0; n <= open && n * host <= hostLeft && n * disk <= diskLeft; n++)
            best = Math.Max(best, n + MostJobs([.. kinds.Skip(1)], hostLeft - n * host, diskLeft - n * disk));
        return best;
    }

    /// <summary>
    /// Why an offered size has no free device, what get-menu's short_of tells (spec#240): empty when it has one or is not offered. Reasons
    /// only, never a node or a figure. <see cref="ShortBooked"/> and <see cref="ShortOwner"/> pass by themselves; <see cref="ShortDisk"/> is a
    /// node's free disk under the size's with nothing held, which waits on its host. Host memory is no reason of its own: a node whose pool
    /// is under the size's floor does not serve it (<see cref="Gives"/>), so only its running orders can hold it short, which is booked, as
    /// disk they hold is.
    /// </summary>
    public static IReadOnlyList<string> ShortOf(Size size, Menu menu, IReadOnlyList<NodeRecord> keyedNodes, IReadOnlyList<Order> livePlaced, IReadOnlyList<Order>? pendingOutputs = null)
    {
        if (!Room(size, menu, keyedNodes, livePlaced, pendingOutputs).Offered || Count(size, menu, keyedNodes, livePlaced, pendingOutputs).Free > 0) return [];
        var reasons = new HashSet<string>(StringComparer.Ordinal);
        var up = keyedNodes.Where(n => n.OnMarket && n.State == NodeStates.Up && Sells(n, size, menu) && Gives(n, size)).ToList();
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

    /// <summary>The order short_of tells its reasons in.</summary>
    public static readonly IReadOnlyList<string> ShortOrder = [ShortBooked, ShortOwner, ShortDisk, ShortDraining, ShortContract, ShortDown];

    public const string ShortBooked = "booked";
    public const string ShortOwner = "owner";
    public const string ShortDisk = "disk";
    public const string ShortDraining = "draining";
    public const string ShortContract = "contract";
    public const string ShortDown = "down";

    /// <summary>
    /// How many more jobs of a size a node's host memory and disk hold after its live orders (<see cref="HasDisk"/>, counted). An order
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
    /// The device memory floor of the smallest size a node sells, by its readings: null when they named none, or a size no longer on
    /// the menu (the node sells every size then, as before it said). What get-market-board serves market-pm, which places by it.
    /// </summary>
    public static long? SmallestFloor(NodeRecord node, Menu menu) => menu.Find(node.SmallestSize)?.MemoryBytes;

    /// <summary>
    /// Whether a node sells a size: one whose device memory floor is not below its smallest size's. An offer's floors are always sold:
    /// a card sells as its own model's offer, so no smaller order takes a larger card at a lower price (spec#249, decision 5).
    /// </summary>
    public static bool Sells(NodeRecord node, Size size, Menu menu) => size.DeviceNames is not null || SmallestFloor(node, menu) is not { } floor || size.MemoryBytes >= floor;

    /// <summary>
    /// What a node's owner reads of each device on the host space, and the administrators on the fleet's: the sizes it is sold as now
    /// (those whose floors it and its node meet, from the node's smallest size up, as get-menu offers them; the market places an order
    /// on the smallest device that holds it), and the next size up that the node sells, with every floor that stops it and by how much,
    /// the node's latest free disk among them when it is under the size's disk: never one below its smallest, which no floor met would
    /// sell. A device with no size the node sells above the largest it meets has no next.
    /// </summary>
    public static IReadOnlyList<DeviceSizes> Sizes(NodeRecord node, Menu menu)
    {
        var sizes = menu.Sizes.OrderBy(s => s.MemoryBytes).ToList();
        var result = new List<DeviceSizes>();
        foreach (var device in node.Devices.OfType<JsonObject>())
        {
            if (BestEvents.Text(device, "id") is not { } id) continue;
            var meets = sizes.Where(s => Fits(device, s) && Gives(node, s)).ToList();
            var sold = meets.Where(s => Sells(node, s, menu)).Select(s => s.Name).ToList();
            var largest = meets.Count > 0 ? meets[^1] : null;
            var next = sizes.FirstOrDefault(s => (largest is null || s.MemoryBytes > largest.MemoryBytes) && Sells(node, s, menu));
            var name = BestEvents.Text(device, "name")?.Trim();
            var offer = menu.Offers.FirstOrDefault(o => Named(device, o.DeviceNames));
            result.Add(new DeviceSizes(id, sold, next is null ? null : new NextSize(next.Name, Stops(device, node, next)), name is { Length: > 0 } ? name : null, offer?.Id));
        }
        return result;
    }

    /// <summary>The floors of a size a device or its node does not meet, each with what it takes and what there is.</summary>
    private static IReadOnlyList<Stop> Stops(JsonObject device, NodeRecord node, Size size)
    {
        var stops = new List<Stop>();
        var total = device["memory"] is JsonObject m && m["total_bytes"] is JsonValue t && t.TryGetValue<long>(out var bytes) ? bytes : 0;
        if (!MeetsMemory(total, size.MemoryBytes))
            stops.Add(new Stop("device_memory", NeedsBytes: (size.MemoryBytes * (100 - MemoryTolerancePercent) + 99) / 100, HasBytes: total));
        var offered = device["compute"] is JsonArray apis
            ? apis.OfType<JsonObject>().FirstOrDefault(c => string.Equals(BestEvents.Text(c, "api"), size.Compute.Api, StringComparison.OrdinalIgnoreCase))
            : null;
        if (offered is null || !VersionAtLeast(BestEvents.Text(offered, "version"), size.Compute.Version))
            stops.Add(new Stop("compute", NeedsCompute: $"{size.Compute.Api} {size.Compute.Version}".Trim(),
                HasCompute: offered is null ? null : $"{BestEvents.Text(offered, "api")} {BestEvents.Text(offered, "version")}".Trim()));
        if (!Gives(node, size))
            stops.Add(new Stop("host_memory", NeedsBytes: size.HostMemoryBytes, HasBytes: node.HostMemoryBytes));
        if (!HasDisk(node, size, [], []))
            stops.Add(new Stop("disk", NeedsBytes: size.DiskBytes, HasBytes: node.FreeDiskBytes));
        return stops;
    }

    /// <summary>
    /// Whether a node can ever give a job the host memory the size promises: always for a size with no host floor; for one with a
    /// floor, when the node's readings said how much host memory its jobs share and that is the floor or more. A node that said none
    /// gives none: a build from before it said, which is held anyway (<see cref="NodeContract"/>). The same as market-pm's Fit.
    /// </summary>
    public static bool Gives(NodeRecord node, Size size) =>
        size.HostMemoryBytes is not > 0 || node.HostMemoryBytes is { } pool && pool >= size.HostMemoryBytes;

    /// <summary>
    /// Whether the free disk a node's latest readings said, less the disks of the orders placed on it (those running and those whose
    /// output is not yet stored or failed: the device is freed at the end while the upload still holds the disk), still holds the
    /// size's disk. A node that said none, or a size with none, is not checked. The same as market-pm's Fit.
    /// </summary>
    public static bool HasDisk(NodeRecord node, Size size, IReadOnlyList<Order> livePlaced, IReadOnlyList<Order> pendingOutputs) =>
        size.DiskBytes is not > 0
        || node.FreeDiskBytes is not { } free
        || free - HeldDisk(node.Id, livePlaced, pendingOutputs) >= size.DiskBytes;

    /// <summary>The disk a node's orders hold of its free disk: those running and those whose output is not yet stored or failed.</summary>
    public static long HeldDisk(string nodeId, IReadOnlyList<Order> livePlaced, IReadOnlyList<Order> pendingOutputs) =>
        livePlaced.Where(o => o.NodeId == nodeId).Sum(o => o.DiskBytes ?? 0) + pendingOutputs.Where(o => o.NodeId == nodeId).Sum(o => o.DiskBytes ?? 0);

    /// <summary>
    /// How far short of a size's device memory floor a device may report and still meet it, in percent: what the driver and the
    /// system reserve never keeps a card from its size (a 32 GB card reports 31.84 GiB, an 80 GB one 79 GiB; behavioralstate/spec#153),
    /// and the menu keeps its round numbers. The same as market-pm's Fit.
    /// </summary>
    public const int MemoryTolerancePercent = 3;

    /// <summary>Whether a device's memory meets a floor: the floor less <see cref="MemoryTolerancePercent"/> or more.</summary>
    public static bool MeetsMemory(long totalBytes, long floorBytes) => totalBytes * 100 >= floorBytes * (100 - MemoryTolerancePercent);

    /// <summary>
    /// Whether a reported device meets the size's floors a device is held to: its memory (<see cref="MeetsMemory"/>), and the compute
    /// API at the size's version or newer. The host memory and the disk are the node's (<see cref="Gives"/>, <see cref="HasDisk"/>). An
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

/// <summary>One device of a node as its owner reads it: the sizes it is sold as (smallest first; none when it meets no size the node sells) and the next size up, if any.</summary>
/// <summary>A device's sizes, its reported name, and the offer that names it (spec#257): null when none does, so it sells as nothing.</summary>
public sealed record DeviceSizes(string Device, IReadOnlyList<string> SellsAs, NextSize? Next, string? Name = null, string? Offer = null);

/// <summary>The next size up from what a device is sold as, and every floor that stops it.</summary>
public sealed record NextSize(string Size, IReadOnlyList<Stop> StoppedBy);

/// <summary>
/// A floor a device or its node does not meet: device_memory, host_memory and disk with the bytes it takes (device memory less the
/// tolerance) and the bytes there are (host memory null when the node did not say; disk the node's latest free disk), compute with
/// the API and version it takes and the device's own (null when it offers no such API).
/// </summary>
public sealed record Stop(string Floor, long? NeedsBytes = null, long? HasBytes = null, string? NeedsCompute = null, string? HasCompute = null);
