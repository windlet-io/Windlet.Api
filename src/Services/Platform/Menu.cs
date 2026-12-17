using System.Text.Json;
using System.Text.Json.Serialization;
using Windlet.Contracts.Model.Platform;

namespace Windlet.Services.Platform;

/// <summary>A compute API an order's card needs (or a device offers), at a version or newer: windlet-node's shape.</summary>
public sealed record Compute(string Api, string? Version = null);

/// <summary>
/// The floors an order is placed by (Windlet.Ui#10): an account's own card (<see cref="Placement.OwnCard"/>) by its name, or an order
/// queued before Windlet.Ui#234 by what it asked for. With <paramref name="DeviceNames"/>, only a device whose reported name is one of them serves
/// it, whatever its memory (Windlet.Ui#138). The menu lists none (Windlet.Ui#234); an order's price is 0, since every card is the account's own.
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
    IReadOnlyList<string>? DeviceNames = null);

/// <summary>
/// The platform's menu, read from <c>menu.json</c> beside the host: its currency, kept for the hidden cash, and the most disk an order may
/// ask for. It lists no size, offer or filter (Windlet.Ui#234): every card is the account's own, ordered by its model (get-menu's own_models).
/// </summary>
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

    /// <summary>
    /// The step the streams' feeder compares a node's free disk by (market.menu_step_bytes, Windlet.Ui#176): its default until the settings lay
    /// theirs on (<see cref="SetBy"/>), never menu.json's. 0 compares the exact figure. get-menu tells the exact figures whatever it is.
    /// </summary>
    [JsonIgnore]
    public long StepBytes { get; init; } = PlatformSettings.Find(PlatformSettings.MarketMenuStepBytes)!.Default;

    /// <summary>How many steps a figure holds, or the figure itself when the step is 0: what the streams' feeder compares a node's readings by.</summary>
    public long Steps(long bytes) => StepBytes > 0 ? bytes / StepBytes : bytes;

    /// <summary>
    /// The disk an order by an own card takes unless its DiskBytes names another (market.own_disk_bytes, Windlet.Ui#181): its default until the
    /// settings lay theirs on (<see cref="SetBy"/>).
    /// </summary>
    [JsonIgnore]
    public long OwnDiskBytes { get; init; } = PlatformSettings.Find(PlatformSettings.MarketOwnDiskBytes)!.Default;

    /// <summary>
    /// The host memory a job of an order by an own card holds of its node's job memory (market.own_job_memory_bytes, Windlet.Ui#185): its default
    /// until the settings lay theirs on (<see cref="SetBy"/>).
    /// </summary>
    [JsonIgnore]
    public long OwnJobMemoryBytes { get; init; } = PlatformSettings.Find(PlatformSettings.MarketOwnJobMemoryBytes)!.Default;

    /// <summary>The most disk an order may ask for (run-job's DiskBytes, Windlet.Ui#83).</summary>
    public long? MaxDiskBytes { get; init; }

    /// <summary>
    /// The menu as the platform's settings hold it: what an order by an own card takes (market.own_disk_bytes, market.own_job_memory_bytes)
    /// and the step the streams' feeder compares by; the currency and the most disk as menu.json holds them, which no setting moves.
    /// </summary>
    public Menu SetBy(IReadOnlyList<PlatformSetting> set) =>
        new()
        {
            Currency = Currency,
            StepBytes = PlatformSettings.Value(set, PlatformSettings.MarketMenuStepBytes),
            OwnDiskBytes = PlatformSettings.Value(set, PlatformSettings.MarketOwnDiskBytes),
            OwnJobMemoryBytes = PlatformSettings.Value(set, PlatformSettings.MarketOwnJobMemoryBytes),
            MaxDiskBytes = MaxDiskBytes
        };

    public static Menu Load(string path)
    {
        if (!File.Exists(path)) return new Menu();
        return JsonSerializer.Deserialize<Menu>(File.ReadAllText(path), Json) ?? new Menu();
    }

    /// <summary>The name shape a node (and a stack) has: windlet-node's NAME_SHAPE (<c>\z</c>, since <c>$</c> also matches before a final newline).</summary>
    public static readonly System.Text.RegularExpressions.Regex NameShape = new(@"^[a-z0-9][a-z0-9-]{0,63}\z", System.Text.RegularExpressions.RegexOptions.Compiled);
}
