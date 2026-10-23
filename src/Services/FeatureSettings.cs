using System.Globalization;
using System.Text.Json.Nodes;
using Contracts.Model;
using Contracts.Model.Accounting;

namespace Services;

/// <summary>
/// The account's settings per feature (2026-10-04): which settings exist, their defaults and their bounds, read from the
/// studio's features document (features.json, 2026-10-06: <see cref="FeatureCatalogue"/>), never a list of this class's own.
/// Synion.Accounting keeps the account's values and checks only their shape; this edge is where a feature, a setting and a
/// value are checked against the document (set-feature-setting, clear-feature-setting), where the value in force is read
/// (design-storyboard), and what get-tenant-profile's featureSettings block shows. A setting the account never set is at its
/// default. Adding a setting is an entry in the document and the check that reads it; the account page and an agent learn it
/// from get-tenant-profile.
/// </summary>
public static class FeatureSettings
{
    public const string Storyboards = "storyboards";
    public const string MaxPanels = "maxPanels";
    public const string BoardsPerDay = "boardsPerDay";
    /// <summary>A production's film (2026-10-08, Synion.Docs#60) and its two bounds.</summary>
    public const string Films = "films";
    public const string FilmsPerDay = "filmsPerDay";
    public const string SecondsPerFilm = "secondsPerFilm";
    /// <summary>The files a person or an agent brings (2026-10-16, Sudio.Docs#118): how many at once, and how large each may be.</summary>
    public const string Uploads = "uploads";
    public const string FilesAtOnce = "filesAtOnce";
    public const string MaxFileMb = "maxFileMb";
    /// <summary>A feature's model choice (2026-10-06, Synion.Docs#1): its value is one of the feature's models; a feature with one model has none.</summary>
    public const string ModelSetting = "model";

    /// <summary>The features with a setting the account can change, in the document's order: a limit, or a choice of model.</summary>
    public static IReadOnlyList<FeatureEntry> Settable(AppSettings? settings) => FeatureCatalogue.Of(settings).Where(f => f.Settings.Count > 0 || f.HasModelChoice).ToList();

    /// <summary>The features that have limits (a whole number within bounds), in the document's order: the Settings tab and featureSettings.</summary>
    public static IReadOnlyList<FeatureEntry> All(AppSettings? settings) => FeatureCatalogue.Of(settings).Where(f => f.Settings.Count > 0).ToList();

    public static FeatureEntry? Find(AppSettings? settings, string? feature) =>
        All(settings).FirstOrDefault(f => string.Equals(f.Id, feature?.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>A feature's setting by name, whatever its case.</summary>
    public static FeatureSettingEntry? SettingNamed(this FeatureEntry feature, string? name) =>
        feature.Settings.FirstOrDefault(s => string.Equals(s.Name, name?.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The value in force: the account's own when it reads as a whole number (one outside today's bounds counts as the nearer
    /// bound, so a ceiling lowered later is still the ceiling), else the setting's default.
    /// </summary>
    public static int ValueOf(AppSettings? settings, UserProfile? profile, string feature, string name)
    {
        var setting = Find(settings, feature)?.SettingNamed(name) ?? throw new ArgumentException($"No setting '{feature}.{name}' in the features document.");
        var stored = profile?.FeatureSettings.GetValueOrDefault(feature)?.GetValueOrDefault(setting.Name);
        return int.TryParse(stored?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? Math.Clamp(value, setting.Minimum, setting.Maximum)
            : setting.Default;
    }

    /// <summary>What a feature is called in a refusal: its settings with their bounds and defaults, and its model choice.</summary>
    private static string Words(FeatureEntry feature) =>
        string.Join(", ", feature.Settings.Select(s => $"{s.Name} ({s.Minimum}-{s.Maximum}, default {s.Default})")
            .Concat(feature.HasModelChoice ? [$"{ModelSetting} (one of {string.Join(", ", feature.Ranked.Select(m => m.Id))}; the first is the platform's)"] : []));

    /// <summary>
    /// set-feature-setting / clear-feature-setting at the edge: the feature and the setting must be in the catalogue and, when
    /// setting, the value a whole number within the setting's bounds — refused by name, never clamped. On success the payload
    /// carries the catalogue's own spelling of both and, when setting, the value as canonical integer text (what the account
    /// stores: "36"). Returns the refusal, or null.
    /// </summary>
    public static string? Check(AppSettings? settings, JsonObject data, bool clearing)
    {
        var featureText = data["Feature"] is JsonValue fv && fv.TryGetValue<string>(out var f) ? f : null;
        var nameText = data["Name"] is JsonValue nv && nv.TryGetValue<string>(out var n) ? n : null;
        var feature = Settable(settings).FirstOrDefault(x => string.Equals(x.Id, featureText?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (feature is null)
            return $"Feature '{featureText?.Trim()}' is not one the account has settings for. The features: {string.Join(", ", Settable(settings).Select(x => x.Id))} (get-tenant-profile featureSettings lists each limit with its default and bounds, and integrations.features each feature's models).";
        // A choice of model (2026-10-06): one of the feature's models, in the document's spelling. Whether the account may run it
        // (any but the first needs its own usable key) is the edge's next check, which reads the account.
        if (string.Equals(nameText?.Trim(), ModelSetting, StringComparison.OrdinalIgnoreCase) && (feature.HasModelChoice || clearing))
        {
            data["Feature"] = feature.Id;
            data["Name"] = ModelSetting;
            if (clearing) return null;
            var asked = data["Value"] is JsonValue mv && mv.TryGetValue<string>(out var m) ? m.Trim() : null;
            var model = feature.Models.FirstOrDefault(x => string.Equals(x.Id, asked, StringComparison.OrdinalIgnoreCase));
            if (model is null)
                return $"{feature.Id} runs on one of its models: {string.Join(", ", feature.Ranked.Select(x => x.Id))} (the first is the platform's). '{asked}' is not one of them.";
            data["Value"] = model.Id;
            return null;
        }
        var setting = feature.SettingNamed(nameText);
        if (setting is null)
            return $"{feature.Id} has no setting '{nameText?.Trim()}'. Its settings: {Words(feature)}.";
        data["Feature"] = feature.Id;
        data["Name"] = setting.Name;
        if (clearing) return null;

        var value = WholeNumber(data["Value"]);
        if (value is null)
            return $"Value must be a whole number: {feature.Id} {setting.Name} is between {setting.Minimum} and {setting.Maximum} (default {setting.Default}).";
        if (value < setting.Minimum || value > setting.Maximum)
            return $"{feature.Id} {setting.Name} is between {setting.Minimum} and {setting.Maximum} (default {setting.Default}): {value} is outside it, and nothing is clamped. Send a value within the bounds, or clear-feature-setting to go back to the default.";
        data["Value"] = value.Value.ToString(CultureInfo.InvariantCulture);
        return null;
    }

    /// <summary>
    /// A whole number sent as a JSON number (36, or 36.0) or as its digits ("36"); null for anything else. Each numeric kind is
    /// asked for in turn: a node parsed from the wire answers any of them, one built in memory only its own.
    /// </summary>
    private static long? WholeNumber(JsonNode? node)
    {
        if (node is not JsonValue v) return null;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<long>(out var l)) return l;
        if (v.TryGetValue<double>(out var d)) return d == Math.Floor(d) && d is >= long.MinValue and <= long.MaxValue ? (long)d : null;
        if (v.TryGetValue<string>(out var s))
            return long.TryParse(s.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
        return null;
    }

    /// <summary>The features as the account page and an agent read them (get-tenant-profile featureSettings): every setting with the value in force, its default and its bounds.</summary>
    public static object[] ToWire(AppSettings? settings, UserProfile? profile) => All(settings).Select(feature => (object)new
    {
        feature = feature.Id,
        settings = feature.Settings.Select(s => new
        {
            name = s.Name,
            label = s.Label,
            value = ValueOf(settings, profile, feature.Id, s.Name),
            @default = s.Default,
            minimum = s.Minimum,
            maximum = s.Maximum,
            description = s.Description
        }).ToArray()
    }).ToArray();
}
