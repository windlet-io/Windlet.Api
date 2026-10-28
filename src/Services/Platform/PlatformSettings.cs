using System.Globalization;
using System.Text.Json.Nodes;
using Windlet.Contracts.Model.Platform;

namespace Windlet.Services.Platform;

/// <summary>One platform setting the edge knows: what it governs, its unit, its default until an administrator sets it, and its bounds.</summary>
public sealed record PlatformSettingDefinition(string Name, string Label, string Unit, long Default, long Minimum, long Maximum, string Description)
{
    /// <summary>The value as text, the way Accounting records it, or the refusal naming Value and the bounds.</summary>
    public (string? Value, string? Refusal) Canonical(JsonNode? value)
    {
        long? number = value switch
        {
            JsonValue v when v.TryGetValue<long>(out var l) => l,
            JsonValue v when v.TryGetValue<string>(out var s) && long.TryParse(s.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => null
        };
        if (number is null) return (null, $"Value must be a whole number of {Unit} for {Name}, as digits or a JSON integer.");
        if (number < Minimum || number > Maximum)
            return (null, $"Value must be between {Minimum} and {Maximum} {Unit} for {Name} ({PlatformSettings.Show(this, Minimum)} to {PlatformSettings.Show(this, Maximum)}).");
        return (number.Value.ToString(CultureInfo.InvariantCulture), null);
    }

    /// <summary>The value this setting holds: the one an administrator set, when it is one this catalogue takes, else the default.</summary>
    public long ValueOf(PlatformSetting? set) =>
        set is not null && long.TryParse(set.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var v) && v >= Minimum && v <= Maximum ? v : Default;
}

/// <summary>
/// The platform's settings (behavioralstate/spec#148): what the platform allows every account, set by an administrator on the
/// admin lane (<c>set-platform-setting</c>) and read there (<c>get-platform-settings</c>), in place of configuration. Each is a
/// fact on Windlet.Accounting's platform stream; this catalogue is what each one means, its bounds and the value it holds
/// until set. A new setting is one entry here.
/// </summary>
public static class PlatformSettings
{
    private const long GiB = 1024L * 1024 * 1024;

    public const string RegistryQuotaBytes = "registry.quota_bytes";

    public static readonly IReadOnlyList<PlatformSettingDefinition> All =
    [
        new(RegistryQuotaBytes, "Registry quota per account", "bytes", 50 * GiB, GiB, 10 * 1024 * GiB,
            "What each account may keep in the platform's image registry, its images' layers counted once each; get-registry states it to the account. Not enforced yet: what an account keeps is not measured, so no push is refused for it.")
    ];

    public static PlatformSettingDefinition? Find(string? name) => All.FirstOrDefault(d => string.Equals(d.Name, name, StringComparison.Ordinal));

    public static string Show(PlatformSettingDefinition definition, long value) =>
        definition.Unit == "bytes" && value % GiB == 0 ? $"{value / GiB} GiB" : $"{value} {definition.Unit}";
}
