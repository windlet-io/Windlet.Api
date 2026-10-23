namespace Contracts.Model;

/// <summary>
/// One feature of the studio, as features.json declares it (2026-10-06): ONE document for the whole platform, bound into
/// <see cref="AppSettings.Features"/> by both hosts, in production a single ConfigMap (synion-features). What a feature does in
/// the person's words, the commands it serves, the provider and model it runs on, the key that pays for it, and the account's
/// settings for it. An Id is what an account's settings are stored under, so it is kept for good.
/// </summary>
public sealed class FeatureEntry
{
    public string Id { get; set; } = string.Empty;
    /// <summary>The feature in the person's words: what the account page calls it.</summary>
    public string Name { get; set; } = string.Empty;
    /// <summary>What it does, in one sentence a person reads.</summary>
    public string Use { get; set; } = string.Empty;
    /// <summary>The BEST commands it serves (none for the director, which is the page's own assistant).</summary>
    public List<string> Commands { get; set; } = [];
    /// <summary>A model provider of the platform's catalogue (ModelProviders): its one key per account serves every feature of it.</summary>
    public string Provider { get; set; } = string.Empty;
    /// <summary>One piece of the feature's work, which its models are priced by: a turn, a script, a look, a minute, a panel.</summary>
    public string Unit { get; set; } = string.Empty;
    /// <summary>
    /// The provider's models this feature can run on, each with its measured price per <see cref="Unit"/>. Their order in the
    /// document decides nothing: <see cref="Ranked"/> puts them cheapest first. An account with its own usable key may choose
    /// any of them as the feature's "model" setting.
    /// </summary>
    public List<FeatureModelEntry> Models { get; set; } = [];
    /// <summary>
    /// The models cheapest first (2026-10-06, the owner: the platform's model is the CHEAPEST, computed from each model's measured
    /// price per piece of work, never picked by its place in a list). A model without a price comes after every priced one; equal
    /// prices keep the document's order. A model of ANOTHER provider (<see cref="FeatureModelEntry.Provider"/>) comes after every model
    /// of the feature's own: it is a choice the account makes, never the platform's default.
    /// </summary>
    public IReadOnlyList<FeatureModelEntry> Ranked => [.. Models.OrderBy(m => m.Provider is null ? 0 : 1).ThenBy(m => m.UsdPerUnit is null ? 1 : 0).ThenBy(m => m.UsdPerUnit ?? 0m)];
    /// <summary>The platform's model: the cheapest (<see cref="Ranked"/>), what runs without the account's own key and the default with it; null for a feature that lists none.</summary>
    public string? DefaultModel => Ranked.Count > 0 ? Ranked[0].Id : null;
    /// <summary>Whether the account can choose among more than one model.</summary>
    public bool HasModelChoice => Models.Count > 1;
    /// <summary><see cref="FeatureKeys"/>: platform, own-or-platform or own.</summary>
    public string Key { get; set; } = FeatureKeys.OwnOrPlatform;
    /// <summary>The account's settings for it, each with its default and bounds (set-feature-setting, clear-feature-setting).</summary>
    public List<FeatureSettingEntry> Settings { get; set; } = [];
}

/// <summary>One model a feature can run on: its id as the provider names it, a sentence a person chooses by, and its price.</summary>
public sealed class FeatureModelEntry
{
    public string Id { get; set; } = string.Empty;
    public string Note { get; set; } = string.Empty;
    /// <summary>
    /// The provider this model runs on when it is not the feature's (2026-10-06, Synion.Docs#41 slice 2). Null = the feature's provider.
    /// Such a model runs on the platform's key
    /// (<see cref="Key"/>), so an account may choose it with no key of its own; it is never the platform's default.
    /// </summary>
    public string? Provider { get; set; }
    /// <summary>Which key pays for THIS model when it differs from the feature's: <see cref="FeatureKeys.Platform"/> for a model the platform runs itself. Null = the feature's rule.</summary>
    public string? Key { get; set; }
    /// <summary>Whether the platform runs this model itself, whatever the account holds: choosable without a key, billed to nobody's.</summary>
    public bool RunsOnPlatform => string.Equals(Key, FeatureKeys.Platform, StringComparison.Ordinal);
    /// <summary>
    /// What one piece of the feature's work (its Unit) costs on this model, in US dollars, measured on a typical piece at the
    /// provider's list prices, reasoning tokens included. It ranks the models; a bill depends on the work's size. Required when the
    /// feature offers more than one model.
    /// </summary>
    public decimal? UsdPerUnit { get; set; }
}

/// <summary>
/// A model provider an account can bring its own key for (features.json ModelProviders, 2026-10-06: out of code, so a provider is
/// one entry of the document). One key per provider serves every feature of it. The component that calls a new provider still
/// needs its own provider file.
/// </summary>
public sealed class ModelProviderEntry
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    /// <summary>What it is used for, in the person's words (the account page's key card).</summary>
    public string Use { get; set; } = string.Empty;
    /// <summary>Whether the platform has a key of its own for it: without one (ElevenLabs) the provider speaks only with the account's.</summary>
    public bool PlatformKey { get; set; }
}

/// <summary>One setting an account keeps for a feature: a whole number within bounds, the default until the account sets it.</summary>
public sealed class FeatureSettingEntry
{
    public string Name { get; set; } = string.Empty;
    /// <summary>The setting in the person's words (the account page's Settings tab).</summary>
    public string Label { get; set; } = string.Empty;
    public int Default { get; set; }
    public int Minimum { get; set; }
    public int Maximum { get; set; }
    /// <summary>What it bounds, and what refuses past it: the agent's words.</summary>
    public string Description { get; set; } = string.Empty;
}

/// <summary>Which key pays for a feature. One key per provider serves every feature of that provider (Synion.Docs#1, decision 4).</summary>
public static class FeatureKeys
{
    /// <summary>Always the platform's key, whatever the account holds.</summary>
    public const string Platform = "platform";
    /// <summary>The account's own key for the provider when it has one, else the platform's.</summary>
    public const string OwnOrPlatform = "own-or-platform";
    /// <summary>The account's own key or nothing: the platform has none for it.</summary>
    public const string Own = "own";
    public static readonly string[] All = [Platform, OwnOrPlatform, Own];
}
