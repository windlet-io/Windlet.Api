using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Windlet.Contracts.Model.Platform;

namespace Windlet.Services.Platform;

/// <summary>One platform setting the edge knows: what it governs, its unit, its default until an administrator sets it, and its bounds.</summary>
public sealed partial record PlatformSettingDefinition(string Name, string Label, string Unit, long Default, long Minimum, long Maximum, string Description)
{
    /// <summary>The value as text, the way Accounting records it, or the refusal naming Value and the bounds.</summary>
    public (string? Value, string? Refusal) Canonical(JsonNode? value)
    {
        var text = value switch
        {
            JsonValue v when v.GetValueKind() == JsonValueKind.Number => v.ToJsonString(),
            JsonValue v when v.TryGetValue<string>(out var s) => s.Trim(),
            _ => null
        };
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
public static class PlatformSettings
{
    private const long GiB = 1024L * 1024 * 1024;

    public const string RegistryQuotaBytes = "registry.quota_bytes";
    public const string StorageQuotaBytes = "storage.quota_bytes";
    public const string StorageUrlSeconds = "storage.url_seconds";
    public const string StorageOutputSeconds = "storage.output_seconds";
    public const string StorageInputSeconds = "storage.input_seconds";
    public const string StorageMaxOpenUploads = "storage.max_open_uploads";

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
            "How many uploads an account may have open (requested, not completed or aborted) at once; each reserves its declared bytes of the account's quota until it is completed, aborted or swept after 24 hours.")
    ];

    public static long Value(IReadOnlyList<PlatformSetting> set, string name) =>
        Find(name)!.ValueOf(set.FirstOrDefault(s => s.Name == name));

    public static PlatformSettingDefinition? Find(string? name) => All.FirstOrDefault(d => string.Equals(d.Name, name, StringComparison.Ordinal));

    public static string Show(PlatformSettingDefinition definition, long value) =>
        definition.Unit == "bytes" && value % GiB == 0 ? $"{value / GiB} GiB" : $"{value} {definition.Unit}";
}
