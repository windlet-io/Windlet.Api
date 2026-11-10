using System.Text.Json;
using System.Text.Json.Serialization;
using Windlet.Contracts.Model.Platform;

namespace Windlet.Services.Platform;

/// <summary>A compute API a size needs (or a device offers), at a version or newer: best-peer's shape.</summary>
public sealed record Compute(string Api, string? Version = null);

/// <summary>
/// One size on the menu (behavioralstate/spec#64): a name, its floors and a price. The fee is already in <c>price_per_second</c>: the
/// menu shows one price. An offer's floors are a size too (<see cref="Offer.Floors"/>), with <paramref name="DeviceNames"/>: then only a
/// device whose reported name is one of them serves it, whatever its memory (spec#249). <paramref name="ImageRoomFloorBytes"/> and
/// <paramref name="DownloadFloorBytesPerSecond"/> are what its node must meet (spec#287): the least image it can pull and the least speed
/// its link measured, the size's platform settings; null when none is set.
/// </summary>
public sealed record Size(
    string Name,
    string? Description,
    long MemoryBytes,
    Compute Compute,
    long? HostMemoryBytes,
    double Share,
    double PricePerSecond,
    long? DiskBytes,
    IReadOnlyList<string>? DeviceNames = null,
    long? ImageRoomFloorBytes = null,
    long? DownloadFloorBytesPerSecond = null);

/// <summary>
/// One offer on the menu (behavioralstate/spec#249, #251): a GPU model pooled across every host's cards of it. <paramref name="Id"/> is the
/// model's slug (<c>rtx-5090</c>), <paramref name="Model"/> its name as a renter reads it (<c>RTX 5090</c>), and <paramref name="DeviceNames"/>
/// the names nodes report the card by (<c>NVIDIA GeForce RTX 5090</c>), a list the platform keeps so a renamed driver string does not drop a
/// card off its offer. A card sells as the one offer that names it. The floors are what an order of it gets: device memory and the compute
/// API at a least version, host memory and disk. No speed is told: how fast a job runs on a card depends on the host (power limits,
/// cooling, the job itself), so the model is what a renter compares by, never a figure that would read as a promise. Nothing names a host
/// or a device.
/// </summary>
public sealed record Offer(
    string Id,
    string Model,
    string? Description,
    IReadOnlyList<string> DeviceNames,
    long MemoryBytes,
    Compute Compute,
    long? HostMemoryBytes,
    long? DiskBytes,
    double PricePerSecond)
{
    /// <summary>The floors a node must meet to be given an order of it (spec#287): those of the size its device memory makes it, laid on by <see cref="Menu.SetBy"/>.</summary>
    [JsonIgnore]
    public long? ImageRoomFloorBytes { get; init; }

    [JsonIgnore]
    public long? DownloadFloorBytesPerSecond { get; init; }

    /// <summary>The offer's floors as placement reads a size: a whole card, matched by its name.</summary>
    [JsonIgnore]
    public Size Floors => new(Id, Description, MemoryBytes, Compute, HostMemoryBytes, 1, PricePerSecond, DiskBytes, DeviceNames, ImageRoomFloorBytes, DownloadFloorBytesPerSecond);

    /// <summary>How the offer reads in a list: model, device memory in whole GB, the compute API and its least version (<c>RTX 5090 · 32 GB · CUDA 12.8</c>).</summary>
    [JsonIgnore]
    public string Title => $"{Model} · {(MemoryBytes + Menu.GiB / 2) / Menu.GiB} GB · {ApiName(Compute.Api)}{(Compute.Version is { Length: > 0 } v ? " " + v : "")}";

    private static string ApiName(string api) => api.ToLowerInvariant() switch { "cuda" => "CUDA", "rocm" => "ROCm", _ => api };
}

/// <summary>
/// A size filter (behavioralstate/spec#249, #251): floors with no price of their own, named after what they promise (<c>cuda-24gb</c>). It
/// accepts every offer that meets all of them (<see cref="Menu.Accepts"/>), so an order of it takes the cheapest such card that is free (<see cref="Menu.FloorsOf"/>).
/// </summary>
public sealed record Filter(
    string Id,
    string? Description,
    long MemoryBytes,
    Compute Compute,
    long? HostMemoryBytes,
    long? DiskBytes);

/// <summary>The platform's menu, priced in one currency, read from <c>menu.json</c> beside the host.</summary>
public sealed class Menu
{
    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true
    };

    public const long GiB = 1024L * 1024 * 1024;

    public string Currency { get; init; } = "EUR";
    public List<Size> Sizes { get; init; } = [];

    /// <summary>The offers, one per GPU model (spec#249): what the catalogue lists.</summary>
    public List<Offer> Offers { get; init; } = [];

    /// <summary>The size filters, each accepting the offers that meet its floors.</summary>
    public List<Filter> Filters { get; init; } = [];

    /// <summary>The offers a filter accepts: each whose device memory, host memory and disk are the filter's or more, on its compute API at its version or newer, cheapest first.</summary>
    public IReadOnlyList<Offer> Accepts(Filter filter) => [.. Offers
        .Where(o => o.MemoryBytes >= filter.MemoryBytes
            && string.Equals(o.Compute.Api, filter.Compute.Api, StringComparison.OrdinalIgnoreCase)
            && Placement.VersionAtLeast(o.Compute.Version, filter.Compute.Version)
            && (o.HostMemoryBytes ?? 0) >= (filter.HostMemoryBytes ?? 0)
            && (o.DiskBytes ?? 0) >= (filter.DiskBytes ?? 0))
        .OrderBy(o => o.PricePerSecond).ThenBy(o => o.Id, StringComparer.Ordinal)];

    /// <summary>
    /// What an order of a filter is placed by (spec#252): the filter's own floors, its card held to a device name one of the offers it accepts
    /// names, as market-pm places it. An accepted offer's own floors may be higher, so a card a filter order runs on can be one its offer would not.
    /// </summary>
    public Size FloorsOf(Filter filter)
    {
        var accepted = Accepts(filter);
        var by = SizeFor(filter.MemoryBytes);
        return new Size(filter.Id, filter.Description, filter.MemoryBytes, filter.Compute, filter.HostMemoryBytes, 1,
            accepted.Count == 0 ? 0 : accepted.Max(o => o.PricePerSecond), filter.DiskBytes, [.. accepted.SelectMany(o => o.DeviceNames)], by?.ImageRoomFloorBytes, by?.DownloadFloorBytesPerSecond);
    }

    /// <summary>The size a device memory makes a card (spec#287): the largest whose memory floor it meets, as a card sells (<see cref="Placement.MeetsMemory"/>); null under the smallest.</summary>
    public Size? SizeFor(long memoryBytes) => Sizes.Where(s => Placement.MeetsMemory(memoryBytes, s.MemoryBytes)).MaxBy(s => s.MemoryBytes);

    /// <summary>Every set of floors a node's readings may move the room of: each size, each offer and what each filter's orders are placed by.</summary>
    public IEnumerable<Size> AllFloors => Sizes.Concat(Offers.Select(o => o.Floors)).Concat(Filters.Select(FloorsOf));

    /// <summary>
    /// What is wrong with the menu's offers and filters, in words, none when nothing is: an id not of <see cref="NameShape"/> or used twice
    /// across offers and filters, or <see cref="Placement.OwnOffer"/>, an offer with no device name, a device name two offers claim (a card sells
    /// as one offer), and a filter that accepts no offer.
    /// </summary>
    public IReadOnlyList<string> Problems()
    {
        var problems = new List<string>();
        var ids = Offers.Select(o => o.Id).Concat(Filters.Select(f => f.Id)).ToList();
        problems.AddRange(ids.Where(id => !NameShape.IsMatch(id)).Select(id => $"'{id}' is not a name of lowercase letters, digits and hyphens"));
        problems.AddRange(ids.Where(id => id == Placement.OwnOffer).Select(id => $"'{id}' is the name an order by an account's own card is taken with (spec#291), never an offer's or a filter's"));
        problems.AddRange(ids.GroupBy(id => id, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => $"'{g.Key}' names more than one offer or filter"));
        problems.AddRange(Offers.Where(o => o.DeviceNames.Count == 0).Select(o => $"offer '{o.Id}' names no device"));
        problems.AddRange(Offers.SelectMany(o => o.DeviceNames.Select(n => (Name: n.Trim(), o.Id)))
            .GroupBy(d => d.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Select(d => d.Id).Distinct().Count() > 1)
            .Select(g => $"device '{g.Key}' is named by offers {string.Join(", ", g.Select(d => d.Id).Distinct())}"));
        problems.AddRange(Filters.Where(f => Accepts(f).Count == 0).Select(f => $"filter '{f.Id}' accepts no offer"));
        return problems;
    }

    /// <summary>
    /// Each offer still on <paramref name="after"/> that a filter of the same id accepted on <paramref name="before"/> and no longer accepts,
    /// in the filters' order then the offers': what set-offers names in its answer (behavioralstate/spec#274). An offer or a filter removed is
    /// not one, since its removal was the change asked.
    /// </summary>
    public static IReadOnlyList<(string Offer, string Filter)> Dropped(Menu before, Menu after) => [.. after.Filters
        .Select(f => (Filter: f, Was: before.Filters.FirstOrDefault(b => b.Id == f.Id)))
        .Where(p => p.Was is not null)
        .SelectMany(p =>
        {
            var still = after.Accepts(p.Filter).Select(o => o.Id).ToHashSet(StringComparer.Ordinal);
            return before.Accepts(p.Was!).Select(o => o.Id)
                .Where(id => !still.Contains(id) && after.Offers.Any(o => o.Id == id))
                .Select(id => (Offer: id, Filter: p.Filter.Id));
        })];

    /// <summary>
    /// What disk_most_bytes and image_most_bytes round down to (market.menu_step_bytes, spec#298): its default until the settings lay theirs
    /// on (<see cref="SetBy"/>), never menu.json's. 0 is the exact figure.
    /// </summary>
    [JsonIgnore]
    public long StepBytes { get; init; } = PlatformSettings.Find(PlatformSettings.MarketMenuStepBytes)!.Default;

    /// <summary>A figure in whole steps of <see cref="StepBytes"/>, or as it is when the step is 0.</summary>
    public long Stepped(long bytes) => StepBytes > 0 ? bytes / StepBytes * StepBytes : bytes;

    /// <summary>How many steps a figure holds, or the figure itself when the step is 0: what the streams' feeder compares a node's readings by.</summary>
    public long Steps(long bytes) => StepBytes > 0 ? bytes / StepBytes : bytes;

    /// <summary>
    /// The disk an order by an own card takes unless its DiskBytes names another (market.own_disk_bytes, spec#308): its default until the
    /// settings lay theirs on (<see cref="SetBy"/>).
    /// </summary>
    [JsonIgnore]
    public long OwnDiskBytes { get; init; } = PlatformSettings.Find(PlatformSettings.MarketOwnDiskBytes)!.Default;

    /// <summary>
    /// The host memory a job of an order by an own card holds of its node's job memory (market.own_job_memory_bytes, spec#312): its default
    /// until the settings lay theirs on (<see cref="SetBy"/>).
    /// </summary>
    [JsonIgnore]
    public long OwnJobMemoryBytes { get; init; } = PlatformSettings.Find(PlatformSettings.MarketOwnJobMemoryBytes)!.Default;

    /// <summary>The most disk an order may ask for (run-job's DiskBytes, behavioralstate/spec#190); none sells no disk past a size's own.</summary>
    public long? MaxDiskBytes { get; init; }

    /// <summary>What each GiB of an order's disk past its size's own adds to its price per second, the fee included.</summary>
    public double? ExtraDiskPricePerGibSecond { get; init; }

    /// <summary>An order's price per second with a disk of <paramref name="diskBytes"/>: its size's, and each GiB past the size's disk, rounded up, at the extra disk's price.</summary>
    public double PriceWithDisk(Size size, long diskBytes)
    {
        var extra = Math.Max(0, diskBytes - (size.DiskBytes ?? 0));
        return Math.Round(size.PricePerSecond + (extra + GiB - 1) / GiB * (ExtraDiskPricePerGibSecond ?? 0), 12);
    }

    /// <summary>
    /// The menu as the platform's settings hold it: each size at the price its amounts make (behavioralstate/spec#201) and with the disk
    /// its setting holds (behavioralstate/spec#241), its floors as they are; the offers and the filters as an administrator last set them
    /// (set-offers, spec#257, the settings <see cref="PlatformSettings.MenuOffers"/> and <see cref="PlatformSettings.MenuFilters"/>), else
    /// menu.json's. Every reader of a price, a disk, an offer or a filter reads this one. Each offer takes the node floors of the size its
    /// device memory makes it (spec#287), and each filter's orders do too (<see cref="FloorsOf"/>).
    /// </summary>
    public Menu SetBy(IReadOnlyList<PlatformSetting> set)
    {
        var sized = new Menu { Sizes = [.. Sizes.Select(s => PlatformSettings.Sized(set, PlatformSettings.Priced(set, s)))] };
        return new()
        {
            Currency = Currency,
            StepBytes = PlatformSettings.Value(set, PlatformSettings.MarketMenuStepBytes),
            OwnDiskBytes = PlatformSettings.Value(set, PlatformSettings.MarketOwnDiskBytes),
            OwnJobMemoryBytes = PlatformSettings.Value(set, PlatformSettings.MarketOwnJobMemoryBytes),
            MaxDiskBytes = MaxDiskBytes,
            ExtraDiskPricePerGibSecond = ExtraDiskPricePerGibSecond,
            Sizes = sized.Sizes,
            Offers = [.. (ListSet<Offer>(set, PlatformSettings.MenuOffers) ?? Offers).Select(o => sized.SizeFor(o.MemoryBytes) is { } by
                ? o with { ImageRoomFloorBytes = by.ImageRoomFloorBytes, DownloadFloorBytesPerSecond = by.DownloadFloorBytesPerSecond }
                : o)],
            Filters = ListSet<Filter>(set, PlatformSettings.MenuFilters) ?? Filters
        };
    }

    /// <summary>A list an administrator set, as its JSON; null when none is set or it does not read, so menu.json's holds.</summary>
    private static List<T>? ListSet<T>(IReadOnlyList<PlatformSetting> set, string name)
    {
        if (set.FirstOrDefault(s => s.Name == name)?.Value is not { Length: > 0 } json) return null;
        try { return JsonSerializer.Deserialize<List<T>>(json, Json) is { } list && list.All(i => i is not null) ? list : null; }
        catch (JsonException) { return null; }
    }

    /// <summary>A list as set-offers records it: the menu's own JSON, snake_case, with no field that is null.</summary>
    public static string Canonical<T>(IReadOnlyList<T> list) => JsonSerializer.Serialize(list, Json);

    public Size? Find(string? name) => name is null ? null : Sizes.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.Ordinal));

    public static Menu Load(string path)
    {
        if (!File.Exists(path)) return new Menu { Currency = "EUR", Sizes = [] };
        return JsonSerializer.Deserialize<Menu>(File.ReadAllText(path), Json) ?? new Menu();
    }

    /// <summary>The name shape a size (and a node) has: best-peer's NAME_SHAPE (<c>\z</c>, since <c>$</c> also matches before a final newline).</summary>
    public static readonly System.Text.RegularExpressions.Regex NameShape = new(@"^[a-z0-9][a-z0-9-]{0,63}\z", System.Text.RegularExpressions.RegexOptions.Compiled);
}
