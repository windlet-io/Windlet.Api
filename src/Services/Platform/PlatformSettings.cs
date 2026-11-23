using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Windlet.Contracts.Model.Platform;

namespace Windlet.Services.Platform;

/// <summary>
/// One platform setting the edge knows: what it governs, its unit, its default until an administrator sets it, and its bounds. A setting
/// that holds a list of exact host names rather than a number has its default in <paramref name="DefaultSites"/>, one that holds a single
/// name in <paramref name="DefaultText"/>, and neither has numeric bounds.
/// </summary>
public sealed partial record PlatformSettingDefinition(string Name, string Label, string Unit, long Default, long Minimum, long Maximum, string Description, string? DefaultSites = null, string? DefaultText = null)
{
    public bool IsSites => DefaultSites is not null;
    public bool IsText => DefaultText is not null;

    /// <summary>The group this setting is read in: its name's first part says it, and the registry's quota goes with storage's.</summary>
    public string Category => Name[..Name.IndexOf('.')] switch
    {
        "registry" or "storage" => "Storage",
        "funding" => "Funding",
        "console" => "Console",
        "jobs" => "Jobs",
        "price" => "Prices",
        "size" => "Sizes",
        "market" => "Market",
        _ => "General"
    };

    /// <summary>The name this setting holds: the one an administrator set, when it is one this setting takes, else the default.</summary>
    public string TextOf(PlatformSetting? set) => set?.Value is { } held && TextName().IsMatch(held) ? held : DefaultText!;

    [GeneratedRegex(@"^[a-z0-9][a-z0-9._:-]{0,63}\z")]
    private static partial Regex TextName();

    /// <summary>The value as text, the way Accounting records it, or the refusal naming Value and the bounds.</summary>
    public (string? Value, string? Refusal) Canonical(JsonNode? value)
    {
        if (IsSites) return PlatformSettings.CanonicalSites(value);
        if (IsText)
            return value is JsonValue named && named.TryGetValue<string>(out var name) && TextName().IsMatch(name.Trim())
                ? (name.Trim(), null)
                : (null, $"Value must be one name of at most 64 lowercase letters, digits, dots, colons or hyphens for {Name}, such as {DefaultText}.");
        var text = value switch
        {
            JsonValue v when v.GetValueKind() == JsonValueKind.Number => v.ToJsonString(),
            JsonValue v when v.TryGetValue<string>(out var s) => s.Trim(),
            _ => null
        };
        if (Unit == PlatformSettings.Flag)
            return text is "0" or "1" ? (text, null) : (null, $"Value must be 1 (on) or 0 (off) for {Name}, as a digit or a JSON integer.");
        var bounds = $"between {Minimum} and {Maximum} {Unit} for {Name} ({PlatformSettings.Show(this, Minimum)} to {PlatformSettings.Show(this, Maximum)})";
        if (text is null || !WholeNumber().IsMatch(text))
            return (null, $"Value must be a whole number of {Unit}, as digits or a JSON integer, {bounds}.");
        if (!long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number) || number < Minimum || number > Maximum)
            return (null, $"Value must be {bounds}.");
        return (number.ToString(CultureInfo.InvariantCulture), null);
    }

    [GeneratedRegex(@"^-?[0-9]+\z")]
    private static partial Regex WholeNumber();

    /// <summary>The value this setting holds: the one an administrator set, when it is one this catalogue takes, else the default.</summary>
    public long ValueOf(PlatformSetting? set) =>
        set is not null && long.TryParse(set.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var v) && v >= Minimum && v <= Maximum ? v : Default;
}

/// <summary>
/// The platform's settings (behavioralstate/spec#148): what the platform allows every account, set by an administrator on the
/// admin lane (<c>set-platform-setting</c>) and read there (<c>get-platform-settings</c>), in place of configuration. Each is a
/// fact on Windlet.Accounting's platform stream; this catalogue is what each one means, its bounds and the value it holds
/// until set. A new setting is one entry here and its name in set-platform-setting's Name enum (a test holds the two equal).
/// </summary>
public static partial class PlatformSettings
{
    private const long GiB = 1024L * 1024 * 1024;

    public const string RegistryQuotaBytes = "registry.quota_bytes";
    public const string StorageQuotaBytes = "storage.quota_bytes";
    public const string StorageUrlSeconds = "storage.url_seconds";
    public const string StorageOutputSeconds = "storage.output_seconds";
    public const string StorageInputSeconds = "storage.input_seconds";
    public const string StorageMaxOpenUploads = "storage.max_open_uploads";
    public const string FleetReturnMultiplier = "price.fleet_return_multiplier";
    public const string ReturnMultiplier = "price.return_multiplier";
    public const string FundingMinTopUp = "funding.min_top_up";
    public const string FundingMaxTopUp = "funding.max_top_up";
    public const string JobsAllowedSites = "jobs.allowed_sites";
    public const string JobsRelayGibPerOrder = "jobs.relay_gib_per_order";
    public const string JobsLandedPerOrder = "jobs.landed_per_order";
    public const string JobsOrderTokenSeconds = "jobs.order_token_seconds";
    public const string MarketOwnNodesOnly = "market.own_nodes_only";
    public const string MarketIdleNodeSeconds = "market.idle_node_seconds";
    public const string MarketMenuStepBytes = "market.menu_step_bytes";
    public const string MarketOwnDiskBytes = "market.own_disk_bytes";
    public const string MarketOwnJobMemoryBytes = "market.own_job_memory_bytes";
    public const string ConsoleModel = "console.model";
    public const string ConsoleTurnsPerDay = "console.turns_per_day";
    /// <summary>
    /// The menu's offers and filters as an administrator set them (set-offers, behavioralstate/spec#257), each a JSON list on the platform's
    /// stream as any setting is; not in the catalogue, since set-offers checks them together and set-platform-setting never takes them.
    /// While neither is set, menu.json's hold.
    /// </summary>
    public const string MenuOffers = "menu.offers";
    public const string MenuFilters = "menu.filters";
    public const string Datacenter = "datacenter";
    public const string Consumer = "consumer";

    /// <summary>What set-account-price takes as Value to end an account's override, so the account holds the global amount again.</summary>
    public const string NoOverride = "default";

    /// <summary>What a job that asks for a network reaches until an administrator sets otherwise (spec#211): the exact hosts measured for pip, Hugging Face and Ollama, no storage provider's wildcard.</summary>
    public const string DefaultSites = "pypi.org,files.pythonhosted.org,huggingface.co,us.aws.cdn.hf.co,cas-server.xethub.hf.co,registry.ollama.ai,ollama.com,dd20bb891979d25aebc8bec07b2b3bbc.r2.cloudflarestorage.com";
    public const int MostSites = 64;
    private const int MostSitesLength = 4096;

    /// <summary>The unit of a setting that is on (1) or off (0): its refusal and its value say so in words.</summary>
    public const string Flag = "flag";
    private const string PerHour = "millionths per hour";
    private const string Hundredths = "hundredths";
    private const string Millionths = "millionths";
    private const long MostPerHour = 1_000_000_000;
    private const long LeastBase = 1;
    /// <summary>The most one charge can hold at the payment provider, 999999.99, in millionths: past it the page could not open.</summary>
    private const long MostOneCharge = 999_999_990_000;
    private const long MostMultiplier = 300;
    private const long ConsumerBasePercent = 30;

    /// <summary>Told with a setting one account can hold its own value of, so whoever moves the platform's knows it moves not every account.</summary>
    public const string OwnValueHeld = "One account can hold its own value of it, given with set-account-setting and read with get-account-settings: that account keeps it whatever the platform's becomes (spec#148).";

    /// <summary>What get-account-prices adds to an amount's own description: an amount may apply globally while an override of it does not yet.</summary>
    public const string OverrideHeld = "An override for one account is held, and not applied yet: it applies once an order is priced by the node it runs on (spec#201).";

    /// <summary>Each size of the shipped menu.json, in millionths of its currency per hour: what a size costs until an administrator sets its amounts.</summary>
    private static readonly (string Size, long PerHour)[] MenuPrices = [("small", 144_000), ("medium", 396_000), ("large", 684_000), ("xlarge", 2_160_000)];

    /// <summary>
    /// The price's amounts (behavioralstate/spec#201): each size's base and return per tier, global until an administrator overrides
    /// one for an account. A price is base + return x multiplier: the base has to be paid at every multiplier and takes no 0, so no
    /// multiplier makes a free job.
    /// </summary>
    public static readonly IReadOnlyList<PlatformSettingDefinition> Amounts = [.. MenuPrices.SelectMany(p => AmountsOf(p.Size, p.PerHour))];

    /// <summary>Each size's disk in the shipped menu.json: what it includes until an administrator sets otherwise.</summary>
    private static readonly (string Size, long Bytes)[] MenuDisks = [("small", 20 * GiB), ("medium", 50 * GiB), ("large", 100 * GiB), ("xlarge", 150 * GiB)];

    /// <summary>
    /// The sizes of the shipped menu.json, smallest first, each with the node floors of spec#287 it holds until an administrator sets
    /// otherwise: the image room an image of the size's own weights takes, and the link that brings that image in within the hour an order
    /// has to start (storage.input_seconds' default).
    /// </summary>
    private static readonly (string Size, long ImageRoom, long Download)[] MenuSizes =
        [("small", 20 * GiB, 6_000_000), ("medium", 30 * GiB, 9_000_000), ("large", 50 * GiB, 15_000_000), ("xlarge", 80 * GiB, 24_000_000)];

    /// <summary>The most a node floor may ask: an image of 2 TiB, a link of 10 GB a second.</summary>
    private const long MostImageRoomFloor = 2048 * GiB;
    private const long MostDownloadFloor = 10_000_000_000;

    public const string BytesPerSecond = "bytes per second";

    /// <summary>
    /// What a node must meet to be given an order of each size (behavioralstate/spec#287): the least image it can pull (the lower of its
    /// image bound and the room on the disk its engine pulls to, past its disk floor, as get-fleet-node's image_room_bytes and
    /// image_bound_bytes say) and the least speed its link measured to the platform's registry. 0 is none. A node that does not meet one is
    /// not offered at the size, on get-menu and in placement, and an order of an offer or a filter is held to those of the size its device
    /// memory makes it. Read on every reading, so a node that falls under one leaves the size until it meets it again.
    /// </summary>
    public static readonly IReadOnlyList<PlatformSettingDefinition> NodeFloors = [.. MenuSizes.SelectMany(floors =>
    {
        var size = floors.Size;
        return new PlatformSettingDefinition[]
        {
            new(ImageRoomFloorName(size), $"{size}: image room a node needs", "bytes", floors.ImageRoom, 0, MostImageRoomFloor,
                $"The least image a node must be able to pull to be offered at {size}: the lower of its image bound (WINDLET_IMAGE_BOUND) and the room on the disk its container engine pulls to, past its disk floor (WINDLET_DISK_FLOOR). Set it to what an image of the size's own weights takes, so every {size} node pulls one. A node that said neither meets none. While an order runs on a node its image is not in the room the node says, so the floor holds as it was until its orders end. 0: no floor. Applies to get-menu, placement and every {size} order taken from then on, and to the offers and filters whose device memory makes them {size}."),
            new(DownloadFloorName(size), $"{size}: link speed a node needs", BytesPerSecond, floors.Download, 0, MostDownloadFloor,
                $"The least speed, in bytes a second, a node's link must have measured to the platform's registry (its speed test when it starts) to be offered at {size}. With {StorageInputSeconds} it says what every {size} node brings in before an order's window ends: this times the window. Set it so the size's image room floor arrives within that window. A node that measured none meets none. 0: no floor. Applies to get-menu, placement and every {size} order taken from then on, and to the offers and filters whose device memory makes them {size}.")
        };
    })];

    /// <summary>The most disk an order may have, the shipped menu.json's max_disk_bytes: no size includes more than an order may ask for.</summary>
    private const long MostDisk = 500 * GiB;

    /// <summary>
    /// The disk each size includes (behavioralstate/spec#241): the working disk an order gets on its node for /input, /output and /work, laid
    /// over the menu by <see cref="Menu.SetBy"/> for every reader of it.
    /// </summary>
    public static readonly IReadOnlyList<PlatformSettingDefinition> Disks = [.. MenuDisks.Select(d => new PlatformSettingDefinition(DiskName(d.Size), $"{d.Size}: disk included", "bytes", d.Bytes, GiB, MostDisk,
        $"The working disk a {d.Size} order gets on its node for /input, /output and /work, and the least an order of it may have (run-job's DiskBytes buys more, up to get-menu's max_disk_bytes). Applies to get-menu, to placement and to every order taken from then on; an order taken already keeps its disk. A node whose free disk, less what its orders hold, is under it is not free for {d.Size}. It reaches only an order by size (run-job's Size): an order of an offer or a filter (run-job's Offer or Filter) gets the disk that offer or filter holds, which set-offers changes and get-offers shows."))];

    public static readonly IReadOnlyList<PlatformSettingDefinition> All =
    [
        new(RegistryQuotaBytes, "Registry quota per account", "bytes", 50 * GiB, GiB, 10 * 1024 * GiB,
            "What each account may keep in the platform's image registry, its images' layers counted once each; get-registry states it to the account. Not enforced yet: what an account keeps is not measured, so no push is refused for it."),
        new(StorageQuotaBytes, "Storage quota per account", "bytes", 50 * GiB, GiB, 10 * 1024 * GiB,
            "What each account may keep in the platform's object storage: the objects it uploaded and the outputs of its orders, counted from their facts. An output is always stored, so a run's result is never lost; over the quota the account is refused new uploads and new orders by name until it deletes enough. get-storage states it to the account."),
        new(StorageUrlSeconds, "Storage URL lifetime", "seconds", 900, 60, 86400,
            "How long every presigned URL the platform gives works: an upload's, a download's and a node's."),
        new(StorageOutputSeconds, "Output upload window", "seconds", 7200, 60, 604800,
            "How long a node has after its run ends to upload the order's output; market-pm fails an output still pending past it."),
        new(StorageInputSeconds, "Input fetch window", "seconds", 3600, 60, 86400,
            "How long a node has, once an order is placed on it, to fetch its inputs and start it; market-pm fails a placed order not started past it."),
        new(StorageMaxOpenUploads, "Open uploads per account", "uploads", 100, 1, 10000,
            "How many uploads an account may have open (requested, not completed or aborted) at once; each reserves its declared bytes of the account's quota until it is completed, aborted or swept after 24 hours."),
        new(FundingMinTopUp, "Smallest top-up", Millionths, 5_000_000, 500_000, MostOneCharge,
            "The least start-top-up opens a payment page for, before tax, in millionths of the menu's currency (5000000 is 5.00), a whole cent and never above the largest top-up; less is refused naming the bounds."),
        new(FundingMaxTopUp, "Largest top-up", Millionths, 1_000_000_000, 500_000, MostOneCharge,
            "The most start-top-up opens a payment page for, before tax, in millionths of the menu's currency (1000000000 is 1000.00), a whole cent and never below the smallest top-up; more is refused naming the bounds."),
        .. Amounts,
        new(ConsoleModel, "Console model", "name", 0, 0, 0,
            "The model the Console runs on, for every person, on the platform's key and on a person's own. A name the provider does not know stops every turn with an error until it is set again.",
            DefaultText: "gpt-5.6-luna"),
        new(ConsoleTurnsPerDay, "Console turns per person per day", "turns", 100, 1, 100000,
            "How many turns of the Console one person starts in a day, whichever key pays for them."),
        new(JobsLandedPerOrder, "Files a job may land", "files", 1000, 1, 100_000,
            "How many files of /land one order may store: each is a fact on the order's stream, so a stream stays small. Past it a file stays on the order's disk and the job's logs say why."),
        new(JobsAllowedSites, "Sites a job may reach", "hosts", 0, 0, 0,
            "The sites an order with Network sites may download from over https, as exact host names separated by commas, read when the order is taken: an order already taken keeps its list. No wildcard, address, scheme, port or path, so this can never say the open internet; each host must not resolve to a private address, which the node refuses whatever this says.", DefaultSites),
        new(JobsRelayGibPerOrder, "Traffic an order's port may carry", "GiB", 100, 1, 1024 * 1024,
            "How much one order's port may carry through the gateway, both directions counted, read when the gateway routes a request: past it, its requests are refused in words, and one open is cut. The gateway counts afresh when it restarts, so this is a guard and not a meter. Not priced yet: the gateway's logs say what orders carry, so a price can be set from real figures.", null),
        new(JobsOrderTokenSeconds, "How long an order token lasts", "seconds", 300, 60, 3600,
            "How long a token issue-order-token answers reaches its order's port, read when it is issued: a token already issued keeps its own expiry. Nothing ends a token before then but its order ending, so this is how long a server that should no longer reach the port still can; an hour at most."),
        new(FleetReturnMultiplier, "The fleet's return multiplier", Hundredths, 100, 0, MostMultiplier,
            "What the fleet's return is multiplied by, in hundredths: 100 is 1.00, the default return; 0 charges nothing on top of the base; 120 is a return 20% larger. Each size's datacenter price per second is its base plus its return times this, on get-menu and on every order by size placed from then on; an order placed already keeps the price on its receipt. An offer's price is its own, which set-offers changes."),
        new(MarketOwnNodesOnly, "Own nodes only", Flag, 0, 0, 1,
            "1: every node takes only orders of the account it is registered on, a person's or a workspace's, and an account's get-menu, short_of and waits_for count only its own nodes (behavioralstate/spec#290, the private fleet). 0: an order is placed on any account's node that fits, the marketplace. An order already placed stays where it is."),
        new(MarketIdleNodeSeconds, "Idle node notice", "seconds", 1800, 0, 604800,
            "How long a node may be open and up with no order placed on it before the market says it is idle (behavioralstate/spec#333): get-nodes and get-node then give its idle_since, and its account's stream tells NodeChanged (event NodeIdled), once for the stretch, until an order is placed on it (NodeIdleEnded) or it is closed, retired or lost, each told as its own change. A rented machine left on is charged by its provider all that time. 0: no node is ever said idle. A node already said idle stays so until its stretch ends."),
        new(MarketMenuStepBytes, "Menu step", "bytes", 5 * GiB, 0, 100 * GiB,
            "The step get-menu's disk_most_bytes and image_most_bytes round down to, and the stream's Menu moves by, so an account reads no other account's order or image off a node's disk while nodes take any account's orders. 0: the exact figures, for a private fleet where every node serves only its own account (market.own_nodes_only on). Applies to get-menu and the streams from the next read."),
        new(MarketOwnDiskBytes, "Own card disk", "bytes", 50 * GiB, GiB, 10240 * GiB,
            "The disk an order by one of the account's own cards (run-job's Model, behavioralstate/spec#291) takes when it names no DiskBytes, and the disk get-menu's own_models states and counts its free cards by (behavioralstate/spec#308). A freshly onboarded machine should hold it, since a size's disk is what the marketplace sells and not what a team's own machine has free. An order names less, or more up to get-menu's max_disk_bytes, with DiskBytes. Keep it at most max_disk_bytes: above it, an order that names no DiskBytes is refused, naming this setting. Applies to get-menu and to orders taken from the next read; an order taken keeps its disk."),
        new(MarketOwnJobMemoryBytes, "Own card job memory", "bytes", 4 * GiB, GiB, 1024 * GiB,
            "The host memory a job of an order by one of the account's own cards (run-job's Model) holds of its node's job memory (behavioralstate/spec#312): the order records it, its node gives the job that much, and placement and get-menu's own_models count it against what the node's jobs share, so a node whose job memory is taken waits instead of failing the job. The default is what a node gives a job whose order names none. onboard-node's needs count it for the account's own cards. Applies to get-menu and to orders taken from the next read; an order taken keeps its memory."),
        .. Disks,
        .. NodeFloors
    ];

    /// <summary>What set-account-price may override for one account: every amount, and the account's own return multiplier.</summary>
    public static readonly IReadOnlyList<PlatformSettingDefinition> AccountPrices =
    [
        .. Amounts,
        new(ReturnMultiplier, "The account's return multiplier", Hundredths, 100, 0, MostMultiplier,
            "What this account's return is multiplied by, in hundredths: 100 is 1.00, the default return; 0 charges nothing on top of the base; 120 is a return 20% larger. Held, and not applied yet: it applies once an order is priced by the node it runs on (spec#201).")
    ];

    /// <summary>
    /// The platform settings an administrator may give one account its own value of (behavioralstate/spec#148 decision 8), with
    /// set-account-setting: the registry quota first. The account holds the platform's value until then, and reads its own where the
    /// setting applies (get-registry), never setting it.
    /// </summary>
    public static IReadOnlyList<PlatformSettingDefinition> AccountOwn => [Find(RegistryQuotaBytes)!];

    public static PlatformSettingDefinition? FindAccountOwn(string? name) => AccountOwn.FirstOrDefault(d => string.Equals(d.Name, name, StringComparison.Ordinal));

    /// <summary>An account's own value of a setting: what an administrator gave it, when that is one the setting takes; null while it holds the platform's.</summary>
    public static long? OwnValue(PlatformSettingDefinition definition, IReadOnlyList<PlatformSetting> own) =>
        own.FirstOrDefault(s => s.Name == definition.Name) is { } held && long.TryParse(held.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var v) && v >= definition.Minimum && v <= definition.Maximum ? v : null;

    /// <summary>What a setting holds for one account: its own value, or else the platform's.</summary>
    public static long ValueFor(PlatformSettingDefinition definition, IReadOnlyList<PlatformSetting> platform, IReadOnlyList<PlatformSetting> own) =>
        OwnValue(definition, own) ?? definition.ValueOf(platform.FirstOrDefault(s => s.Name == definition.Name));

    /// <summary>The sites a job may reach as the platform's settings hold them.</summary>
    public static IReadOnlyList<string> Sites(IReadOnlyList<PlatformSetting> set) =>
        (set.FirstOrDefault(s => s.Name == JobsAllowedSites)?.Value ?? DefaultSites).Split(',');

    /// <summary>A list of sites as Accounting records it, lowercase and each once, or the refusal naming Value and what a site is.</summary>
    public static (string? Value, string? Refusal) CanonicalSites(JsonNode? value)
    {
        const string shape = "Value must be the sites a job may reach, as exact host names separated by commas, such as pypi.org,huggingface.co";
        if (value is not JsonValue text || !text.TryGetValue<string>(out var list)) return (null, $"{shape}.");
        var sites = list.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(s => s.ToLowerInvariant()).Distinct().ToList();
        if (sites.Count == 0) return (null, $"{shape}: at least one.");
        if (sites.Count > MostSites) return (null, $"{shape}: at most {MostSites}, and this names {sites.Count}.");
        if (sites.FirstOrDefault(s => !SiteShape().IsMatch(s) || ImageRegistry.IsLocal(s)) is { } refused)
            return (null, $"{shape}: {refused} is not one. No wildcard, address, scheme, port or path, and the open internet is not a value of this setting.");
        var canonical = string.Join(',', sites);
        return canonical.Length > MostSitesLength ? (null, $"{shape}: at most {MostSitesLength} characters in all.") : (canonical, null);
    }

    [GeneratedRegex(@"^(?=.{1,253}\z)([a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z]([a-z0-9-]{0,61}[a-z0-9])?\z")]
    private static partial Regex SiteShape();

    public static string AmountName(string size, string tier, string part) => $"price.{size}.{tier}.{part}";

    public static string DiskName(string size) => $"size.{size}.disk_bytes";

    public static string ImageRoomFloorName(string size) => $"size.{size}.image_room_bytes";

    public static string DownloadFloorName(string size) => $"size.{size}.download_bytes_per_second";

    /// <summary>
    /// The size with the disk its setting holds and the node floors its settings hold (spec#287): a size whose disk is not set keeps the
    /// menu's own, as does one the catalogue does not hold; a floor of 0 is none.
    /// </summary>
    public static Size Sized(IReadOnlyList<PlatformSetting> set, Size size)
    {
        var name = DiskName(size.Name);
        var sized = Find(name) is null || !set.Any(s => s.Name == name) ? size : size with { DiskBytes = Value(set, name) };
        long? Floor(string floor) => Find(floor) is null ? null : Value(set, floor) is > 0 and var v ? v : null;
        return sized with { ImageRoomFloorBytes = Floor(ImageRoomFloorName(size.Name)), DownloadFloorBytesPerSecond = Floor(DownloadFloorName(size.Name)) };
    }

    private static IEnumerable<PlatformSettingDefinition> AmountsOf(string size, long perHour)
    {
        var consumerBase = perHour * ConsumerBasePercent / 100;
        yield return new(AmountName(size, Datacenter, "base"), $"{size}, datacenter: base", PerHour, perHour, LeastBase, MostPerHour,
            $"What a {size} order on a datacenter machine pays per hour before any return, in millionths of the menu's currency: the rent per hour sold, allowing for idle time, which is paid at every multiplier. Applies to get-menu and to every order of the {size} size placed from then on; an offer's price is its own, which set-offers changes and get-offers shows.");
        yield return new(AmountName(size, Datacenter, "return"), $"{size}, datacenter: return", PerHour, 0, 0, MostPerHour,
            $"What a {size} order on a datacenter machine pays per hour on top of its base at multiplier 1, in millionths of the menu's currency; it is multiplied by {FleetReturnMultiplier}. Applies to get-menu and to every order of the {size} size placed from then on; an offer's price is its own, which set-offers changes and get-offers shows.");
        yield return new(AmountName(size, Consumer, "base"), $"{size}, consumer: base", PerHour, consumerBase, LeastBase, MostPerHour,
            $"What a {size} order on a consumer host's machine pays per hour to the platform, in millionths of the menu's currency, at every multiplier. Held, and not applied yet: it applies once an order can choose the consumer tier (spec#201).");
        yield return new(AmountName(size, Consumer, "return"), $"{size}, consumer: return", PerHour, perHour - consumerBase, 0, MostPerHour,
            $"What a {size} order on a consumer host's machine pays per hour to its host at multiplier 1, in millionths of the menu's currency. Held, and not applied yet: it applies once an order can choose the consumer tier (spec#201).");
    }

    /// <summary>
    /// The size at the price its datacenter amounts make, per second. A size with neither of its amounts nor the multiplier set keeps
    /// the menu's own price, as does a size the catalogue does not hold.
    /// </summary>
    public static Size Priced(IReadOnlyList<PlatformSetting> set, Size size)
    {
        var (baseName, returnName) = (AmountName(size.Name, Datacenter, "base"), AmountName(size.Name, Datacenter, "return"));
        if (Find(baseName) is null || !set.Any(s => s.Name == baseName || s.Name == returnName || s.Name == FleetReturnMultiplier)) return size;
        var perHour = Value(set, baseName) + Value(set, returnName) * Value(set, FleetReturnMultiplier) / 100.0;
        return size with { PricePerSecond = Math.Round(perHour / 3600 / 1_000_000, 12) };
    }

    public static PlatformSettingDefinition? FindAccountPrice(string? name) => AccountPrices.FirstOrDefault(d => string.Equals(d.Name, name, StringComparison.Ordinal));

    public static string Text(IReadOnlyList<PlatformSetting> set, string name) =>
        Find(name)!.TextOf(set.FirstOrDefault(s => s.Name == name));

    /// <summary>Whether every node takes only its own account's orders (market.own_nodes_only, spec#290).</summary>
    public static bool OwnNodesOnly(IReadOnlyList<PlatformSetting> set) => Value(set, MarketOwnNodesOnly) == 1;

    public static long Value(IReadOnlyList<PlatformSetting> set, string name) =>
        Find(name)!.ValueOf(set.FirstOrDefault(s => s.Name == name));

    public static PlatformSettingDefinition? Find(string? name) => All.FirstOrDefault(d => string.Equals(d.Name, name, StringComparison.Ordinal));

    public static string Show(PlatformSettingDefinition definition, long value) =>
        definition.Unit == "bytes" && value % GiB == 0 ? $"{value / GiB} GiB"
        : definition.Unit == BytesPerSecond && value % 1_000_000 == 0 ? $"{value / 1_000_000} MB/s"
        : definition.Unit == Flag ? (value == 1 ? "on" : "off")
        : $"{value} {definition.Unit}";
}
