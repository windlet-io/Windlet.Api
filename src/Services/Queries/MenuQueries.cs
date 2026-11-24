using Windlet.Contracts;
using Windlet.Contracts.Model;
using Windlet.Contracts.Model.Platform;
using Windlet.Services.Platform;

namespace Windlet.Services.Queries;

/// <summary>The public reads: the menu, and what a person should hear before they approve an agent.</summary>
public static class MenuQueries
{
    public const string SizeSchema = $$"""
        {
          "type": "object",
          "required": ["name", "memory_bytes", "compute", "share", "price_per_second", "offered", "available_now"],
          "properties": {
            "name": { "type": "string" },
            "description": { "type": "string" },
            "memory_bytes": { "type": "integer", "description": "The device memory the size reserves for its job" },
            "compute": { "type": "object", "properties": { "api": { "type": "string" }, "version": { "type": "string" } } },
            "host_memory_bytes": { "type": "integer" },
            "share": { "type": "number", "description": "The part of a card's compute the size stands for: 1 for a whole card" },
            "price_per_second": { "type": "number", "description": "What a second costs, in the menu's currency, the fee included; 0 while get-menu's charged is false: no order is charged" },
            "disk_bytes": { "type": "integer", "description": "The disk the size includes for /input, /output and /work; run-job's DiskBytes asks for more" },
            {{NodeFloorProperties}},
            "offered": { "type": "boolean", "description": "Whether some device of the platform could hold it, on a node whose jobs share at least its host memory (a node that names none gives no size with a host memory floor), up or not, and whatever its build's contract: short_of says when such a node cannot take an order now" },
            "available_now": { "type": "boolean", "description": "Whether one has the room now: a free device, on a node whose running orders leave its host memory free, that neither drains to upgrade itself nor is held for its build's contract" },
            "free_share": { "type": ["number", "null"], "minimum": 0, "maximum": 1, "description": "How much of the size's room is free now, 0 to 1: of the devices that serve it (on the nodes that are up and sell it; a card serves every size whose floors it meets, so one booked for small leaves medium and large too), the share that could start it at once. 1 when all are free, 0 when an order would queue; null when it is not offered" },
            "short_of": { "type": "array", "items": { "type": "string", "enum": ["booked", "owner", "disk", "draining", "contract", "down"] }, "description": "Why a size that is offered has no device free now, every reason that holds; empty when one is free, or when it is not offered. booked: running orders hold the devices that serve it, or the host memory or disk those devices need, and it passes as they end. owner: a host is using its own card, and it passes when they stop. disk: a node's free disk, as it last read, is under the size's disk_bytes, so unless a running order's own files are what fills it, it waits on its host, who may not free it. draining: a node is upgrading itself, and takes no new order until it has. contract: a node's build is too old to take an order until its host upgrades it. down: no node that serves it is up. An order waits for any of these; with only disk, contract or down nothing is sure to end in time, so it may end unplaced at its deadline, at no charge." },
            "disk_most_bytes": { "type": ["integer", "null"], "description": "The most run-job's DiskBytes can get now for this size, in bytes, rounded down to the platform's market.menu_step_bytes (exact when it is 0): the largest free disk, less what its orders hold, of the nodes that could start the size at once, or when none could (short_of says why) the free disk of those it can be placed on with what their orders hold given back, which is what it can get as they end, and never past max_disk_bytes (the size's own disk_bytes when the menu sells no more). An order for more than this waits for a node with more disk, even with a device free. For a caller a door authenticated only. It says what is true now and promises nothing. Under disk_bytes: no node has room even for the size's own now. Null: a node it can be placed on says nothing, or there is none, so nothing is known either way." },
            "image_most_bytes": { "type": ["integer", "null"], "description": "The largest image any node an order of the size can be placed on pulls now, in bytes, rounded down to the platform's market.menu_step_bytes (exact when it is 0): the room left on the disk its engine pulls to or its limit, whichever is lower. For a caller a door authenticated only. An image takes more unpacked than its layers, so one near this figure may still not fit: a node that runs out gives its pull up, nothing is billed, and it is placed on another. 0: under one step is left, and a smaller image may still fit. Null: a node it can be placed on says nothing, or there is none, so nothing is known either way." },
            "download_bytes_per_second": {
              "type": ["object", "null"],
              "description": "How fast the nodes that are up and serve the size downloaded at their last speed test, in bytes a second, as a range since an order is for a size and never a node; null when none has measured one, so the rate is unknown. It measures the path to the platform's registry, which stands in for the fetch of inputs and of an image: a real fetch may differ. measured_since is the oldest of those tests, which may be hours or days old. Size Inputs and the image against low and get-menu's input_seconds.",
              "properties": { "low": { "type": "integer" }, "high": { "type": "integer" }, "measured_since": { "type": "string", "format": "date-time" } }
            },
            "devices": { "type": "integer", "description": "Signed in only: how many devices serve the size now, free_share's whole" },
            "devices_free": { "type": "integer", "description": "Signed in only: how many of them could start it at once" }
          }
        }
        """;

    /// <summary>The room an offer or a filter has, told as a size's is.</summary>
    /// <summary>A size's node floors as get-menu tells them (spec#287), on a size and on an offer or a filter, which take the floors of the size their device memory makes them.</summary>
    private const string NodeFloorProperties = """
        "image_room_floor_bytes": { "type": ["integer", "null"], "description": "The least image every node offered at it pulls (spec#287): an image of this many bytes or fewer, as the registry holds its layers, is pulled wherever it is placed. Null or absent: no floor, so a node may pull less (image_most_bytes says what they pull now)." },
        "download_floor_bytes_per_second": { "type": ["integer", "null"], "description": "The least speed, in bytes a second, every node offered at it measured to the platform's registry (spec#287): an image of image_room_floor_bytes arrives in at most that over this, and inputs of up to this times input_seconds arrive before an order's window ends. Null or absent: no floor (on a size, download_bytes_per_second says what its nodes measured)." }
        """;

    private const string RoomProperties = """
            "offered": { "type": "boolean", "description": "Whether some card it accepts is on the market, on a node that gives its host memory, up or not: short_of says when none can take an order now" },
            "available_now": { "type": "boolean", "description": "Whether a card it accepts has the room now: free, on a node that is up, neither draining nor held for its build's contract, whose running orders leave its host memory and disk" },
            "free_share": { "type": ["number", "null"], "minimum": 0, "maximum": 1, "description": "How much of its cards could start an order at once, 0 to 1; null when it is not offered" },
            "short_of": { "type": "array", "items": { "type": "string", "enum": ["booked", "owner", "disk", "draining", "contract", "down"] }, "description": "Why it is offered and has no card free now, every reason that holds, as a size's short_of says them; empty when one is free or it is not offered" },
            "devices": { "type": "integer", "description": "Signed in only: how many cards it accepts are up on the market" },
            "devices_free": { "type": "integer", "description": "Signed in only: how many of them could start an order at once" },
            "disk_most_bytes": { "type": ["integer", "null"], "description": "Signed in only: the most run-job's DiskBytes can get now for an order of it, as a size's disk_most_bytes says it, a filter's by its own floors on the cards its offers name. It promises nothing" },
            "image_most_bytes": { "type": ["integer", "null"], "description": "Signed in only: the largest image a node it can be placed on pulls now, as a size's image_most_bytes says it, a filter's by its own floors on the cards its offers name. Null: nothing is known either way" }
        """;

    private const string ComputeProperty = """
            "compute": { "type": "object", "properties": { "api": { "type": "string", "description": "cuda or rocm: the API an order's image must be built for" }, "version": { "type": ["string", "null"], "description": "The least version a card's driver offers; null takes any" } } }
        """;

    public const string OfferSchema = $$"""
        {
          "type": "object",
          "required": ["id", "model", "title", "memory_bytes", "compute", "price_per_second", "price_per_hour", "offered", "available_now", "short_of"],
          "properties": {
            "id": { "type": "string", "description": "The offer's name, the model's slug, such as rtx-5090" },
            "model": { "type": "string", "description": "The GPU model every card of the offer is, such as RTX 5090: an order of it runs on one of them, on whichever host has one free, never named" },
            "title": { "type": "string", "description": "How the offer reads in a list: model, device memory, compute API and version" },
            "description": { "type": ["string", "null"] },
            "memory_bytes": { "type": "integer", "description": "The card's device memory, the whole of it the job's" },
            {{ComputeProperty}},
            "host_memory_bytes": { "type": ["integer", "null"], "description": "The host memory an order of it is given" },
            "disk_bytes": { "type": ["integer", "null"], "description": "The disk an order of it includes for /input, /output and /work" },
            "price_per_second": { "type": "number", "description": "What a second of it costs, in the menu's currency, the fee included; 0 while get-menu's charged is false: no order is charged" },
            "price_per_hour": { "type": "number", "description": "The same price for an hour, as the catalogue shows it; a job is billed by the second; 0 while get-menu's charged is false: no order is charged" },
            {{NodeFloorProperties}},
            {{RoomProperties}}
          }
        }
        """;

    public const string FilterSchema = $$"""
        {
          "type": "object",
          "required": ["id", "memory_bytes", "compute", "offers", "offered", "available_now", "short_of"],
          "properties": {
            "id": { "type": "string", "description": "The filter's name, after what it promises, such as cuda-24gb" },
            "description": { "type": ["string", "null"] },
            "memory_bytes": { "type": "integer", "description": "The least device memory of the offers it accepts" },
            {{ComputeProperty}},
            "host_memory_bytes": { "type": ["integer", "null"], "description": "The least host memory of the offers it accepts" },
            "disk_bytes": { "type": ["integer", "null"], "description": "The least disk of the offers it accepts" },
            "offers": { "type": "array", "items": { "type": "string" }, "description": "The offers it accepts, every one meeting all its floors, cheapest first: an order of it is placed on the cheapest of their cards that is free, at that offer's price" },
            "price_per_second": { "type": ["object", "null"], "description": "The cheapest and the dearest of its offers' prices per second: what an order of it would pay depends on the card it runs on; both 0 while get-menu's charged is false: no order is charged", "properties": { "low": { "type": "number" }, "high": { "type": "number" } } },
            "price_per_hour": { "type": ["object", "null"], "description": "The same range for an hour; both 0 while get-menu's charged is false", "properties": { "low": { "type": "number" }, "high": { "type": "number" } } },
            {{NodeFloorProperties}},
            {{RoomProperties}}
          }
        }
        """;

    /// <summary>get-menu's answer: what the streams push as the menu too (<see cref="LiveTelemetry"/>). With an account, while
    /// market.own_nodes_only holds, of that account's own nodes alone (spec#290), and with the cards on its own nodes (spec#291).</summary>
    public static async Task<object> ReadAsync(Menu menu, IMarketStore market, IAccountStore accounts, bool counts, string? account = null) => (await TryReadAsync(menu, market, accounts, counts, account: account)).Answer;

    /// <summary>The menu, and whether the store answered. A store that cannot answer leaves the menu readable for a query (nothing
    /// is said to be offered or free that was not seen), but it is not the market's state, so the streams never tell it. The counts
    /// only for a caller a door authenticated (<see cref="Views.MenuView"/>). With it, the disk each node's orders hold
    /// (<see cref="Placement.HeldDisk"/>), by node id, which the streams' feeder weighs a node's next free disk by, and the menu as the
    /// settings hold it, whose sizes' disks it weighs by (spec#241). With open, also the same read as a caller with no credential gets
    /// it, never with the counts: what the public surface's stream tells (spec#278); null when not asked for. And the live orders placed
    /// on a node, which the feeder tells each started one's device readings to its account by (spec#279). While market.own_nodes_only
    /// holds (spec#290), the answer for an account is of its own nodes alone. An account's answer also lists the cards on its own nodes
    /// (own_models, spec#291), whatever the setting. Mine gives any account's answer, with the counts, from the same read, which the feeder
    /// tells each account's stream; null when the store could not be read.</summary>
    public static async Task<(bool Read, object Answer, object? Open, IReadOnlyDictionary<string, long> HeldDisk, Menu Shown, IReadOnlyList<Order> Placed, Func<string, object>? Mine)> TryReadAsync(Menu menu, IMarketStore market, IAccountStore accounts, bool counts, bool open = false, string? account = null)
    {
        var (pricesRead, prices) = await accounts.TryGetPlatformSettingsAsync();
        var (nodesRead, nodes) = await market.TryGetKeyedNodesAsync();
        var (ordersRead, placed) = nodesRead ? await market.TryGetLivePlacedOrdersAsync() : (false, []);
        var (outputsRead, outputs) = ordersRead ? await market.TryGetPendingOutputOrdersAsync() : (false, []);
        var read = pricesRead && nodesRead && ordersRead && outputsRead;
        var shown = pricesRead ? menu.SetBy(prices) : menu;
        var ownOnly = pricesRead && PlatformSettings.OwnNodesOnly(prices);
        // A stranger's menu fails closed: unread settings may hold market.own_nodes_only (spec#295).
        var closedToStrangers = !pricesRead || ownOnly;
        var held = read ? nodes.ToDictionary(n => n.Id, n => Placement.HeldDisk(n.Id, placed, outputs), StringComparer.Ordinal) : new Dictionary<string, long>();
        object ViewOf(IReadOnlyList<NodeRecord> ns, bool told, string? of = null, bool closed = false) => Views.MenuView(closed ? new Menu() : shown, size =>
        {
            if (!read) return (false, false, 0, 0);
            var (offered, available) = Placement.Room(size, shown, ns, placed, outputs);
            var (devices, free) = Placement.Count(size, shown, ns, placed, outputs);
            return (offered, available, devices, free);
        }, told, pricesRead ? PlatformSettings.Sites(prices) : PlatformSettings.DefaultSites.Split(','),
            read ? [.. shown.Sizes.Where(s => ns.Any(n => Placement.Serves(n, s, shown, placed) && Placement.HasDiskRoom(n, s) && Placement.GivesNetwork(n, MarketCommands.Sites))).Select(s => s.Name)] : [],
            read ? [.. shown.Sizes.Where(s => ns.Any(n => Placement.Serves(n, s, shown, placed) && Placement.HasDiskRoom(n, s) && Placement.GivesPort(n, MarketCommands.AnyPort))).Select(s => s.Name)] : [],
            PlatformSettings.Value(pricesRead ? prices : [], PlatformSettings.JobsRelayGibPerOrder),
            read ? [.. shown.Sizes.Where(s => ns.Any(n => Placement.Serves(n, s, shown, placed) && Placement.HasDiskRoom(n, s) && Placement.GivesLand(n, true))).Select(s => s.Name)] : [],
            PlatformSettings.Value(pricesRead ? prices : [], PlatformSettings.StorageInputSeconds),
            size => read ? DownloadOf(size, shown, ns, placed) : null,
            size => read ? ImageMostOf(size, shown, ns, placed) : null,
            size => read ? Placement.ShortOf(size, shown, ns, placed, outputs) : [],
            size => read ? DiskMostOf(size, shown, ns, placed, outputs) : null,
            ServedBy(ns, n => Placement.GivesNetwork(n, MarketCommands.Sites)),
            ServedBy(ns, n => Placement.GivesPort(n, MarketCommands.AnyPort)),
            ServedBy(ns, n => Placement.GivesLand(n, true)),
            of is null ? null : OwnModelsOf(of),
            // Every order runs on its account's own nodes, and one there costs nothing (spec#293): no price is charged (spec#315).
            !ownOnly);
        IReadOnlyList<NodeRecord> MarketOf(string a) => ownOnly ? Placement.Own(nodes, a, true) : nodes;
        var answer = account is not null ? ViewOf(MarketOf(account), counts, account) : !counts && closedToStrangers ? ViewOf([], false, closed: true) : ViewOf(nodes, counts);
        Func<string, object>? mine = read ? a => ViewOf(MarketOf(a), true, a) : null;
        return (read, answer, open ? (closedToStrangers ? ViewOf([], false, closed: true) : ViewOf(nodes, false)) : null, held, shown, read ? placed : [], mine);

        // The cards on the account's own nodes (spec#291), whatever market.own_nodes_only says, each counted by the floors run-job's Model holds an order of it to.
        IReadOnlyList<object> OwnModelsOf(string a)
        {
            var own = Placement.Own(nodes, a, true);
            return [.. Placement.OwnModels(own).Select(m =>
            {
                var disk = Placement.OwnDisk(shown);
                var card = Placement.OwnCard(m, disk, shown.OwnJobMemoryBytes);
                var (devices, free) = read ? Placement.Count(card, shown, own, placed, outputs) : (0, 0);
                // Why none is free and the most disk an order may name now, as a size says them (spec#346): a card free on a node short of
                // disk_bytes reads none free, and an order naming less still goes there.
                return (object)new
                {
                    model = m.Name, memory_bytes = m.MemoryBytes, compute = new { api = m.Api }, disk_bytes = disk, devices, devices_free = free,
                    short_of = read ? Placement.ShortOf(card, shown, own, placed, outputs) : [],
                    disk_most_bytes = read ? OwnDiskMostOf(card, shown, own, placed, outputs) : null
                };
            })];
        }

        // An offer by its own floors, a filter by what its orders are placed by (Menu.FloorsOf), as market-pm places each, on a node with its disk free (spec#272).
        Views.Served ServedBy(IReadOnlyList<NodeRecord> ns, Func<NodeRecord, bool> gives) => !read ? Views.Served.None : new(
            [.. shown.Offers.Where(o => ns.Any(n => gives(n) && Placement.Serves(n, o.Floors, shown, placed) && Placement.HasDiskRoom(n, o.Floors))).Select(o => o.Id)],
            [.. shown.Filters.Where(f => ns.Any(n => gives(n) && Placement.Serves(n, shown.FloorsOf(f), shown, placed) && Placement.HasDiskRoom(n, shown.FloorsOf(f)))).Select(f => f.Id)]);
    }

    /// <summary>
    /// The most disk an order of a size can get now (spec#242): the largest free disk, less what its orders hold, of the nodes that could
    /// start it at once, or when none could their free disk with nothing held, since what holds it then ends with the booking that holds the device. In
    /// whole steps of the menu's <see cref="Menu.StepBytes"/> so a renter reads no other account's order off a node's disk, though never under the size's
    /// own disk on a node that holds it, and no more than the menu sells; null when none of them says, or one of them does not, whose disk
    /// is not checked at all.
    /// </summary>
    /// <summary>
    /// The most disk an order by Model may name and not be held by disk (spec#346): the free disk of the account's node with the most of it,
    /// less what its orders hold, never past what run-job takes. To the byte, with no step: the nodes are the account's own, and a step
    /// under the figure would read as none. Null when no node of its with the card is up, or one of them has not said its free disk.
    /// </summary>
    internal static long? OwnDiskMostOf(Size card, Menu menu, IReadOnlyList<NodeRecord> own, IReadOnlyList<Order> placed, IReadOnlyList<Order> outputs)
    {
        var can = own.Where(n => n.State == NodeStates.Up && !n.Draining && !NodeContract.Held(n) && Placement.Serves(n, card, menu, placed)).ToList();
        if (can.Count == 0 || can.Any(n => n.FreeDiskBytes is null)) return null;
        var left = can.Max(n => Math.Max(0, n.FreeDiskBytes!.Value - Placement.HeldDisk(n.Id, placed, outputs)));
        return (menu.MaxDiskBytes ?? card.DiskBytes) is { } most ? Math.Min(left, most) : left;
    }

    internal static long? DiskMostOf(Size size, Menu menu, IReadOnlyList<NodeRecord> nodes, IReadOnlyList<Order> placed, IReadOnlyList<Order> outputs)
    {
        var can = nodes.Where(n => n.State == NodeStates.Up && !n.Draining && !NodeContract.Held(n) && Placement.Serves(n, size, menu, placed)).ToList();
        var now = can.Where(n => Placement.StartsNow(n, size, placed, outputs)).ToList();
        var said = now.Count > 0 ? now : can;
        if (said.Count == 0 || said.Any(n => n.FreeDiskBytes is null)) return null;
        var left = said.Max(n => Math.Max(0, n.FreeDiskBytes!.Value - (now.Count > 0 ? Placement.HeldDisk(n.Id, placed, outputs) : 0)));
        var most = menu.Stepped(left);
        if (size.DiskBytes is { } own && left >= own) most = Math.Max(most, own);
        return (menu.MaxDiskBytes ?? size.DiskBytes) is { } sold ? Math.Min(most, sold) : most;
    }

    /// <summary>The range of the last speed tests of the nodes that are up and serve a size, and the oldest of them; null when none of them measured one. A range, since an order is for a size and never a node.</summary>
    private static (long Low, long High, DateTime MeasuredSince)? DownloadOf(Size size, Menu menu, IReadOnlyList<NodeRecord> nodes, IReadOnlyList<Order> placed)
    {
        var measured = nodes.Where(n => n.State == NodeStates.Up && Placement.Serves(n, size, menu, placed) && n.DownloadBytesPerSecond is not null && n.DownloadMeasuredAt is not null).ToList();
        return measured.Count == 0
            ? null
            : (measured.Min(n => n.DownloadBytesPerSecond!.Value), measured.Max(n => n.DownloadBytesPerSecond!.Value), measured.Min(n => n.DownloadMeasuredAt!.Value));
    }

    /// <summary>
    /// The largest image any node an order of a size can be placed on pulls now, in whole steps of the menu's <see cref="Menu.StepBytes"/>, so a renter
    /// reads no other account's image off a node's disk; null when none of them says, or one of them says no limit at all.
    /// </summary>
    private static long? ImageMostOf(Size size, Menu menu, IReadOnlyList<NodeRecord> nodes, IReadOnlyList<Order> placed)
    {
        var said = nodes.Where(n => n.State == NodeStates.Up && !n.Draining && !NodeContract.Held(n) && Placement.Serves(n, size, menu, placed)).Select(Placement.ImageMost).ToList();
        return said.Count == 0 || said.Any(most => most is null) ? null : menu.Stepped(said.Max()!.Value);
    }

    public static void RegisterWith(QueryEndpoint endpoint, Menu menu, IMarketStore market, IAccountStore accounts, AppSettings settings)
    {
        endpoint.Register(new QueryRegistration(
            Schema: "get-menu",
            Version: "1.0",
            Description: "charged says whether an order is charged at all: false while the platform's market.own_nodes_only holds, when every order runs on the account's own nodes at no price and no price is told: every price it lists is then 0. With no credential, while the platform's market.own_nodes_only holds or its settings cannot be read, it lists nothing. On an account's route, own_models lists the cards on the account's own nodes, which run-job's Model orders by, placed only on them and at no price (the private fleet). While the platform's market.own_nodes_only holds, an account's menu counts only the nodes registered on it, a person's or a workspace's, since only they take its orders; the admin lane counts every node. The menu: the sizes a job may be ordered by, each with its name, its floors (device memory, compute API and version, host memory, disk) and its price per second in one currency, the fee included, the most disk an order may ask for and what each GiB past a size's own costs a second, whether the platform offers it and has room for it now, free_share, how much of its room is free (1 all, 0 an order queues), and short_of, why it has none: a booking that ends, or a node short of disk that may outlast an order's deadline. Signed in, each size, offer and filter also counts its devices (devices, devices_free) and says the most disk and the largest image an order of it can get now (disk_most_bytes, image_most_bytes); without a credential it never does. Beside the sizes, the catalogue: offers, one per GPU model pooled across every host's cards of it, each with its model, floors and its own price per second and per hour (no speed: how fast a job runs depends on the host and the job, so a renter compares models), and filters, floors with no price that accept every offer meeting them and give their price range, each with the same offered, available_now, free_share and short_of (and, signed in, devices and devices_free). A renter may read the GPU model, never the host, the node or the device. An order (run-job) names an offer, a filter or a size, and its receipt names what it was placed as and its price. It is told again as it changes, as Menu telemetry: with no credential on the public surface's events stream, without the counts, and on an account's events stream with them; a page or an agent that watches it opens a stream rather than reading it again. Takes no parameters; needs no credential.",
            ParametersSchema: $$"""
                {
                  "description": "The menu: each size's floors and price, whether it is offered and has room now, why it has none (short_of), and the windows and bounds an order is sized against. Each field below says what it means. Takes no parameters.",
                  "parameters": { "type": "object", "properties": {}, "additionalProperties": false },
                  "response": {
                    "type": "object",
                    "required": ["cloud", "charged", "currency", "sizes", "offers", "filters"],
                    "properties": {
                      "cloud": { "type": "string" },
                      "charged": { "type": "boolean", "description": "Whether an order is charged. False while the platform's market.own_nodes_only holds: every order then runs on the account's own nodes, at no price, by Model, offer, filter or size alike, so tell the person no price and quote none; every price below is then 0. True otherwise, or while the platform's settings cannot be read (spec#315)" },
                      "own_models": {
                        "type": ["array", "null"],
                        "description": "On an account's route only (null on the public surface and the admin lane): the cards on the nodes registered on the account, a person's or a workspace's, one per model as the nodes report it, up or not (spec#291, the private fleet). run-job's Model orders one by its model, placed only on those nodes and at no price. devices: how many of its cards are up on the account's nodes; devices_free: how many of them could start an order at once. Empty when the account has no node with a card.",
                        "items": {
                          "type": "object",
                          "required": ["model", "memory_bytes", "compute", "disk_bytes", "devices", "devices_free"],
                          "properties": {
                            "model": { "type": "string", "description": "The card's name as its node reports it: what run-job's Model takes" },
                            "memory_bytes": { "type": "integer", "description": "The least device memory its cards report" },
                            "compute": { "type": "object", "properties": { "api": { "type": "string" } } },
                            "disk_bytes": { "type": ["integer", "null"], "description": "The disk an order by this model takes unless run-job's DiskBytes names another, the platform's market.own_disk_bytes; devices_free counts by it, and by the host memory each job holds of its node's job memory, the platform's market.own_job_memory_bytes. An order by Model may also name Network, Port and Land, which job_network, job_port and job_land do not list by model: it goes to a node of the account's that gives them (get-node's job_network, job_port and job_land) and holds its image (get-node's image_bound_bytes), else it waits, saying network, port, land or image" },
                            "devices": { "type": "integer" },
                            "devices_free": { "type": "integer", "description": "The cards that could start an order of disk_bytes now: a node's free disk, less what its orders hold, can count for fewer than its free cards. None free while devices is not 0 does not say the cards are busy: short_of says why, and when it says disk an order naming a DiskBytes of disk_most_bytes or less can still go there" },
                            "short_of": { "type": "array", "items": { "type": "string", "enum": ["booked", "owner", "disk", "draining", "contract", "down"] }, "description": "Why none of its cards could start an order of disk_bytes now, every reason that holds, as a size's short_of says them; empty when one could. disk: a node's free disk is under disk_bytes, and the card may well be free: name a smaller DiskBytes, disk_most_bytes at most. booked: its cards run orders, or they hold the disk or the job memory. owner: its host is using the card. draining, contract: the node is upgrading or held. down: no node with the card is up" },
                            "disk_most_bytes": { "type": ["integer", "null"], "description": "The most disk an order by this model may name in run-job's DiskBytes and not be held by disk: the free disk of the account's node with the most of it, less what its orders hold, and no more than run-job takes. An order naming it or less still waits for a card while short_of says booked or owner. 0 when no node has any to give; null when no node of the account's with the card is up, or one has not said its free disk" }
                          }
                        }
                      },
                      "currency": { "type": ["string", "null"], "description": "ISO 4217; null when nothing is published" },
                      "max_disk_bytes": { "type": ["integer", "null"], "description": "The most disk an order may ask for with run-job's DiskBytes; null when no disk is sold past a size's own" },
                      "extra_disk_price_per_gib_second": { "type": ["number", "null"], "description": "What each GiB of an order's disk past its size's disk_bytes, rounded up, adds to its price per second, the fee included; 0 while charged is false" },
                      "input_seconds": { "type": ["integer", "null"], "description": "storage.input_seconds: how long an order has from its placement to its start, for its node to pull the image and fetch its Inputs together. Nothing is billed in that time. Past it the order is placed on another node, and after its last attempt it ends at no charge. Fetching takes about the bytes over a size's download_bytes_per_second, so what cannot fit at its low cannot be relied on." },
                      "job_network": {
                        "type": "object",
                        "description": "What run-job's Network sites gives: the sites such an order may download from over https, and the sizes, offers and filters a node on the market that offers it serves now with their disk free (a node short of it is short_of disk); an order for one it does not list waits for one and ends unplaced at its deadline, at no charge",
                        "properties": { "sites": { "type": "array", "items": { "type": "string" } }, "sizes": { "type": "array", "items": { "type": "string" } }, "offers": { "type": "array", "items": { "type": "string" } }, "filters": { "type": "array", "items": { "type": "string" } } }
                      },
                      "job_port": {
                        "type": "object",
                        "description": "What run-job's Port gives: the sizes, offers and filters a node on the market that offers ports serves now with their disk free, whose tunnel to the gateway is up; an order for one it does not list waits for one and ends unplaced at its deadline, at no charge. And how much one order's port may carry, both directions counted, in GiB",
                        "properties": { "sizes": { "type": "array", "items": { "type": "string" } }, "offers": { "type": "array", "items": { "type": "string" } }, "filters": { "type": "array", "items": { "type": "string" } }, "relay_gib_per_order": { "type": "integer" } }
                      },
                      "job_land": {
                        "type": "object",
                        "description": "What run-job's Land gives: the sizes, offers and filters a node on the market that offers it serves now with their disk free; an order for another waits, or ends unplaced at no charge.",
                        "properties": { "sizes": { "type": "array", "items": { "type": "string" } }, "offers": { "type": "array", "items": { "type": "string" } }, "filters": { "type": "array", "items": { "type": "string" } } }
                      },
                      "sizes": { "type": "array", "items": {{SizeSchema}} },
                      "offers": { "type": "array", "description": "The catalogue: one offer per GPU model, pooled across every host's cards of it, each with its own price. run-job orders one by Offer, and the filters by Filter.", "items": {{OfferSchema}} },
                      "filters": { "type": "array", "description": "The size filters: floors with no price of their own, each accepting every offer that meets them", "items": {{FilterSchema}} }
                    }
                  }
                }
                """,
            Execute: async (tenant, _) => QueryResult.Ok(await ReadAsync(menu, market, accounts, counts: tenant.Length > 0,
                account: tenant.Length > 0 && !string.Equals(tenant, settings.PlatformTenantId, StringComparison.Ordinal) ? tenant : null)),
            Scope: QueryLanes.Public));

        endpoint.Register(new QueryRegistration(
            Schema: "get-onboarding-info",
            Version: "1.0",
            Description: "What a person should hear before they approve an agent on their Windlet account, and the facts of the registration: what an account is, that approving an agent adds a key beside those the account holds, the terms and privacy notice, how long a code lives and how often to poll. Takes no parameters; needs no credential.",
            ParametersSchema: """
                {
                  "description": "Static onboarding facts. Takes no parameters.",
                  "parameters": { "type": "object", "properties": {}, "additionalProperties": false },
                  "response": {
                    "type": "object",
                    "properties": {
                      "service": { "type": "string" },
                      "account": { "type": "string" },
                      "verificationUri": { "type": "string", "format": "uri" },
                      "registrationTtlMinutes": { "type": "integer" },
                      "pollIntervalSeconds": { "type": "integer" },
                      "termsUrl": { "type": "string", "format": "uri" },
                      "privacyUrl": { "type": "string", "format": "uri" },
                      "keyModel": { "type": "string" },
                      "existingAccount": { "type": "string" }
                    }
                  }
                }
                """,
            Execute: (_, _) =>
            {
                var o = settings.Onboarding;
                return Task.FromResult(QueryResult.Ok(new
                {
                    service = "Windlet is a group's own GPUs, shared with people they know, run by them and their agents: a machine of theirs joins their account as a node, and a job ordered by its card runs only on those machines, at no price.",
                    account = "An account is the person's own: their orders and their nodes. Signing in with the site's own sign-in creates the account on the first visit. A workspace is an account of its own that several people work in, each with their own sign-in and key, with its own machines: create-workspace opens one, list-workspaces names the ones the person is in.",
                    verificationUri = o.VerificationUri,
                    registrationTtlMinutes = o.RegistrationTtlMinutes,
                    pollIntervalSeconds = o.PollIntervalSeconds,
                    termsUrl = o.TermsUrl,
                    privacyUrl = o.PrivacyUrl,
                    keyModel = "several-keys: approving a registration adds a key, named for this agent, and the account's other keys keep working. It holds 10 at most: past that the person revokes one first. Tell the person.",
                    existingAccount = "Nothing changes for you: register the same way. The activation page offers sign in as well as sign up; the key you receive is for the person's existing account, and its other agent keys keep working."
                }));
            },
            Scope: QueryLanes.Public));

        endpoint.Register(new QueryRegistration(
            Schema: "get-offers",
            Version: "1.0",
            Description: "The menu's offers and filters as set-offers takes them, for an administrator (behavioralstate/spec#257): each offer with the device names its cards are matched by, its floors and price, each filter with its floors and the offers it accepts at their price range, who set the lists and when (null while menu.json's hold), and unsold: each device name the nodes the market can place on (open and up, never a closed or lost one) report that no offer names, with how many such cards there are, since such a card sells as nothing until its name is added to an offer's device_names. Change them with set-offers, sending each list whole. Takes no parameters.",
            ParametersSchema: """
                {
                  "description": "The menu's offers and filters, with the device names. Takes no parameters.",
                  "parameters": { "type": "object", "properties": {}, "additionalProperties": false },
                  "response": {
                    "type": "object",
                    "required": ["currency", "offers", "filters", "unsold"],
                    "properties": {
                      "currency": { "type": "string" },
                      "offers": { "type": "array", "items": { "type": "object", "required": ["id", "model", "title", "device_names", "memory_bytes", "compute", "price_per_second", "price_per_hour", "cards"], "properties": {
                        "id": { "type": "string" }, "model": { "type": "string" }, "title": { "type": "string" }, "description": { "type": ["string", "null"] },
                        "device_names": { "type": "array", "items": { "type": "string" } },
                        "memory_bytes": { "type": "integer" }, "compute": { "type": "object", "properties": { "api": { "type": "string" }, "version": { "type": ["string", "null"] } } },
                        "host_memory_bytes": { "type": ["integer", "null"] }, "disk_bytes": { "type": ["integer", "null"] },
                        "price_per_second": { "type": "number" }, "price_per_hour": { "type": "number" },
                        "cards": { "type": "integer", "description": "How many cards report one of its device names on the nodes the market can place on: open and up, never a closed or lost one" } } } },
                      "filters": { "type": "array", "items": { "type": "object", "required": ["id", "memory_bytes", "compute", "offers", "price_per_second"], "properties": {
                        "id": { "type": "string" }, "description": { "type": ["string", "null"] },
                        "memory_bytes": { "type": "integer" }, "compute": { "type": "object" }, "host_memory_bytes": { "type": ["integer", "null"] }, "disk_bytes": { "type": ["integer", "null"] },
                        "offers": { "type": "array", "items": { "type": "string" }, "description": "The offers it accepts, cheapest first" },
                        "price_per_second": { "type": "object", "properties": { "low": { "type": "number" }, "high": { "type": "number" } } },
                        "price_per_hour": { "type": "object", "properties": { "low": { "type": "number" }, "high": { "type": "number" } } } } } },
                      "offers_set": { "type": ["object", "null"], "description": "Who set the offers last and when; null while menu.json's hold", "properties": { "set_by": { "type": ["string", "null"] }, "set_at": { "type": "string", "format": "date-time" } } },
                      "filters_set": { "type": ["object", "null"], "description": "Who set the filters last and when; null while menu.json's hold", "properties": { "set_by": { "type": ["string", "null"] }, "set_at": { "type": "string", "format": "date-time" } } },
                      "unsold": { "type": "array", "description": "Device names reported by the nodes the market can place on (open and up) that no offer names, with how many such cards", "items": { "type": "object", "properties": { "device_name": { "type": "string" }, "cards": { "type": "integer" } } } }
                    }
                  }
                }
                """,
            Execute: async (_, _) =>
            {
                var (settingsRead, set) = await accounts.TryGetPlatformSettingsAsync();
                var (nodesRead, nodes) = await market.TryGetKeyedNodesAsync();
                if (!settingsRead || !nodesRead) return QueryResult.Unavailable("UNAVAILABLE", "The menu or the nodes could not be read; try again in a moment.");
                var shown = menu.SetBy(set);
                var names = nodes.Where(n => n.OnMarket && n.State == NodeStates.Up).SelectMany(n => n.Devices.OfType<System.Text.Json.Nodes.JsonObject>())
                    .Select(d => BestEvents.Text(d, "name")?.Trim()).OfType<string>().Where(n => n.Length > 0).ToList();
                int Cards(Offer o) => names.Count(n => o.DeviceNames.Any(d => string.Equals(d.Trim(), n, StringComparison.OrdinalIgnoreCase)));
                object? SetOf(string name) => set.FirstOrDefault(s => s.Name == name) is { } held ? new { set_by = held.SenderId, set_at = held.SetAt } : null;
                return QueryResult.Ok(new
                {
                    currency = shown.Currency,
                    offers = shown.Offers.Select(o => new
                    {
                        id = o.Id, model = o.Model, title = o.Title, description = o.Description, device_names = o.DeviceNames,
                        memory_bytes = o.MemoryBytes, compute = new { api = o.Compute.Api, version = o.Compute.Version }, host_memory_bytes = o.HostMemoryBytes, disk_bytes = o.DiskBytes,
                        price_per_second = o.PricePerSecond, price_per_hour = Math.Round(o.PricePerSecond * 3600, 6), cards = Cards(o)
                    }).ToArray(),
                    filters = shown.Filters.Select(f =>
                    {
                        var accepts = shown.Accepts(f);
                        var (low, high) = accepts.Count == 0 ? (0d, 0d) : (accepts.Min(o => o.PricePerSecond), accepts.Max(o => o.PricePerSecond));
                        return new
                        {
                            id = f.Id, description = f.Description, memory_bytes = f.MemoryBytes, compute = new { api = f.Compute.Api, version = f.Compute.Version },
                            host_memory_bytes = f.HostMemoryBytes, disk_bytes = f.DiskBytes, offers = accepts.Select(o => o.Id).ToArray(),
                            price_per_second = new { low, high }, price_per_hour = new { low = Math.Round(low * 3600, 6), high = Math.Round(high * 3600, 6) }
                        };
                    }).ToArray(),
                    offers_set = SetOf(PlatformSettings.MenuOffers),
                    filters_set = SetOf(PlatformSettings.MenuFilters),
                    unsold = names.Where(n => !shown.Offers.Any(o => o.DeviceNames.Any(d => string.Equals(d.Trim(), n, StringComparison.OrdinalIgnoreCase))))
                        .GroupBy(n => n, StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key, StringComparer.Ordinal)
                        .Select(g => new { device_name = g.Key, cards = g.Count() }).ToArray()
                });
            },
            Scope: QueryLanes.Admin));
    }
}
