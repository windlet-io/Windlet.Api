using System.Text;
using System.Text.Json.Nodes;
using CloudEventData;
using Microsoft.Extensions.Logging;
using Windlet.Contracts;
using Windlet.Contracts.Model;
using Windlet.Contracts.Model.Platform;

namespace Windlet.Services.Platform;

/// <summary>
/// Where a validated command of the MARKET goes: to Windlet.Market's queue, as the component's own command (behavioralstate/spec#127).
/// The envelope is the component's (source <c>market</c>, the schema's dataschema, the platform's clock as its <c>time</c>) and
/// the payload only the fields the component's schema declares. The edge writes what it alone knows after validation: an
/// order's floors and price from the menu, who sent it, a node key's hash (the key is minted here and shown once). The market
/// refuses silently, so the edge refuses in words first, reading the orders and the nodes from the index. A command a person
/// or an agent reads back at once (an order, a stop, a node's key) answers once its effect shows in the index; a node's own
/// reports do not wait, nor do the market's process manager's decisions (platform-scope: its next tick reads the board again).
/// A node's readings and its jobs' logs are not the market's: they are telemetry, published to the readings exchange
/// (<see cref="IReadingsBus"/>) and the logs exchange (<see cref="ILogsBus"/>).
/// </summary>
public sealed class MarketCommands(ICommandBus bus, IReadingsBus readings, ILogsBus logs, INodeLogs nodeLogs, IMarketStore market, IStorageStore storage, IAccountStore accounts, Menu menu, StackCatalogue stacks, IImageSizes images, INodeReleases releases, NodeUpgradeModes upgrades, CommandAnswers answers, AppSettings settings, ILogger<MarketCommands> logger) : IMessageSender
{
    /// <summary>The commands the market takes, each with the fields its schema declares (Windlet.Market's src/Adapter/Schemas).</summary>
    public static readonly IReadOnlyDictionary<string, string[]> Fields = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
    {
        ["run-job"] = ["CorrelationId", "TenantId", "Size", "Asked", "Accepted", "Image", "Args", "DeadlineSeconds", "MemoryBytes", "ComputeApi", "ComputeVersion", "HostMemoryBytes", "DiskBytes", "ImageBytes", "ImageRoomFloorBytes", "DownloadFloorBytesPerSecond", "Network", "Sites", "Port", "Endpoint", "Land", "Inputs", "ResolvedInputs", "PricePerSecond", "Currency"],
        ["stop-job"] = ["CorrelationId", "TenantId"],
        ["register-node"] = ["TenantId", "Name", "KeyHash"],
        ["revoke-node-key"] = ["TenantId", "Node"],
        ["report-facts"] = ["TenantId", "Node", "Facts"],
        ["place-job"] = ["CorrelationId", "TenantId", "NodeId", "Node", "NodeTenantId", "Device", "Offer"],
        ["fail-job"] = ["CorrelationId", "TenantId", "Why", "NodeId"],
        ["stop-overdue-job"] = ["CorrelationId", "TenantId"],
        ["end-unconfirmed-stop"] = ["CorrelationId", "TenantId"],
        ["mark-node-up"] = ["TenantId", "Node"],
        ["mark-node-lost"] = ["TenantId", "Node"],
        ["mark-node-idle"] = ["TenantId", "Node", "Since"],
        ["mark-node-active"] = ["TenantId", "Node"],
        ["onboard-node"] = ["TenantId", "Name", "TokenHash", "ExpiresAt"],
        ["claim-onboarding"] = ["TenantId", "Node", "TokenHash", "KeyHash", "Opens"],
        ["open-node"] = ["TenantId", "Node"],
        ["close-node"] = ["TenantId", "Node"],
        ["retire-node"] = ["TenantId", "Node"],
        ["set-node-setting"] = ["TenantId", "Node", "Name", "Value"],
        ["store-job-output"] = ["CorrelationId", "TenantId", "Bytes", "Files", "FilesTruncated", "Seconds"],
        ["fail-job-output"] = ["CorrelationId", "TenantId", "Reason"],
        ["forget-job-output"] = ["CorrelationId", "TenantId"],
        ["land-job-result"] = ["CorrelationId", "TenantId", "Name", "Bytes", "Sha256"]
    };

    /// <summary>The commands on a node's life (x-scope tenant-or-admin): on the administrators' lane a node of the fleet unless TenantId names another account's, on an account's route that account's.</summary>
    public static readonly IReadOnlySet<string> AdminNodeCommands = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "onboard-node", "open-node", "close-node", "retire-node" };

    /// <summary>The market's process manager's decisions (x-scope platform): sent for an order or a node whatever its account's state.</summary>
    public static readonly IReadOnlySet<string> PlatformDecisions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "place-job", "fail-job", "stop-overdue-job", "end-unconfirmed-stop", "mark-node-up", "mark-node-lost", "mark-node-idle", "mark-node-active" };

    /// <summary>A node's readings: its own command at the edge, telemetry behind it (never the market's queue).</summary>
    public const string ReportReadings = "report-readings";
    public static readonly string[] ReadingsFields = ["TenantId", "Node", "Driver", "Build", "Devices", "Fetching", "HostMemoryBytes", "DownloadBytesPerSecond", "DownloadMeasuredAt", "LinkMbps", "FreeDiskBytes", "ImageBoundBytes", "ImageRoomBytes", "JobNetwork", "JobPort", "JobLand", "Draining", "Contract", "FailedBuild", "Settings"];

    /// <summary>What a node's jobs wrote: its own command at the edge, telemetry behind it (never the market's queue).</summary>
    public const string ReportLogs = "report-logs";

    /// <summary>A node's own log lines: its own command at the edge, the log store behind it (never the market's queue).</summary>
    public const string ReportNodeLogs = "report-node-logs";
    public static readonly string[] NodeLogsFields = ["TenantId", "Node", "Lines"];

    /// <summary>A node's line is of now, give or take its clock and an outage: the store keeps 14 days, and nothing later than the next day is a line yet.</summary>
    private static readonly TimeSpan NodeLineOldest = TimeSpan.FromDays(15);
    private static readonly TimeSpan NodeLineLatest = TimeSpan.FromDays(1);

    /// <summary>The longest line of a node, in characters, measured as it is kept: after normalisation, which can lengthen it.</summary>
    private const int NodeLineLongest = 8192;
    public static readonly string[] LogsFields = ["TenantId", "Node", "Logs"];

    /// <summary>The most text one report-logs carries, in UTF-8 bytes.</summary>
    public const int LogsReportBytes = 256 * 1024;

    /// <summary>The longest argument of an order, in characters (Unicode code points), as run-job's schema states it.</summary>
    public const int ArgLongest = 1024;

    /// <summary>
    /// The most an order's args take together, in UTF-8 bytes of the JSON its JobPlaced carries them in (a character outside printable
    /// ASCII, or a quote, &lt;, &gt;, &amp; or +, is escaped there, up to six bytes a UTF-16 unit), so the largest JobPlaced stays far under a node's 1 MiB per event.
    /// </summary>
    public const int ArgsBytes = 64 * 1024;

    /// <summary>The most one fact of report-facts takes as JSON, in UTF-8 bytes: each is re-told as one event on the account's stream.</summary>
    public const int FactBytes = 16 * 1024;

    /// <summary>How long after its order ended a node may still send a job's logs: what it read before the end, sent late.</summary>
    public static readonly TimeSpan LogsAfterEnd = TimeSpan.FromMinutes(5);

    /// <summary>The node's own commands that are telemetry, with the fields each schema declares.</summary>
    public static readonly IReadOnlyDictionary<string, string[]> TelemetryFields = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        { [ReportReadings] = ReadingsFields, [ReportLogs] = LogsFields, [ReportNodeLogs] = NodeLogsFields };

    public const string Source = "market";

    public static bool Takes(string? schema) => schema is not null && (Fields.ContainsKey(schema) || TelemetryFields.ContainsKey(schema));

    private TimeSpan Within => TimeSpan.FromSeconds(Math.Max(1, settings.SettleSeconds));

    public async Task SendAsync(CloudEventRequest request)
    {
        var (schema, _) = BestEnvelopeNormalizer.ParseDataSchema(request.DataSchema?.ToString());
        if (!Takes(schema)) throw new InvalidPayloadException($"Windlet.Market takes no '{schema}'.");
        var data = request.Data as JsonObject ?? throw new InvalidPayloadException("The command carries no data.");
        var payload = new JsonObject();
        foreach (var field in Fields.GetValueOrDefault(schema!) ?? TelemetryFields[schema!])
            if (data[field] is { } value) payload[field] = value.DeepClone();

        switch (schema!.ToLowerInvariant())
        {
            case "run-job": await RunJobAsync(request, data, payload); break;
            case "stop-job": await StopJobAsync(request, payload); break;
            case "register-node": await RegisterNodeAsync(request, payload); break;
            case "revoke-node-key": await RevokeNodeKeyAsync(request, payload); break;
            case "report-readings": await ReportReadingsAsync(request, payload); break;
            case "report-logs": await ReportLogsAsync(payload); break;
            case "report-node-logs": await ReportNodeLogsAsync(payload); break;
            case "report-facts": await ReportFactsAsync(request, payload); break;
            case "onboard-node": await OnboardNodeAsync(request, payload); break;
            case "open-node": await NodeLifecycleAsync(request, "open-node", payload); break;
            case "close-node": await NodeLifecycleAsync(request, "close-node", payload); break;
            case "retire-node": await NodeLifecycleAsync(request, "retire-node", payload); break;
            case "set-node-setting": await SetNodeSettingAsync(request, payload); break;
            default: await ForwardAsync(request, schema.ToLowerInvariant(), payload); break;
        }
    }

    // ── orders ──

    private async Task RunJobAsync(CloudEventRequest request, JsonObject data, JsonObject payload)
    {
        // What an order accepts and at what prices is the edge's to write from its menu, never the sender's.
        payload.Remove("Asked");
        payload.Remove("Accepted");
        var id = Text(payload, "CorrelationId")!;
        if (Guid.TryParse(id, out var uuid) && uuid == Guid.Empty)
            throw new InvalidPayloadException("CorrelationId: the empty UUID is no order's id; mint a fresh one.", new { field = "CorrelationId" });
        var image = InputText.Sanitise(Text(payload, "Image"), 512)
            ?? throw new InvalidPayloadException("Image: name the container image as a registry names it, such as ghcr.io/acme/train:1.2; blanks and control characters name none.", new { field = "Image" });
        if (!ImageRegistry.Readable(image))
            throw new InvalidPayloadException("Image: this does not read as an image reference as Docker reads one: an optional registry (a host, its port), a lowercase path, a tag and a digest, such as ghcr.io/acme/train:1.2 or busybox@sha256:<hex>. Name the image as its registry lists it.", new { field = "Image" });
        var registry = ImageRegistry.Of(image);
        // The platform's own registry is no local one, even where it is on localhost (the testbed's): an account runs from it
        // only what is under its own id, or a stack, a template or a server by the exact reference the catalogue pins (spec#154),
        // and the node it is placed on is given a pull of that repository alone.
        var own = settings.Registry.Enabled && ImageRegistry.IsOn(image, settings.Registry.Host);
        var tenantId = Text(payload, "TenantId")!;
        if (own && StackCatalogue.IsStackRepository(image))
        {
            if (stacks.Find(image) is null)
                throw new InvalidPayloadException($"Image: {settings.Registry.Host}/{StackCatalogue.Namespace}/ holds the platform's stacks, and an order runs one only by the exact image get-stacks lists, pinned by its digest. Read get-stacks and copy the stack's image as it is.", new { field = "Image" });
        }
        else if (own && StackCatalogue.IsPlaygroundRepository(image))
        {
            if (!stacks.PinsPlayground(image))
                throw new InvalidPayloadException($"Image: {settings.Registry.Host}/{StackCatalogue.PlaygroundNamespace}/ holds the Playground's images, and an order runs one only by the exact image a template or server of get-templates names, pinned by its digest. Read get-templates and copy its image as it is.", new { field = "Image" });
        }
        else if (own && !ImageRegistry.IsInNamespace(image, tenantId))
            throw new InvalidPayloadException($"Image: on {settings.Registry.Host} an account runs only the images under its own id, {settings.Registry.Host}/{tenantId}/<repository>:<tag>. Push the image there (read get-registry) and order it by that name.", new { field = "Image" });
        if (!own && ImageRegistry.IsLocal(registry))
            throw new InvalidPayloadException($"Image: its registry, {registry}, is localhost or a loopback, private, link-local or other address that is not public, which no node pulls from, since its Docker would reach the host's own network. Push the image to a public registry, such as ghcr.io or docker.io, and order it from there.", new { field = "Image" });
        BoundArgs(payload["Args"] as JsonArray);
        var (settingsRead, set) = await accounts.TryGetPlatformSettingsAsync();
        if (!settingsRead) throw new PlatformUnavailableException("The menu's prices and disks could not be read; try again in a moment.");
        var setMenu = menu.SetBy(set);
        var model = Text(data, "Model");
        var (size, label, accepting) = model is null ? Asked(setMenu, payload, data) : await OwnCardAsync(setMenu, payload, data, model, tenantId);
        var ownCard = model is not null;
        var (read, existing) = await market.TryGetOrderAsync(id);
        if (!read) throw new PlatformUnavailableException("The orders could not be read; try again in a moment.");
        if (existing is not null) throw new InvalidPayloadException("CorrelationId: an order with this id exists; mint a fresh one for a new order.", new { field = "CorrelationId" });
        // JSON Schema's integer is a number with no fraction: 600 and 600.0 alike, sent on as the integer.
        if (payload["DeadlineSeconds"] is JsonValue deadline && deadline.TryGetValue<double>(out var seconds)) payload["DeadlineSeconds"] = (int)seconds;
        payload["MemoryBytes"] = size.MemoryBytes;
        payload["ComputeApi"] = size.Compute.Api;
        if (size.Compute.Version is { Length: > 0 } version) payload["ComputeVersion"] = version;
        if (size.HostMemoryBytes is { } hostMemory) payload["HostMemoryBytes"] = hostMemory;
        // The node floors are the platform's (spec#287): what the caller sent is never one.
        payload.Remove("ImageRoomFloorBytes");
        payload.Remove("DownloadFloorBytesPerSecond");
        if (size.ImageRoomFloorBytes is > 0 and var roomFloor) payload["ImageRoomFloorBytes"] = roomFloor;
        if (size.DownloadFloorBytesPerSecond is > 0 and var linkFloor) payload["DownloadFloorBytesPerSecond"] = linkFloor;
        var sited = Text(payload, "Network") == Sites;
        if (!sited) payload.Remove("Network");
        if (sited && payload["DiskBytes"] is not JsonValue)
            throw new InvalidPayloadException($"DiskBytes: an order with Network {Sites} keeps what it downloads on its disk, under /work, so it names a DiskBytes that holds that, from {label}'s disk_bytes up to get-menu's max_disk_bytes.", new { field = "DiskBytes" });
        var port = payload["Port"] is JsonValue portAsked && portAsked.TryGetValue<double>(out var portNumber) ? (int?)portNumber : null;
        if (port is { } answers)
        {
            if (!settings.Gateway.Serves)
                throw new InvalidPayloadException("Port: the platform answers no job's port yet, so this order would never be reached. Leave Port out.", new { field = "Port" });
            if (id != id.ToLowerInvariant())
                throw new InvalidPayloadException("CorrelationId: an order with Port is answered at its id as a host name, which reads in lowercase. Send the id in lowercase.", new { field = "CorrelationId" });
            if (payload["DiskBytes"] is not JsonValue)
                throw new InvalidPayloadException($"DiskBytes: an order with Port keeps what its job writes on its disk, under /work, so it names a DiskBytes that holds that, from {label}'s disk_bytes up to get-menu's max_disk_bytes.", new { field = "DiskBytes" });
            payload["Port"] = answers;
            payload["Endpoint"] = settings.Gateway.Endpoint(id);
        }
        var disk = OrderDisk(size, label, payload["DiskBytes"], ownCard);
        if (disk is { } bytes) payload["DiskBytes"] = bytes;
        else payload.Remove("DiskBytes");
        if (payload["Land"] is not JsonValue land || !land.TryGetValue<bool>(out var lands) || !lands) payload.Remove("Land");
        else if (disk is null)
            throw new InvalidPayloadException($"Land: {label} sells no disk, and what a job lands waits on its disk. Order one with a disk_bytes.", new { field = "Land" });
        await ResolveStorageAsync(tenantId, label, disk, payload);
        // An own card has no price (spec#291): the account pays for its own machines by the month, never by the second.
        IReadOnlyList<(Size Floors, double Price)> priced = ownCard ? [(size, 0d)] : Priced(setMenu, size, accepting, disk, data["MaxPricePerSecond"], label);
        if (own && await images.TryGetBytesAsync(image) is { } imageBytes)
        {
            // What market-pm places it by: the order's own floors, its card one the offers kept after the cap name (Menu.FloorsOf).
            await HeldSomewhereAsync([accepting is null ? size : size with { DeviceNames = [.. priced.SelectMany(p => p.Floors.DeviceNames ?? [])] }], label, imageBytes, tenantId, ownCard || PlatformSettings.OwnNodesOnly(set));
            payload["ImageBytes"] = imageBytes;
        }
        payload["PricePerSecond"] = priced.Max(p => p.Price);
        if (ownCard)
        {
            payload.Remove("Size");
            payload["Asked"] = Placement.OwnOffer;
            payload["Accepted"] = new JsonArray(new JsonObject
            {
                ["Offer"] = Placement.OwnOffer, ["PricePerSecond"] = 0d, ["Model"] = size.DeviceNames![0], ["DeviceNames"] = new JsonArray(size.DeviceNames[0])
            });
        }
        else if (accepting is not null)
        {
            payload.Remove("Size");
            payload["Asked"] = size.Name;
            payload["Accepted"] = new JsonArray([.. priced.Select(p => accepting.Single(o => o.Id == p.Floors.Name)).Zip(priced, (o, p) => (JsonNode)new JsonObject
            {
                ["Offer"] = o.Id, ["PricePerSecond"] = p.Price, ["Model"] = o.Model, ["DeviceNames"] = new JsonArray([.. o.DeviceNames.Select(n => (JsonNode?)n)])
            })]);
        }
        payload["Currency"] = menu.Currency;
        if (sited) payload["Sites"] = new JsonArray([.. PlatformSettings.Sites(set).Select(s => (JsonNode?)s)]);
        await ForwardAsync(request, "run-job", payload);
        var tenant = Text(payload, "TenantId");
        if (!await Settle.UntilAsync(async () => (await market.TryGetOrderAsync(id)) is (true, { } order) && order.AccountId == tenant, Within))
            throw new PlatformUnavailableException("The order is not confirmed yet: read get-order by its CorrelationId in a moment before you order it again (with the same CorrelationId, it is never taken twice).");
    }

    /// <summary>
    /// What the order asked for (behavioralstate/spec#252): a size, an offer or a filter, exactly one, with the floors it is held to and
    /// how a refusal names it. An order by size accepts no offer (null); one by an offer accepts that offer alone; one by a filter every
    /// offer that meets its floors (<see cref="Menu.Accepts"/>), cheapest first, and its floors are the filter's. Size is still taken
    /// while the pages order by it (Windlet.Ui, spec#256).
    /// </summary>
    private static (Size Floors, string Label, IReadOnlyList<Offer>? Accepting) Asked(Menu setMenu, JsonObject payload, JsonObject data)
    {
        var sizeName = Text(payload, "Size");
        var offerName = Text(data, "Offer");
        var filterName = Text(data, "Filter");
        var named = new[] { sizeName, offerName, filterName }.Count(n => n is not null);
        var choices = $"The offers are {string.Join(", ", setMenu.Offers.Select(o => o.Id))} and the filters {string.Join(", ", setMenu.Filters.Select(f => f.Id))}: read get-menu.";
        if (named > 1)
            throw new InvalidPayloadException($"Offer: an order names one of Offer, Filter or Size, never more: Offer for one GPU model, Filter for any model that meets its floors. {choices}", new { field = offerName is not null ? "Offer" : "Filter" });
        if (named == 0)
            throw new InvalidPayloadException($"Offer: name what to run on, Model for a card on the account's own nodes (get-menu's own_models), Offer for one GPU model or Filter for any model that meets its floors. {choices}", new { field = "Offer" });
        if (offerName is not null)
        {
            var offer = setMenu.Offers.FirstOrDefault(o => string.Equals(o.Id, offerName, StringComparison.Ordinal))
                ?? throw new InvalidPayloadException($"Offer: '{offerName}' is not on the menu. {choices}", new { field = "Offer" });
            return (offer.Floors, $"offer {offer.Id}", [offer]);
        }
        if (filterName is not null)
        {
            var filter = setMenu.Filters.FirstOrDefault(f => string.Equals(f.Id, filterName, StringComparison.Ordinal))
                ?? throw new InvalidPayloadException($"Filter: '{filterName}' is not on the menu. {choices}", new { field = "Filter" });
            var accepts = setMenu.Accepts(filter);
            if (accepts.Count == 0)
                throw new InvalidPayloadException($"Filter: '{filterName}' accepts no offer on the menu now. {choices}", new { field = "Filter" });
            var by = setMenu.SizeFor(filter.MemoryBytes);
            return (new Size(filter.Id, filter.Description, filter.MemoryBytes, filter.Compute, filter.HostMemoryBytes, 1, accepts.Max(o => o.PricePerSecond), filter.DiskBytes,
                    ImageRoomFloorBytes: by?.ImageRoomFloorBytes, DownloadFloorBytesPerSecond: by?.DownloadFloorBytesPerSecond),
                $"filter {filter.Id}", accepts);
        }
        var size = setMenu.Find(sizeName)
            ?? throw new InvalidPayloadException($"Size: '{sizeName}' is not on the menu. The sizes are {string.Join(", ", setMenu.Sizes.Select(s => s.Name))}. {choices}", new { field = "Size" });
        return (size, $"size {size.Name}", null);
    }

    /// <summary>
    /// An order by its account's own card (spec#291, the private fleet): Model, a device name a node of the account on the market reports, as
    /// get-menu's own_models lists them, whitespace and case aside. Its floors are that card's (<see cref="Placement.OwnCard"/>), with the disk
    /// <see cref="Placement.OwnDisk"/> says unless DiskBytes names another. Placed only on the account's own nodes,
    /// whatever market.own_nodes_only says, at no price. Refused, naming the account's own models, when none reports it; and, naming
    /// market.own_job_memory_bytes and the node setting that raises it, when every node with the card gives its jobs less memory than one holds (spec#312).
    /// </summary>
    private async Task<(Size Floors, string Label, IReadOnlyList<Offer>? Accepting)> OwnCardAsync(Menu setMenu, JsonObject payload, JsonObject data, string model, string tenantId)
    {
        if (Text(payload, "Size") is not null || Text(data, "Offer") is not null || Text(data, "Filter") is not null)
            throw new InvalidPayloadException("Model: an order names one of Model, Offer, Filter or Size, never more: Model for a card on the account's own nodes (get-menu's own_models), Offer or Filter for the platform's.", new { field = "Model" });
        var (read, nodes) = await market.TryGetKeyedNodesAsync();
        if (!read) throw new PlatformUnavailableException("The account's nodes could not be read; try again in a moment.");
        var models = Placement.OwnModels(Placement.Own(nodes, tenantId, true));
        var card = models.FirstOrDefault(m => string.Equals(m.Name, model.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidPayloadException(models.Count == 0
                ? $"Model: no node of this account reports a card, so none is named '{model}'. A node shows its card once it reports its readings (get-nodes), so a node already registered need only come up, and registering its name again replaces its key. A new machine comes on with onboard-node, which the account's owner, anyone in a workspace, or their agent sends, or with register-node, which its signed-in owner sends. Then read get-menu's own_models."
                : $"Model: no node of this account reports a card named '{model}'. Its cards are {string.Join(", ", models.Select(m => m.Name))}: read get-menu's own_models and copy a model as it is.", new { field = "Model" });
        var pools = Placement.Own(nodes, tenantId, true).Where(n => n.OnMarket && n.KeyHash is not null && n.Devices.OfType<JsonObject>().Any(d => Placement.Named(d, [card.Name]))).Select(n => n.HostMemoryBytes).ToList();
        if (pools.Count > 0 && pools.All(p => p is { } pool && pool < setMenu.OwnJobMemoryBytes))
            throw new InvalidPayloadException($"Model: each job of an order by one of the account's own cards holds {Gib(setMenu.OwnJobMemoryBytes)} of its node's job memory (the platform's market.own_job_memory_bytes), and no node of this account with a card named '{card.Name}' gives its jobs that much: the most is {Gib(pools.Max()!.Value)}. Give a node's jobs more memory with set-node-setting's job_memory_bytes (io.windlet.workflows.change-a-node-setting), or have an administrator lower market.own_job_memory_bytes.",
                new { field = "Model", job_memory_bytes = setMenu.OwnJobMemoryBytes, largest_job_memory_bytes = pools.Max() });
        return (Placement.OwnCard(card, Placement.OwnDisk(setMenu), setMenu.OwnJobMemoryBytes), $"model {card.Name}", null);
    }

    private static string Gib(long bytes) => (bytes / (double)(1L << 30)).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " GiB";

    /// <summary>
    /// What the order may pay on each set of floors it accepts, its disk included: an order by size its size's price, one by an offer or a
    /// filter each accepted offer's, the extra disk priced on top of each as <see cref="Menu.PriceWithDisk"/> does. MaxPricePerSecond drops
    /// every one above it; an order left with none is refused, naming the cheapest.
    /// </summary>
    private static IReadOnlyList<(Size Floors, double Price)> Priced(Menu setMenu, Size size, IReadOnlyList<Offer>? accepting, long? disk, JsonNode? most, string label)
    {
        double Price(Size floors) => disk is { } held ? setMenu.PriceWithDisk(floors, held) : floors.PricePerSecond;
        var all = (accepting?.Select(o => o.Floors) ?? [size]).Select(f => (Floors: f, Price: Price(f))).ToList();
        if (most is not JsonValue value || !value.TryGetValue<double>(out var cap)) return all;
        var kept = all.Where(p => p.Price <= cap).ToList();
        if (kept.Count > 0) return kept;
        var cheapest = all.MinBy(p => p.Price);
        var which = accepting is null ? label : $"offer {cheapest.Floors.Name}";
        throw new InvalidPayloadException($"MaxPricePerSecond: {label} costs {Decimal(cheapest.Price)} {setMenu.Currency} a second at the least ({which}, its disk included), above the {Decimal(cap)} this order pays at most. Raise MaxPricePerSecond, or order a cheaper offer (get-menu).",
            new { field = "MaxPricePerSecond", price_per_second = cheapest.Price });
    }

    private static string Decimal(double value) => value.ToString("0.############", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// An image no node that serves what the order accepts pulls is refused at once, naming it (spec#163): the nodes on the market that
    /// hold a key and serve any of its floors (<see cref="Placement.Serves"/>, an order running on one holding its image room floor as market-pm holds it) each said their image bound, and every one is under the
    /// image's layers. With no such node at all, or nodes that cannot be read, the order is taken and waits as any other; market-pm places
    /// it only on a node that holds the image. While market.own_nodes_only holds, only the account's own nodes count (spec#290), as
    /// market-pm places it.
    /// </summary>
    private async Task HeldSomewhereAsync(IReadOnlyList<Size> floors, string label, long imageBytes, string tenantId, bool ownOnly)
    {
        var (read, all) = await market.TryGetKeyedNodesAsync();
        var nodes = Placement.Own(all, tenantId, ownOnly);
        var (placedRead, placed) = read ? await market.TryGetLivePlacedOrdersAsync() : (false, []);
        if (!read || !placedRead) return;
        var serving = nodes.Where(n => floors.Any(f => Placement.Serves(n, f, menu, placed))).ToList();
        if (serving.Count == 0 || serving.Any(n => Placement.HoldsImage(n, imageBytes))) return;
        var largest = serving.Max(n => n.ImageBoundBytes!.Value);
        throw new InvalidPayloadException($"Image: its layers are {Gigabytes(imageBytes)} as the registry holds them, and no node on the market that serves {label}{(ownOnly ? " and takes this account's orders" : "")} pulls an image that large: the largest any takes is {Gigabytes(largest)}. Make the image smaller (build it on a runtime get-runtimes lists and keep only what the job needs), or order it again later.",
            new { field = "Image", image_bytes = imageBytes, largest_image_bytes = largest });
    }

    private static string Gigabytes(long bytes) => (bytes / 1e9).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " GB";

    public const int MaxInputObjects = 1000;

    /// <summary>What run-job's Network takes for the listed sites; none, and an order that says nothing, is no network at all.</summary>
    public const string Sites = "sites";

    /// <summary>Any port, for asking whether a node gives an order one at all: <see cref="Placement.GivesPort"/> reads only whether there is one.</summary>
    public const int AnyPort = 1024;

    /// <summary>
    /// The order's disk: the size's own, or the DiskBytes it asks for, from the size's disk up to the menu's most
    /// (behavioralstate/spec#190). Anything else is refused by name, never clamped. An order by an own card may name less than the disk it would
    /// take, since nothing is sold and the account's own machine holds it or the order waits, saying disk, and no more than the menu's most (spec#291).
    /// </summary>
    private long? OrderDisk(Size size, string label, JsonNode? asked, bool ownCard)
    {
        if (asked is not JsonValue value || !value.TryGetValue<double>(out var raw))
            return ownCard ? OwnCardDefaultDisk(size.DiskBytes ?? 0, menu.MaxDiskBytes, label) : size.DiskBytes;
        var bytes = (long)raw;
        var own = size.DiskBytes ?? 0;
        if (ownCard) return OwnCardDisk(bytes, own, menu.MaxDiskBytes, label);
        if (bytes == own) return bytes;
        if (menu.MaxDiskBytes is not { } most || menu.ExtraDiskPricePerGibSecond is null)
            throw new InvalidPayloadException($"DiskBytes: the menu sells no disk past what an order includes, so {label}'s disk is {own} bytes. Leave DiskBytes out.", new { field = "DiskBytes", disk_bytes = own });
        if (bytes < own)
            throw new InvalidPayloadException($"DiskBytes: {label} includes a disk of {own} bytes, and an order's disk is at least that. Leave DiskBytes out for its own, or ask for more.", new { field = "DiskBytes", disk_bytes = own });
        if (bytes > most)
            throw new InvalidPayloadException($"DiskBytes: an order's disk is at most {most} bytes (get-menu's max_disk_bytes). Ask for less, or keep what the job does not need at once in the account's storage.", new { field = "DiskBytes", max_disk_bytes = most });
        return bytes;
    }

    /// <summary>
    /// The disk an order by an own card takes when it names none (market.own_disk_bytes, spec#308), refused by name, never clamped, when the
    /// setting is more than the menu's most, since a node's disk helper makes none larger.
    /// </summary>
    public static long OwnCardDefaultDisk(long disk, long? most, string label)
    {
        if (most is { } ceiling && disk > ceiling)
            throw new InvalidPayloadException($"DiskBytes: with DiskBytes left out, {label} takes the platform's market.own_disk_bytes, {disk} bytes, more than get-menu's max_disk_bytes, {ceiling}, which a node's disk helper makes no larger than. Name DiskBytes up to {ceiling}; an administrator lowers market.own_disk_bytes.", new { field = "DiskBytes", max_disk_bytes = ceiling });
        return disk;
    }

    /// <summary>
    /// The disk an order by an own card names (spec#291): any amount up to the menu's most, or up to the disk it would take when the menu names no
    /// most, since a node's disk helper makes none larger than the menu sells. Less than it would take is its own to ask: nothing is sold.
    /// </summary>
    public static long OwnCardDisk(long bytes, long disk, long? most, string label)
    {
        var ceiling = most ?? disk;
        if (bytes > ceiling)
            throw new InvalidPayloadException($"DiskBytes: {label}'s disk is at most {ceiling} bytes ({(most is null ? "the menu names no max_disk_bytes, so this is the disk it takes" : "get-menu's max_disk_bytes")}). Ask for less, or keep what the job does not need at once in the account's storage.", new { field = "DiskBytes", max_disk_bytes = ceiling });
        return bytes;
    }

    /// <summary>
    /// The order's inputs, expanded at ingest against the account's own facts: each key must be stored, each prefix must hold
    /// something, each orders/&lt;order&gt;/ must be an earlier order of this account whose output is stored. The expansion is recorded on the
    /// order, so what the job reads is fixed. An account over its storage quota is refused by name.
    /// </summary>
    private async Task ResolveStorageAsync(string tenantId, string label, long? disk, JsonObject payload)
    {
        var entries = (payload["Inputs"] as JsonArray ?? []).Select(n => n!.GetValue<string>()).ToList();
        if (!settings.Storage.Enabled)
        {
            if (entries.Count > 0) throw new PlatformUnavailableException("The platform's object storage is not configured on this host, so an order takes no inputs here.");
            if (payload["Land"] is not null) throw new PlatformUnavailableException("The platform's object storage is not configured on this host, so an order lands nothing here.");
            return;
        }
        var (setRead, set) = await accounts.TryGetPlatformSettingsAsync();
        var (objectsRead, objectBytes) = await storage.TryGetObjectBytesAsync(tenantId);
        var (outputsRead, outputBytes) = await storage.TryGetOutputBytesAsync(tenantId);
        if (!setRead || !objectsRead || !outputsRead) throw new PlatformUnavailableException("The account's storage could not be read; try again in a moment.");
        var quota = PlatformSettings.Value(set, PlatformSettings.StorageQuotaBytes);
        if (objectBytes + outputBytes >= quota)
            throw new CommandRefusedException(Storage.StorageCommands.QuotaExceeded, $"The account's storage is full: it holds {objectBytes + outputBytes} bytes of its {quota}. Delete objects (delete-objects) or outputs (forget-job-output) first, then order.", new { field = "TenantId", used_bytes = objectBytes + outputBytes, quota_bytes = quota });
        if (entries.Count == 0)
        {
            payload.Remove("Inputs");
            return;
        }
        if (disk is not > 0)
            throw new InvalidPayloadException($"Inputs: {label} has no disk for them. Order one whose disk holds the inputs (get-menu lists disk_bytes), or ask for one with DiskBytes.", new { field = "Inputs" });
        var resolved = new List<InputObject>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Add(string key, long bytes)
        {
            if (seen.Add(key)) resolved.Add(new InputObject(key, bytes));
            if (resolved.Count > MaxInputObjects)
                throw new InvalidPayloadException($"Inputs: they expand past {MaxInputObjects} objects. Name fewer, or pack the files into an archive and name that.", new { field = "Inputs" });
        }
        foreach (var entry in entries)
        {
            if (entry.StartsWith(Storage.ObjectKeys.OrdersPrefix, StringComparison.Ordinal))
            {
                var earlier = Storage.ObjectKeys.OrderOfPrefix(entry)
                    ?? throw new InvalidPayloadException($"Inputs: '{entry}' is not an earlier order's output; name it orders/<order id>/ with the trailing /.", new { field = "Inputs", entry });
                var (read, order) = await market.TryGetOrderAsync(earlier);
                if (!read) throw new PlatformUnavailableException("The orders could not be read; try again in a moment.");
                if (order is null || !string.Equals(order.AccountId, tenantId, StringComparison.Ordinal))
                    throw new InvalidPayloadException($"Inputs: no order {earlier} on this account, so '{entry}' reads nothing. get-orders lists the account's orders.", new { field = "Inputs", entry });
                if (order.Output != OutputStates.Stored)
                    throw new InvalidPayloadException($"Inputs: order {earlier}'s output is {order.Output}, not stored; get-job-output says when it is.", new { field = "Inputs", entry });
                Add($"{Storage.ObjectKeys.OrdersPrefix}{order.Id}/{Storage.ObjectKeys.ArchiveName}", order.OutputBytes ?? 0);
            }
            else if (entry.EndsWith('/'))
            {
                if (Storage.ObjectKeys.PrefixRefusal(entry, "Inputs") is { } refused) throw new InvalidPayloadException(refused, new { field = "Inputs", entry });
                var (read, listed) = await storage.TryListObjectsAsync(tenantId, entry, null, MaxInputObjects + 1);
                if (!read) throw new PlatformUnavailableException("The account's storage could not be read; try again in a moment.");
                if (listed.Count > MaxInputObjects)
                    throw new InvalidPayloadException($"Inputs: the prefix '{entry}' holds more than {MaxInputObjects} objects. Name fewer, or pack the files into an archive and name that.", new { field = "Inputs", entry });
                if (listed.Count == 0) throw new InvalidPayloadException($"Inputs: the prefix '{entry}' holds nothing. get-storage lists what the account stored.", new { field = "Inputs", entry });
                foreach (var item in listed) Add(item.Key, item.Bytes);
            }
            else
            {
                if (Storage.ObjectKeys.Refusal(entry, "Inputs") is { } refused) throw new InvalidPayloadException(refused, new { field = "Inputs", entry });
                var (read, held) = await storage.TryGetObjectAsync(tenantId, entry);
                if (!read) throw new PlatformUnavailableException("The account's storage could not be read; try again in a moment.");
                if (held is null) throw new InvalidPayloadException($"Inputs: '{entry}' is not stored. Upload it with request-upload and complete-upload, then check get-storage.", new { field = "Inputs", entry });
                Add(held.Key, held.Bytes);
            }
        }
        var total = resolved.Sum(r => r.Bytes);
        if (disk is { } limit && total > limit)
            throw new InvalidPayloadException($"Inputs: they take {total} bytes and the order's disk is {limit}. Ask for more with DiskBytes (get-menu's max_disk_bytes is the most), order a larger size, or name less.", new { field = "Inputs", bytes = total, disk_bytes = limit });
        payload["ResolvedInputs"] = new JsonArray(resolved.Select(r => (JsonNode)new JsonObject { ["Key"] = r.Key, ["Bytes"] = r.Bytes }).ToArray());
    }

    /// <summary>
    /// An order's args within what every reader of its JobPlaced holds: each at most <see cref="ArgLongest"/> code points (the
    /// schema's maxLength, which the validator counts in graphemes, lets combining marks through) and all of them at most
    /// <see cref="ArgsBytes"/> as the event's JSON writes them.
    /// </summary>
    private static void BoundArgs(JsonArray? args)
    {
        if (args is null) return;
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] is not JsonValue value || !value.TryGetValue<string>(out var arg)) continue;
            var length = arg.EnumerateRunes().Count();
            if (length > ArgLongest)
                throw new InvalidPayloadException($"Args: argument {i + 1} is {length} characters long; each is at most {ArgLongest}. Put longer input in the image, or in the account's storage and name it in Inputs.", new { field = "Args" });
        }
        var bytes = Encoding.UTF8.GetByteCount(args.ToJsonString());
        if (bytes > ArgsBytes)
            throw new InvalidPayloadException($"Args: the arguments take {bytes} bytes as the order's event carries them (JSON, where an escaped character, one outside printable ASCII or a quote, <, >, & or +, takes up to six bytes); together they are at most {ArgsBytes} (64 KiB). Shorten them, or put the input in the image.", new { field = "Args" });
    }

    private async Task StopJobAsync(CloudEventRequest request, JsonObject payload)
    {
        var id = Text(payload, "CorrelationId")!;
        var (read, order) = await market.TryGetOrderAsync(id);
        if (!read) throw new PlatformUnavailableException("The orders could not be read; try again in a moment.");
        if (order is null || !string.Equals(order.AccountId, Text(payload, "TenantId"), StringComparison.Ordinal))
            throw new InvalidPayloadException("CorrelationId: no order of this account with this id. get-orders lists them.", new { field = "CorrelationId" });
        if (!order.IsLive)
            throw new InvalidPayloadException($"Order {order.Id} has ended already ({order.Outcome}); there is nothing to stop.", new { field = "CorrelationId" });
        await ForwardAsync(request, "stop-job", payload);
        // Not placed yet: it ends at once. Placed: its node is asked, and its JobStopped (or the market, after a grace) ends it.
        if (!await Settle.UntilAsync(async () => (await market.TryGetOrderAsync(id)) is (true, { } o) && (!o.IsLive || o.StoppingSince is not null), Within))
            throw new PlatformUnavailableException("The stop is not confirmed yet: read get-order by its CorrelationId in a moment.");
    }

    // ── nodes ──

    /// <summary>The node's key: minted here, its hash to the market, the key in the 201 once the node opens with it.</summary>
    private async Task RegisterNodeAsync(CloudEventRequest request, JsonObject payload)
    {
        var tenant = Text(payload, "TenantId")!;
        var name = Text(payload, "Name")!;
        if (!Menu.NameShape.IsMatch(name))
            throw new InvalidPayloadException("Name: a node's name is one word of lowercase letters, digits and hyphens, such as lab-a.", new { field = "Name" });
        // The market ignores a registration of a retired or onboarded node: refused here in words, rather than a key never confirmed.
        if (await market.TryGetNodeAsync(tenant, name) is (true, { } held))
        {
            if (held.Status == NodeStatuses.Retired)
                throw new InvalidPayloadException($"Name: node {name} is retired, and a retired node never comes back; register the machine under another name.", new { field = "Name" });
            if (held.Status == NodeStatuses.Onboarding)
                throw new InvalidPayloadException($"Name: node {name} is onboarding with a startup script; onboard-node answers a new script, or register the machine under another name.", new { field = "Name" });
            if (held.OnboardedAt is not null)
                throw new InvalidPayloadException($"Name: node {name} was onboarded with a startup script, so its key is the one its machine made and a registration cannot replace it; register the machine under another name.", new { field = "Name" });
        }
        var key = Keys.Mint();
        var hash = Keys.Sha256Hex(key);
        payload["KeyHash"] = hash;
        await ForwardAsync(request, "register-node", payload);
        // The node's door finds its key by search, which lags the node's document by a refresh: both, before the key is answered.
        string? nodeId = null;
        if (!await Settle.UntilAsync(async () =>
                (await market.TryGetNodeAsync(tenant, name)) is (true, { } node) && node.KeyHash == hash && (nodeId = node.Id) is not null
                && (await market.TryFindNodeByKeyHashAsync(hash)) is (true, { } found) && found.AccountId == tenant, Within))
            throw new PlatformUnavailableException("The node's key is not confirmed yet: read get-nodes in a moment, and register the node again if its key does not work.");
        // The market derives the node's id from the account and the name: the 201 echoes it, the correlation the node's events carry.
        if (request.Data is JsonObject data) data["CorrelationId"] = nodeId;
        answers.Put(request.Id, new JsonObject
        {
            ["access_token"] = key,
            ["token_type"] = "apikey",
            ["tenant_id"] = tenant,
            ["node"] = name,
            ["note"] = SignInGuidance.Token + " This is a NODE's key: it opens the node's own commands (report-readings, report-logs, report-facts) and the account's event stream filtered to the node, nothing else. Give it to the node's operator once; it is never shown again. Registering the same name again replaces it."
        });
    }

    /// <summary>
    /// A node starts onboarding, on the account of the route or, from the administrators' lane, on the fleet: a one-time token minted here, its hash and expiry
    /// to the market, the token in the 201 once (the door wraps it in the machine's startup script) once the node's document holds its hash. A name the account
    /// has past onboarding is refused in words; one still onboarding gets a new token, and the old one stops working.
    /// </summary>
    private async Task OnboardNodeAsync(CloudEventRequest request, JsonObject payload)
    {
        var account = Text(payload, "TenantId") ?? settings.FleetTenantId;
        var opensOnClaim = account != settings.FleetTenantId;
        var name = Text(payload, "Name")!;
        if (!Menu.NameShape.IsMatch(name))
            throw new InvalidPayloadException("Name: a node's name is one word of lowercase letters, digits and hyphens, such as verda-a100-1.", new { field = "Name" });
        var (read, held) = await market.TryGetNodeAsync(account, name);
        if (!read) throw new PlatformUnavailableException("The nodes could not be read; try again in a moment.");
        if (held is not null && held.Status != NodeStatuses.Onboarding)
            throw new InvalidPayloadException($"Name: node {name} is {held.Status ?? "registered"} already; a node is onboarded once. Give the new machine another name, or read {ReadNode}.", new { field = "Name" });
        var said = request.Data as JsonObject ?? [];
        var jobMemory = Number(said, nameof(NodeOnboarding.OwnerSettings.JobMemoryGiB));
        var (settingsRead, set) = await accounts.TryGetPlatformSettingsAsync();
        if (!settingsRead) throw new PlatformUnavailableException("The sizes' floors could not be read; try again in a moment.");
        // A node is offered at a size only while its image bound meets the size's image room floor (spec#287): one under every size's sells none, and a size with no floor sells to any.
        var imageBound = Number(said, nameof(NodeOnboarding.OwnerSettings.ImageBoundGiB)) ?? NodeOnboarding.DefaultImageBoundGiB;
        var sizes = menu.SetBy(set).Sizes;
        var smallestRoom = sizes.Any(s => s.ImageRoomFloorBytes is null) ? null : sizes.MinBy(s => s.ImageRoomFloorBytes);
        if (imageBound * (1L << 30) < smallestRoom?.ImageRoomFloorBytes)
            throw new InvalidPayloadException($"ImageBoundGiB: a node that pulls images of at most {imageBound} GiB{(said[nameof(NodeOnboarding.OwnerSettings.ImageBoundGiB)] is null ? " (the node's default)" : "")} sells no size, and the smallest, {smallestRoom!.Name}, needs a node that pulls {smallestRoom.ImageRoomFloorBytes / (1L << 30)} GiB. Give it that or more, on a disk with that much room past DiskFloorGiB.", new { field = "ImageBoundGiB" });
        var smallest = menu.Sizes.Where(s => s.HostMemoryBytes is not null).MinBy(s => s.HostMemoryBytes);
        if (jobMemory * (1L << 30) < smallest?.HostMemoryBytes)
            throw new InvalidPayloadException($"JobMemoryGiB: a node with {jobMemory} GiB for its jobs sells no size, and the smallest, {smallest!.Name}, needs {smallest.HostMemoryBytes / (1L << 30)} GiB. Give it that or more, or leave it out for the machine's memory less {NodeOnboarding.ReservedGiB}.", new { field = "JobMemoryGiB" });
        var token = Keys.Mint();
        var hash = Keys.Sha256Hex(token);
        var expiresAt = DateTime.UtcNow.AddMinutes(Math.Max(1, settings.NodeOnboardingMinutes));
        payload["TenantId"] = account;
        payload["TokenHash"] = hash;
        payload["ExpiresAt"] = expiresAt.ToString("O");
        await ForwardAsync(request, "onboard-node", payload);
        string? nodeId = null;
        if (!await Settle.UntilAsync(async () => (await market.TryGetNodeAsync(account, name)) is (true, { } node) && node.TokenHash == hash && (nodeId = node.Id) is not null, Within))
            throw new PlatformUnavailableException($"The onboarding is not confirmed yet: read {ReadNode} in a moment, and send onboard-node again for a new startup script if it shows no onboarding.");
        if (request.Data is JsonObject data) data["CorrelationId"] = nodeId;
        var owner = new NodeOnboarding.OwnerSettings(Number(said, nameof(NodeOnboarding.OwnerSettings.DiskFloorGiB)), Number(said, nameof(NodeOnboarding.OwnerSettings.ImageBoundGiB)), jobMemory);
        answers.Put(request.Id, NodeOnboarding.Pending(account, name, token, expiresAt, owner, NodeOnboarding.NeedsOf(menu.SetBy(set), owner, opensOnClaim), opensOnClaim));
    }

    /// <summary>How to read a node back, on either lane.</summary>
    private const string ReadNode = "get-node on an account's route, get-fleet-node on the administrators' lane";

    /// <summary>
    /// A node is opened, closed or retired: on an account's route that account's, on the administrators' lane the fleet's unless TenantId names another account's.
    /// Refused in words where the market would refuse silently; answered once the node's status shows it.
    /// </summary>
    private async Task NodeLifecycleAsync(CloudEventRequest request, string schema, JsonObject payload)
    {
        var tenant = Text(payload, "TenantId") ?? settings.FleetTenantId;
        var name = Text(payload, "Node")!;
        payload["TenantId"] = tenant;
        var (read, node) = await market.TryGetNodeAsync(tenant, name);
        if (!read) throw new PlatformUnavailableException("The nodes could not be read; try again in a moment.");
        if (node is null) throw new InvalidPayloadException($"Node: no node {name} on account {tenant}. get-nodes lists an account's, and get-fleet every account's on the administrators' lane.", new { field = "Node" });
        string wanted;
        switch (schema)
        {
            case "open-node":
                if (node.Status is not (NodeStatuses.Onboarded or NodeStatuses.Closed))
                    throw new InvalidPayloadException(node.Status switch
                    {
                        NodeStatuses.Open => $"Node: {name} is open already.",
                        NodeStatuses.Onboarding => $"Node: {name} is still onboarding: its machine has not claimed the startup script yet ({ReadNode} shows when).",
                        NodeStatuses.Retired => $"Node: {name} is retired; it never comes back.",
                        _ => $"Node: {name} is on the market already: it was registered on its account, and is placed on until closed."
                    }, new { field = "Node" });
                if (node.KeyHash is null) throw new InvalidPayloadException($"Node: {name} holds no key, so it could take no order.", new { field = "Node" });
                wanted = NodeStatuses.Open;
                break;
            case "close-node":
                if (!node.OnMarket || node.Status == NodeStatuses.Retired)
                    throw new InvalidPayloadException($"Node: {name} is {node.Status} and takes no order already.", new { field = "Node" });
                wanted = NodeStatuses.Closed;
                break;
            default:
                if (node.Status == NodeStatuses.Retired) throw new InvalidPayloadException($"Node: {name} is retired already.", new { field = "Node" });
                var (ordersRead, orders) = await market.TryGetOrdersOnNodeAsync(node.Id, 200);
                if (!ordersRead) throw new PlatformUnavailableException("The node's orders could not be read; try again in a moment.");
                if (node.OnMarket) throw new InvalidPayloadException($"Node: {name} is on the market; close it first (close-node), so no order is placed on it.", new { field = "Node" });
                if (orders.Any(o => o.IsLive)) throw new InvalidPayloadException($"Node: an order still runs on {name}; retire it once {ReadNode} shows none live.", new { field = "Node" });
                wanted = NodeStatuses.Retired;
                break;
        }
        await ForwardAsync(request, schema, payload);
        if (request.Data is JsonObject data) data["CorrelationId"] = node.Id;
        if (!await Settle.UntilAsync(async () => (await market.TryGetNodeAsync(tenant, name)) is (true, { } n) && n.Status == wanted, Within))
            throw new PlatformUnavailableException($"The node is not {wanted} yet: read {ReadNode} in a moment.");
    }

    /// <summary>
    /// One of a node's settings, or back to the machine's own (spec#273). Refused here when past its bounds, pinned by the machine's owner, on a
    /// retired node, or on a node whose build takes none; what the machine can hold is the node's to check, and it says so in its readings.
    /// </summary>
    private async Task SetNodeSettingAsync(CloudEventRequest request, JsonObject payload)
    {
        var tenant = Text(payload, "TenantId")!;
        var name = Text(payload, "Node")!;
        var setting = NodeSettings.Find(Text(payload, "Name"))
            ?? throw new InvalidPayloadException("Name: no such setting. get-node-settings lists them.", new { field = "Name" });
        var value = Number(payload, "Value");
        if (value is { } v && setting.Refusal(v) is { } refusal) throw new InvalidPayloadException(refusal, new { field = "Value" });
        var (read, node) = await market.TryGetNodeAsync(tenant, name, withReadings: true);
        if (!read) throw new PlatformUnavailableException("The node could not be read; try again in a moment.");
        if (node is null) throw new InvalidPayloadException("Node: no node of this account with this name. get-nodes lists them.", new { field = "Node" });
        if (node.Status == NodeStatuses.Retired) throw new InvalidPayloadException($"Node: {name} is retired; it never comes back.", new { field = "Node" });
        var said = NodeSettings.SaidBy(node);
        if (node.ObservedAt is not null && said is null)
            throw new InvalidPayloadException($"Node: {name}'s build takes no settings from the platform. Its owner upgrades it by running the install command again, then this can be sent.", new { field = "Node" });
        if (said?.Pinned.Contains(setting.Env) == true)
            throw new InvalidPayloadException($"Name: the machine's owner pinned {setting.Name} ({setting.Env} in WINDLET_PINNED, in the node's env file), so the platform may not change it. They take it out of WINDLET_PINNED and restart the node.", new { field = "Name" });
        payload["Value"] = value;
        await ForwardAsync(request, "set-node-setting", payload);
    }

    private async Task RevokeNodeKeyAsync(CloudEventRequest request, JsonObject payload)
    {
        var tenant = Text(payload, "TenantId")!;
        var name = Text(payload, "Node")!;
        var (read, node) = await market.TryGetNodeAsync(tenant, name);
        if (!read) throw new PlatformUnavailableException("The nodes could not be read; try again in a moment.");
        if (node is null) throw new InvalidPayloadException("Node: no node of this account with this name. get-nodes lists them.", new { field = "Node" });
        await ForwardAsync(request, "revoke-node-key", payload);
        if (node.KeyHash is null) return;
        if (!await Settle.UntilAsync(async () => (await market.TryGetNodeAsync(tenant, name)) is (true, { } n) && n.KeyHash is null, Within))
            throw new PlatformUnavailableException("The revocation is not confirmed yet: read get-nodes in a moment.");
    }

    /// <summary>
    /// The node's readings, to the readings exchange with the node's id and the time the edge took them: the market never sees
    /// them. A name no node of this account has is refused, as a fact's is; a broker that does not take them is a 503, and the
    /// node's next report says the same. Answered with what the node acts on (spec#134): the build the platform wants it on, whether
    /// its account lets it upgrade itself (<see cref="NodeUpgradeModes"/>), manual whenever the account's settings cannot be read, and
    /// why it is held from placement (<see cref="NodeContract"/>), null while it is served.
    /// </summary>
    private async Task ReportReadingsAsync(CloudEventRequest request, JsonObject payload)
    {
        var tenant = Text(payload, "TenantId")!;
        var name = Text(payload, "Node")!;
        var (read, node) = await market.TryGetNodeAsync(tenant, name);
        if (!read) throw new PlatformUnavailableException("The node could not be read; try again in a moment.");
        if (node is null) throw new InvalidPayloadException("Node: no node of this account with this name.", new { field = "Node" });
        var fetching = await FetchingAsync(payload, node.Id);
        var build = Text(payload, "Build");
        var contract = NodeContract.Of(payload["Contract"] is JsonValue said && said.TryGetValue<int>(out var c) ? c : null, build);
        try
        {
            await readings.PublishAsync(new NodeReadings(tenant, node.Id, node.Name, Text(payload, "Driver"), payload["Devices"] as JsonArray ?? [], DateTime.UtcNow,
                Number(payload, "HostMemoryBytes"), build,
                Number(payload, "DownloadBytesPerSecond"), Instant(payload, "DownloadMeasuredAt"), Number(payload, "LinkMbps"), Number(payload, "FreeDiskBytes"), Number(payload, "ImageBoundBytes"),
                payload["Draining"] is JsonValue drains && drains.TryGetValue<bool>(out var draining) && draining,
                contract, NodeContract.Held(contract), Text(payload, "FailedBuild"),
                payload["JobNetwork"] is JsonValue offers && offers.TryGetValue<bool>(out var jobNetwork) && jobNetwork,
                payload["JobPort"] is JsonValue ports && ports.TryGetValue<bool>(out var jobPort) && jobPort,
                payload["JobLand"] is JsonValue lands && lands.TryGetValue<bool>(out var jobLand) && jobLand, fetching, Number(payload, "ImageRoomBytes"), payload["Settings"]?.DeepClone() as JsonObject));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Node {Node}'s readings could not be published", node.Id);
            throw new PlatformUnavailableException("The platform could not take the readings; send the next ones as usual.");
        }
        var answer = new JsonObject
        {
            ["wanted_build"] = await releases.TryGetWantedBuildAsync(), ["upgrades"] = await upgrades.ModeAsync(node.AccountId), ["held"] = NodeContract.Why(contract), ["tunnel"] = settings.Gateway.Tunnel
        };
        if (NodeSettings.AnswerFor(node.Settings) is { } wanted) answer["settings"] = wanted;
        answers.PutPlain(request.Id, answer);
    }

    /// <summary>
    /// The inputs a node says it is fetching, each with the order's account to tell. An order that cannot be read now, or is no longer
    /// placed on this node, is left out: the node's other readings stand, and the next reading tells it again.
    /// </summary>
    private async Task<JsonArray?> FetchingAsync(JsonObject payload, string nodeId)
    {
        if (payload["Fetching"] is not JsonArray said || said.Count == 0) return null;
        var told = new JsonArray();
        foreach (var entry in said.OfType<JsonObject>())
        {
            if (Text(entry, "Order") is not { } orderId) continue;
            var (read, order) = await market.TryGetOrderAsync(orderId);
            if (!read || order is null || !string.Equals(order.NodeId, nodeId, StringComparison.Ordinal)) continue;
            told.Add(new JsonObject
            {
                ["account"] = order.AccountId,
                ["order"] = order.Id,
                ["attempt"] = order.Attempt,
                ["objects"] = Whole(entry, "Objects"),
                ["objects_fetched"] = Whole(entry, "ObjectsFetched"),
                ["bytes"] = Whole(entry, "Bytes"),
                ["total_bytes"] = Whole(entry, "TotalBytes")
            });
        }
        return told.Count == 0 ? null : told;
    }

    /// <summary>
    /// A node's own lines, cleaned here as anything a host owner's machine writes: normalised then bounded, controls stripped, the
    /// total <see cref="LogsReportBytes"/> at most. A store that does not take them is a try again, and the node holds them.
    /// </summary>
    private async Task ReportNodeLogsAsync(JsonObject payload)
    {
        var node = $"{Text(payload, "TenantId")}:{Text(payload, "Node")}";
        var now = DateTime.UtcNow;
        if (payload["Lines"] is not JsonArray entries || entries.Count == 0)
            throw new InvalidPayloadException("Lines: at least one line.", new { field = "Lines" });
        var lines = new List<NodeLogLine>(entries.Count);
        long bytes = 0;
        foreach (var item in entries)
        {
            if (item is not JsonObject line || Text(line, "Level") is not { } level || Text(line, "At") is not { } rawAt
                || !DateTimeOffset.TryParse(rawAt, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var at))
                throw new InvalidPayloadException("Lines: each line has its At and its Level.", new { field = "Lines" });
            if (at.UtcDateTime < now - NodeLineOldest || at.UtcDateTime > now + NodeLineLatest)
                throw new InvalidPayloadException("Lines: a line's At is more than 15 days old or more than a day ahead. Set the machine's clock.", new { field = "Lines" });
            var message = CleanLine(Text(line, "Message"));
            if (message.Length == 0) throw new InvalidPayloadException("Lines: a line's Message has no text.", new { field = "Lines" });
            if (message.Length > NodeLineLongest) throw new InvalidPayloadException($"Lines: a line's Message is {NodeLineLongest} characters at most, once normalised.", new { field = "Lines" });
            bytes += System.Text.Encoding.UTF8.GetByteCount(message);
            lines.Add(new NodeLogLine(at.UtcDateTime, level, Text(line, "Target"), message));
        }
        if (bytes > LogsReportBytes)
            throw new InvalidPayloadException($"Lines: {bytes} bytes of text in one report; at most {LogsReportBytes}. Send the rest in the next.", new { field = "Lines" });
        if (!await nodeLogs.TryKeepAsync(node, lines))
            throw new PlatformUnavailableException("The log store did not take the lines; send them again in a moment.");
    }

    private static string CleanLine(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return string.Empty;
        var normal = raw.Normalize(System.Text.NormalizationForm.FormC);
        var kept = new System.Text.StringBuilder(normal.Length);
        foreach (var c in normal)
            if ((!char.IsControl(c) || c is '\t' or '\n') && c != '\uFEFF') kept.Append(c);
        return kept.ToString().Trim();
    }

    /// <summary>
    /// What the node's jobs wrote, one message per order to the logs exchange under the account that ordered it: the market never
    /// sees it. All or nothing, as the facts are: every order was placed on THIS node and runs, or ended within
    /// <see cref="LogsAfterEnd"/>, each named once, every chunk read at a time, and the text <see cref="LogsReportBytes"/> at most.
    /// A broker that does not take them is a 503: the node sends them again, and a chunk sent twice is kept once.
    /// </summary>
    private async Task ReportLogsAsync(JsonObject payload)
    {
        var tenant = Text(payload, "TenantId")!;
        var name = Text(payload, "Node")!;
        if (payload["Logs"] is not JsonArray entries || entries.Count == 0)
            throw new InvalidPayloadException("Logs: at least one order's chunks.", new { field = "Logs" });
        var bytes = entries.OfType<JsonObject>().SelectMany(e => e["Chunks"] as JsonArray ?? []).OfType<JsonObject>()
            .Sum(c => (long)System.Text.Encoding.UTF8.GetByteCount(c["Text"] is JsonValue t && t.TryGetValue<string>(out var text) ? text : string.Empty));
        if (bytes > LogsReportBytes)
            throw new InvalidPayloadException($"Logs: {bytes} bytes of text in one report; at most {LogsReportBytes}. Send the rest in the next.", new { field = "Logs" });
        var (read, node) = await market.TryGetNodeAsync(tenant, name);
        if (!read) throw new PlatformUnavailableException("The node could not be read; try again in a moment.");
        if (node is null) throw new InvalidPayloadException("Node: no node of this account with this name.", new { field = "Node" });
        var now = DateTime.UtcNow;
        var batches = new List<JobLogs>();
        var named = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in entries)
        {
            if (item is not JsonObject entry || Text(entry, "Order") is not { } orderId)
                throw new InvalidPayloadException("Logs: each entry names its Order.", new { field = "Logs" });
            if (!named.Add(orderId))
                throw new InvalidPayloadException($"Logs: order {orderId} is named twice; send all its chunks under one entry.", new { field = "Logs", order = orderId });
            var (orderRead, order) = await market.TryGetOrderAsync(orderId);
            if (!orderRead) throw new PlatformUnavailableException("The orders could not be read; try again in a moment.");
            if (order is null || !string.Equals(order.NodeId, node.Id, StringComparison.Ordinal))
                throw new InvalidPayloadException($"Logs: order {orderId} was not placed on node {node.Name} (Order = the order's id from JobPlaced).", new { field = "Logs", order = orderId });
            if (!order.IsLive && order.EndedAt is { } ended && now - ended > LogsAfterEnd)
                throw new InvalidPayloadException($"Logs: order {orderId} ended at {ended:O}, more than {LogsAfterEnd.TotalMinutes:0} minutes ago; its logs are closed. Drop them.", new { field = "Logs", order = orderId });
            var chunks = new List<LogChunk>();
            foreach (var c in entry["Chunks"] as JsonArray ?? [])
            {
                if (c is not JsonObject chunk || !DateTime.TryParse(Text(chunk, "At"), System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var at))
                    throw new InvalidPayloadException($"Logs: a chunk of order {orderId} has no At the node read it at (RFC 3339).", new { field = "Logs", order = orderId });
                chunks.Add(new LogChunk(Whole(chunk, "Seq"), Text(chunk, "Stream") ?? "out", at,
                    chunk["Text"] is JsonValue t && t.TryGetValue<string>(out var text) ? text : string.Empty,
                    Whole(chunk, "DroppedBytes"), chunk["Last"] is JsonValue l && l.TryGetValue<bool>(out var last) && last));
            }
            if (chunks.Count == 0) throw new InvalidPayloadException($"Logs: order {orderId} carries no chunk.", new { field = "Logs", order = orderId });
            batches.Add(new JobLogs(order.AccountId, order.Id, chunks));
        }
        try
        {
            foreach (var batch in batches) await logs.PublishAsync(batch);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Node {Node}'s logs could not be published", node.Id);
            throw new PlatformUnavailableException("The platform could not take the logs; send them again in a moment.");
        }
    }

    /// <summary>A whole number the schema already held to zero or more; 0 when it was not sent.</summary>
    private static long Whole(JsonObject o, string name) => o[name] is JsonValue v && v.TryGetValue<double>(out var d) ? (long)d : 0;

    /// <summary>
    /// All or nothing: every fact is a CloudEvent with an id (the same one when told again), a type and the node's own source, and
    /// names an order placed on THIS node (by the node's id: a name is one account's), before any is sent. A fact told again, or
    /// about an order that has ended, is sent and recorded at most once by the market.
    /// </summary>
    private async Task ReportFactsAsync(CloudEventRequest request, JsonObject payload)
    {
        var tenant = Text(payload, "TenantId")!;
        var name = Text(payload, "Node")!;
        if (payload["Facts"] is not JsonArray facts || facts.Count == 0)
            throw new InvalidPayloadException("Facts: at least one CloudEvent the node told.", new { field = "Facts" });
        var (read, node) = await market.TryGetNodeAsync(tenant, name);
        if (!read) throw new PlatformUnavailableException("The node could not be read; try again in a moment.");
        if (node is null) throw new InvalidPayloadException("Node: no node of this account with this name.", new { field = "Node" });
        foreach (var item in facts)
        {
            if (item is not JsonObject fact) throw new InvalidPayloadException("Facts: each fact is a CloudEvent object.", new { field = "Facts" });
            var type = BestEvents.Text(fact, "type") ?? throw new InvalidPayloadException("Facts: a fact has no type.", new { field = "Facts" });
            if (BestEvents.Text(fact, "id") is null)
                throw new InvalidPayloadException($"Facts: '{type}' has no id; every fact carries the CloudEvent id it was told with, the same one when told again.", new { field = "Facts", type });
            var source = BestEvents.Text(fact, "source")
                ?? throw new InvalidPayloadException($"Facts: '{type}' has no source; a node's fact carries the node's own, such as best-peer/{node.Name}.", new { field = "Facts", type });
            if (source.StartsWith("io.windlet", StringComparison.OrdinalIgnoreCase))
                throw new InvalidPayloadException($"Facts: '{type}' names the platform as its source; a node's fact carries the node's own source, such as best-peer/{node.Name}.", new { field = "Facts", type });
            var factBytes = Encoding.UTF8.GetByteCount(fact.ToJsonString());
            if (factBytes > FactBytes)
                throw new InvalidPayloadException($"Facts: '{type}' takes {factBytes} bytes as JSON; a fact is at most {FactBytes} (16 KiB), since each is re-told as one event on the account's stream. Send a job's output with report-logs.", new { field = "Facts", type });
            var factData = fact["data"] as JsonObject;
            var orderId = (factData is null ? null : BestEvents.Text(factData, "order") ?? BestEvents.Text(factData, "job")) ?? BestEvents.Text(fact, "correlationid");
            var (orderRead, order) = orderId is null ? (true, null) : await market.TryGetOrderAsync(orderId);
            if (!orderRead) throw new PlatformUnavailableException("The orders could not be read; try again in a moment.");
            if (order is null || !string.Equals(order.NodeId, node.Id, StringComparison.Ordinal))
                throw new InvalidPayloadException($"Facts: '{type}' names no order placed on node {node.Name} (data.order, data.job or correlationid = the order's id from JobPlaced).", new { field = "Facts", type });
        }
        await ForwardAsync(request, "report-facts", payload);
    }

    private async Task ForwardAsync(CloudEventRequest request, string schema, JsonObject payload)
    {
        var command = new CloudEventRequest
        {
            Id = request.Id,
            Time = DateTime.UtcNow,
            Type = request.Type,
            Source = new Uri(Source, UriKind.Relative),
            DataContentType = "application/json",
            DataSchema = new Uri($"{schema}/1.0", UriKind.Relative),
            Data = payload
        };
        CommandSender.Carry(request.Data, payload);
        try
        {
            await bus.SendAsync(command, settings.MarketQueue);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "{Schema} could not be sent to Windlet.Market", schema);
            throw new PlatformUnavailableException("The platform could not take the command; try again in a moment.");
        }
    }

    private static string? Text(JsonObject o, string name) => o[name] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;
    private static long? Number(JsonObject o, string name) => o[name] is JsonValue v && v.TryGetValue<double>(out var n) ? (long)n : null;
    private static DateTime? Instant(JsonObject o, string name) =>
        DateTime.TryParse(Text(o, name), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var at) ? at : null;
}
