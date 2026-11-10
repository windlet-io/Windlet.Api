using System.Text.Json.Nodes;
using Windlet.Contracts.Model.Platform;

namespace Windlet.Services.Platform;

/// <summary>
/// What get-menu says of a size, read off the nodes the index holds: offered when some node holding a key has the size's host memory in the pool its jobs share and a device that meets its floors, available now when such a device is on a node that is up
/// and neither draining to upgrade itself nor held for a contract below the platform's (spec#134), is free and runs no live order, and the node's pool, less the host memory floors of its live orders, still holds the size's. The
/// same rules market-pm places by (Windlet.ProcessManagers, its Fit), on the nodes on the market (a node of the fleet once opened, one
/// registered on an account until closed); market-pm decides, this only answers the menu.
/// </summary>
public static class Placement
{
    public static (bool Offered, bool AvailableNow) Room(Size size, Menu menu, IReadOnlyList<NodeRecord> keyedNodes, IReadOnlyList<Order> livePlaced, IReadOnlyList<Order>? pendingOutputs = null)
    {
        var offered = keyedNodes.Where(n => n.OnMarket && Takes(n, size, livePlaced)).Any(n => n.Devices.OfType<JsonObject>().Any(d => Fits(d, size)));
        return (offered, Count(size, menu, keyedNodes, livePlaced, pendingOutputs).Free > 0);
    }

    /// <summary>
    /// Whether a node may ever be given an order of a size: on the market, holding a key, selling the size, giving its host memory and
    /// meeting its node floors (<see cref="MeetsNodeFloors"/>, an order of <paramref name="livePlaced"/> on it holding its image room), with a
    /// device that meets its floors (up or not).
    /// </summary>
    public static bool Serves(NodeRecord node, Size size, Menu menu, IReadOnlyList<Order>? livePlaced = null) =>
        node.OnMarket && node.KeyHash is not null && Takes(node, size, livePlaced) && node.Devices.OfType<JsonObject>().Any(d => Fits(d, size));

    /// <summary>Whether a node's own floors hold a size: its host memory (<see cref="Gives"/>) and its node floors (<see cref="MeetsNodeFloors"/>).</summary>
    private static bool Takes(NodeRecord node, Size size, IReadOnlyList<Order>? livePlaced) => Gives(node, size) && MeetsNodeFloors(node, size, livePlaced);

    /// <summary>
    /// Whether a node meets a size's node floors (behavioralstate/spec#287): the image it can pull (<see cref="HasImageRoom"/>) and its
    /// link (<see cref="HasLink"/>). The same as market-pm's Fit.
    /// </summary>
    public static bool MeetsNodeFloors(NodeRecord node, Size size, IReadOnlyList<Order>? livePlaced = null) => HasImageRoom(node, size, livePlaced) && HasLink(node, size);

    /// <summary>
    /// Whether a node pulls an image of a size's image room floor: always for a size with none; else when the lower of its bound and its
    /// room (<see cref="ImageMost"/>) is the floor or more. A node that said neither meets it not. While an order of
    /// <paramref name="livePlaced"/> runs on it, its image is not in the room the node says, so the floor holds as it was until its orders end.
    /// </summary>
    public static bool HasImageRoom(NodeRecord node, Size size, IReadOnlyList<Order>? livePlaced = null) =>
        HasImageRoom(ImageMost(node), livePlaced is not null && livePlaced.Any(o => o.NodeId == node.Id), size);

    /// <summary>The same from a node's figures: the most it pulls now (<see cref="ImageMost(long?, long?)"/>) and whether an order runs on it.</summary>
    public static bool HasImageRoom(long? imageMost, bool running, Size size) =>
        size.ImageRoomFloorBytes is not > 0 || running || imageMost is { } most && most >= size.ImageRoomFloorBytes;

    /// <summary>Whether a node's link meets a size's link floor: always for a size with none; else when the speed its last test measured is the floor or more. A node that measured none meets it not.</summary>
    public static bool HasLink(NodeRecord node, Size size) => HasLink(node.DownloadBytesPerSecond, size);

    /// <summary>The same from the speed a node measured.</summary>
    public static bool HasLink(long? downloadBytesPerSecond, Size size) =>
        size.DownloadFloorBytesPerSecond is not > 0 || downloadBytesPerSecond is { } rate && rate >= size.DownloadFloorBytesPerSecond;

    /// <summary>
    /// Whether a node has the disk a size includes free, with nothing held (spec#272): what <see cref="ShortOf"/> counts as <see cref="ShortDisk"/>,
    /// and market-pm's Fit.HasDisk for an order of the size's own disk. A node that said no free disk is not held to it, as Fit does not hold it.
    /// </summary>
    public static bool HasDiskRoom(NodeRecord node, Size size) => size.DiskBytes is not > 0 || node.FreeDiskBytes is not { } free || free >= size.DiskBytes;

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
        foreach (var node in keyedNodes.Where(n => n.OnMarket && n.State == NodeStates.Up && Takes(n, size, livePlaced)))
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
    /// Why an offered size has no free device, what get-menu's short_of tells (spec#240): empty when it has one or is not offered. Reasons
    /// only, never a node or a figure. <see cref="ShortBooked"/> and <see cref="ShortOwner"/> pass by themselves; <see cref="ShortDisk"/> is a
    /// node's free disk under the size's with nothing held, which waits on its host. Host memory is no reason of its own: a node whose pool
    /// is under the size's floor does not serve it (<see cref="Gives"/>), so only its running orders can hold it short, which is booked, as
    /// disk they hold is; nor is a node floor, which a node meets or does not serve the size (<see cref="MeetsNodeFloors"/>).
    /// </summary>
    public static IReadOnlyList<string> ShortOf(Size size, Menu menu, IReadOnlyList<NodeRecord> keyedNodes, IReadOnlyList<Order> livePlaced, IReadOnlyList<Order>? pendingOutputs = null)
    {
        if (!Room(size, menu, keyedNodes, livePlaced, pendingOutputs).Offered || Count(size, menu, keyedNodes, livePlaced, pendingOutputs).Free > 0) return [];
        var reasons = new HashSet<string>(StringComparer.Ordinal);
        var up = keyedNodes.Where(n => n.OnMarket && n.State == NodeStates.Up && Takes(n, size, livePlaced)).ToList();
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

    /// <summary>The node floors a stop names (spec#287): its image room, in bytes, and its link, in bytes a second.</summary>
    public const string StopImageRoom = "image_room";
    public const string StopDownload = "download";

    /// <summary>
    /// What a node's owner reads of each size's node floors on the host space (spec#287): each size, whether the node takes it, and each floor
    /// with what it needs and what the node has (host memory, image room, link), an order of <paramref name="livePlaced"/> on it holding its
    /// image room. Floors of 0 are none and not listed.
    /// </summary>
    public static IReadOnlyList<SizeFloors> Floors(NodeRecord node, Menu menu, IReadOnlyList<Order>? livePlaced = null) => [.. menu.Sizes.OrderBy(s => s.MemoryBytes).Select(size =>
    {
        var floors = new List<NodeFloor>();
        if (size.HostMemoryBytes is > 0 and var host) floors.Add(new NodeFloor("host_memory", host, node.HostMemoryBytes, Gives(node, size)));
        if (size.ImageRoomFloorBytes is { } room) floors.Add(new NodeFloor(StopImageRoom, room, ImageMost(node), HasImageRoom(node, size, livePlaced)));
        if (size.DownloadFloorBytesPerSecond is { } link) floors.Add(new NodeFloor(StopDownload, link, node.DownloadBytesPerSecond, HasLink(node, size)));
        return new SizeFloors(size.Name, floors.All(f => f.Met), floors);
    })];

    /// <summary>
    /// What a queued order waits for (spec#272), in get-menu's words, from the floors it was queued with (its device memory, compute, host
    /// memory, disk and node floors, and the device names of the offers it accepts) and what it asked, on the nodes it has not tried (a
    /// node that failed an earlier attempt is never given it again, as market-pm's Tried): <see cref="WaitNotOffered"/> when no such
    /// node on the market serves those floors; else each of <see cref="WaitNetwork"/>, <see cref="WaitPort"/>, <see cref="WaitLand"/> and
    /// <see cref="WaitImage"/> that no node serving them gives; else <see cref="ShortDisk"/> when none of those has its disk free; else why
    /// they have no free device (<see cref="ShortOf"/>). Empty while one could take it now, which market-pm does within moments. Reasons
    /// only, never a node or a figure.
    /// </summary>
    public static IReadOnlyList<string> WaitsFor(Order order, Menu menu, IReadOnlyList<NodeRecord> keyedNodes, IReadOnlyList<Order> livePlaced, IReadOnlyList<Order>? pendingOutputs = null)
    {
        var names = order.Accepted.SelectMany(a => a.DeviceNames ?? []).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var floors = new Size(order.Asked ?? order.Size, null, order.MemoryBytes, new Compute(order.ComputeApi, order.ComputeVersion), order.HostMemoryBytes, 1, 0,
            order.DiskBytes, order.Accepted.Count > 0 ? names : null, order.ImageRoomFloorBytes, order.DownloadFloorBytesPerSecond);
        var tried = order.Attempts.Select(a => a.NodeId).OfType<string>().ToHashSet();
        var serving = keyedNodes.Where(n => !tried.Contains(n.Id) && Serves(n, floors, menu, livePlaced)).ToList();
        if (serving.Count == 0) return [WaitNotOffered];
        var missing = new List<string>();
        if (!serving.Any(n => GivesNetwork(n, order.Network))) missing.Add(WaitNetwork);
        if (!serving.Any(n => GivesPort(n, order.Port))) missing.Add(WaitPort);
        if (!serving.Any(n => GivesLand(n, order.Land))) missing.Add(WaitLand);
        if (!serving.Any(n => HoldsImage(n, order.ImageBytes))) missing.Add(WaitImage);
        if (missing.Count > 0) return missing;
        var giving = serving.Where(n => GivesNetwork(n, order.Network) && GivesPort(n, order.Port) && GivesLand(n, order.Land) && HoldsImage(n, order.ImageBytes)).ToList();
        if (!giving.Any(n => HasDiskRoom(n, floors))) return [ShortDisk];
        return ShortOf(floors, menu, giving, livePlaced, pendingOutputs);
    }

    /// <summary>
    /// The nodes an account's orders may go to: every node, or, while market.own_nodes_only holds (spec#290), only those registered on
    /// the account, a person's or a workspace's. market-pm places by the same rule.
    /// </summary>
    public static IReadOnlyList<NodeRecord> Own(IReadOnlyList<NodeRecord> nodes, string account, bool ownOnly) =>
        ownOnly ? [.. nodes.Where(n => string.Equals(n.AccountId, account, StringComparison.Ordinal))] : nodes;

    /// <summary>
    /// The accepted offer an order by its account's own card is written with (spec#291, the private fleet): run-job's Model, a card a node of the
    /// account reports, at no price, since own cards are paid by the month. No menu offer or filter is ever named so (<see cref="Menu.Problems"/>),
    /// and an order that accepts it is placed only on a node of its own account, whatever market.own_nodes_only says (<see cref="For"/>), as
    /// market-pm places it.
    /// </summary>
    public const string OwnOffer = "own";

    /// <summary>Whether an order was taken by its account's own card (<see cref="OwnOffer"/>).</summary>
    public static bool ByOwnCard(Order order) => order.Accepted.Any(a => string.Equals(a.Offer, OwnOffer, StringComparison.Ordinal));

    /// <summary>The nodes an order may go to: its account's own (<see cref="Own"/>) while market.own_nodes_only holds or it was taken by an own card, else every node.</summary>
    public static IReadOnlyList<NodeRecord> For(Order order, IReadOnlyList<NodeRecord> nodes, bool ownOnly) => Own(nodes, order.AccountId, ownOnly || ByOwnCard(order));

    /// <summary>
    /// The card models on an account's own nodes (spec#291), what get-menu's own_models lists and run-job's Model takes: one per device name the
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
    /// The floors an order by an own card is held to (spec#291): the card by its name, its device memory and compute API as its readings say,
    /// the host memory its job holds of the node's job memory (market.own_job_memory_bytes, spec#312), which the node gives it and placement
    /// counts as it counts any order's, no node floor (the account's own machines are its own to size), the disk the order holds and no price.
    /// </summary>
    public static Size OwnCard(OwnModel model, long? diskBytes, long hostMemoryBytes) =>
        new(OwnOffer, null, model.MemoryBytes, new Compute(model.Api, null), hostMemoryBytes, 1, 0, diskBytes, [model.Name]);

    /// <summary>
    /// The disk an order by an own card takes unless its DiskBytes names another (spec#291): market.own_disk_bytes (spec#308), never a size's,
    /// which is what the marketplace sells and can be more than a team's freshly onboarded machine has free. get-menu's own_models states it and counts by it.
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
    /// What a node's owner reads of each device on the host space, and the administrators on the fleet's: the sizes it is sold as now
    /// (every size whose floors it and its node meet, as get-menu offers them; the market places an order on the smallest device that
    /// holds it), and the next size up, with every floor that stops it and by how much, the node's latest free disk among them when it
    /// is under the size's disk, and its node floors (spec#287), an order of <paramref name="livePlaced"/> on it holding its image room. A
    /// device with no size above the largest it meets has no next.
    /// </summary>
    public static IReadOnlyList<DeviceSizes> Sizes(NodeRecord node, Menu menu, IReadOnlyList<Order>? livePlaced = null)
    {
        var sizes = menu.Sizes.OrderBy(s => s.MemoryBytes).ToList();
        var result = new List<DeviceSizes>();
        foreach (var device in node.Devices.OfType<JsonObject>())
        {
            if (BestEvents.Text(device, "id") is not { } id) continue;
            var meets = sizes.Where(s => Fits(device, s) && Takes(node, s, livePlaced)).ToList();
            var sold = meets.Select(s => s.Name).ToList();
            var largest = meets.Count > 0 ? meets[^1] : null;
            var next = sizes.FirstOrDefault(s => largest is null || s.MemoryBytes > largest.MemoryBytes);
            var name = BestEvents.Text(device, "name")?.Trim();
            var offer = menu.Offers.FirstOrDefault(o => Named(device, o.DeviceNames));
            result.Add(new DeviceSizes(id, sold, next is null ? null : new NextSize(next.Name, Stops(device, node, next, livePlaced)), name is { Length: > 0 } ? name : null, offer?.Id));
        }
        return result;
    }

    /// <summary>The floors of a size a device or its node does not meet, each with what it takes and what there is.</summary>
    private static IReadOnlyList<Stop> Stops(JsonObject device, NodeRecord node, Size size, IReadOnlyList<Order>? livePlaced)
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
        if (!HasImageRoom(node, size, livePlaced))
            stops.Add(new Stop(StopImageRoom, NeedsBytes: size.ImageRoomFloorBytes, HasBytes: ImageMost(node)));
        if (!HasLink(node, size))
            stops.Add(new Stop(StopDownload, NeedsBytes: size.DownloadFloorBytesPerSecond, HasBytes: node.DownloadBytesPerSecond));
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

/// <summary>One device of a node as its owner reads it: the sizes it is sold as (smallest first; none when it meets no size) and the next size up, if any.</summary>
/// <summary>A device's sizes, its reported name, and the offer that names it (spec#257): null when none does, so it sells as nothing.</summary>
public sealed record DeviceSizes(string Device, IReadOnlyList<string> SellsAs, NextSize? Next, string? Name = null, string? Offer = null);

/// <summary>One size's node floors on a node (spec#287): whether it meets every one, and each.</summary>
public sealed record SizeFloors(string Size, bool Met, IReadOnlyList<NodeFloor> Floors);

/// <summary>A card model on an account's own nodes (spec#291): its name as they report it, the least device memory of its cards and their compute API.</summary>
public sealed record OwnModel(string Name, long MemoryBytes, string Api);

/// <summary>One node floor of a size: what it needs, what the node has (null when it said none) and whether that meets it.</summary>
public sealed record NodeFloor(string Floor, long Needs, long? Has, bool Met);

/// <summary>The next size up from what a device is sold as, and every floor that stops it.</summary>
public sealed record NextSize(string Size, IReadOnlyList<Stop> StoppedBy);

/// <summary>
/// A floor a device or its node does not meet: device_memory, host_memory and disk with the bytes it takes (device memory less the
/// tolerance) and the bytes there are (host memory null when the node did not say; disk the node's latest free disk), image_room with the
/// image it must pull and the most it does (null when it said neither), download with the bytes a second its link must have and what it
/// measured (null when it measured none), compute with the API and version it takes and the device's own (null when it offers no such API).
/// </summary>
public sealed record Stop(string Floor, long? NeedsBytes = null, long? HasBytes = null, string? NeedsCompute = null, string? HasCompute = null);
