using System.Text.Json;
using System.Text.Json.Serialization;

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

    public string Currency { get; init; } = "EUR";
    public List<Size> Sizes { get; init; } = [];

    public Size? Find(string? name) => name is null ? null : Sizes.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.Ordinal));

    public static Menu Load(string path)
    {
        if (!File.Exists(path)) return new Menu { Currency = "EUR", Sizes = [] };
        return JsonSerializer.Deserialize<Menu>(File.ReadAllText(path), Json) ?? new Menu();
    }

    /// <summary>The name shape a size (and a node) has: best-peer's NAME_SHAPE (<c>\z</c>, since <c>$</c> also matches before a final newline).</summary>
    public static readonly System.Text.RegularExpressions.Regex NameShape = new(@"^[a-z0-9][a-z0-9-]{0,63}\z", System.Text.RegularExpressions.RegexOptions.Compiled);
}
