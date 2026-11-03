using System.Text.Json;
using System.Text.Json.Serialization;
using Windlet.Contracts.Model.Platform;

namespace Windlet.Services.Platform;

/// <summary>A compute API a size needs (or a device offers), at a version or newer: best-peer's shape.</summary>
public sealed record Compute(string Api, string? Version = null);

/// <summary>
/// One size on the menu (behavioralstate/spec#64): a name, its floors and a price. A client deals in sizes; nothing here names
/// the hardware that serves one. The fee is already in <c>price_per_second</c>: the menu shows one price.
/// </summary>
public sealed record Size(
    string Name,
    string? Description,
    long MemoryBytes,
    Compute Compute,
    long? HostMemoryBytes,
    double Share,
    double PricePerSecond,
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
    /// its setting holds (behavioralstate/spec#241), its floors as they are. Every reader of a size's price or disk reads this one.
    /// </summary>
    public Menu SetBy(IReadOnlyList<PlatformSetting> set) => new()
    {
        Currency = Currency,
        MaxDiskBytes = MaxDiskBytes,
        ExtraDiskPricePerGibSecond = ExtraDiskPricePerGibSecond,
        Sizes = [.. Sizes.Select(s => PlatformSettings.Sized(set, PlatformSettings.Priced(set, s)))]
    };

    public Size? Find(string? name) => name is null ? null : Sizes.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.Ordinal));

    public static Menu Load(string path)
    {
        if (!File.Exists(path)) return new Menu { Currency = "EUR", Sizes = [] };
        return JsonSerializer.Deserialize<Menu>(File.ReadAllText(path), Json) ?? new Menu();
    }

    /// <summary>The name shape a size (and a node) has: best-peer's NAME_SHAPE (<c>\z</c>, since <c>$</c> also matches before a final newline).</summary>
    public static readonly System.Text.RegularExpressions.Regex NameShape = new(@"^[a-z0-9][a-z0-9-]{0,63}\z", System.Text.RegularExpressions.RegexOptions.Compiled);
}
