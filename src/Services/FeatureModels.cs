using Contracts.Model;
using Contracts.Model.Accounting;

namespace Services;

/// <summary>
/// Which model each feature runs on for an account, and which key pays for it (2026-10-06, Synion.Docs#1), from the features
/// document (<see cref="FeatureCatalogue"/>) and the account. ONE KEY PER PROVIDER serves every feature of that provider; a feature
/// never has a key of its own. The rules, the owner's of 2026-10-01:
/// - without the account's own key for the provider, a feature runs on the platform's key and its FIRST model (the platform's),
///   with nothing to choose;
/// - with it, any of the feature's models may be chosen (the feature's "model" setting) and runs on that key, billed to it; the
///   default is still the first;
/// - an own key the provider refused (invalid, revoked, quota) or the studio cannot read runs the first model: a choice never
///   stands on a key that does not work. A feature that can run on either key then runs on the platform's (decision 7, the owner
///   2026-10-07): the edge leaves that key off its commands, and the account page and the director say so. A feature that runs
///   only on the account's own key keeps it, and fails by name.
/// The edge stamps the effective model on the commands of a feature whose component takes it (writing, design, voice,
/// transcripts); the director resolves it every turn; get-tenant-profile serves it per feature, with every option and why one is
/// not available.
/// </summary>
public static class FeatureModels
{
    public const string Director = "director";
    public const string Writing = "writing";
    public const string Design = "design";
    public const string Voice = "voice";
    public const string Transcription = "transcription";

    /// <summary>The states of an own key that make it no key to run a chosen model on.</summary>
    private static readonly HashSet<string> Failing = new(StringComparer.Ordinal) { "invalid", "revoked", "quota", "unreadable" };

    /// <summary>The account's choice for the feature when it is one of the feature's models (in the document's spelling); else null.</summary>
    public static string? Choice(FeatureEntry feature, UserProfile? profile)
    {
        var stored = profile?.FeatureSettings.GetValueOrDefault(feature.Id)?.GetValueOrDefault(FeatureSettings.ModelSetting)?.Trim();
        return stored is null ? null : feature.Models.FirstOrDefault(m => string.Equals(m.Id, stored, StringComparison.OrdinalIgnoreCase))?.Id;
    }

    /// <summary>The entry of the account's choice, when it is one of the feature's models; else null.</summary>
    public static FeatureModelEntry? Chosen(FeatureEntry feature, UserProfile? profile) =>
        Choice(feature, profile) is { } id ? feature.Models.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.Ordinal)) : null;

    /// <summary>The provider the feature runs on for this account now (2026-10-06, Synion.Docs#41 slice 2): the chosen model's own when the platform runs it, else the feature's.</summary>
    public static string EffectiveProvider(FeatureEntry feature, UserProfile? profile) =>
        Chosen(feature, profile) is { RunsOnPlatform: true, Provider: { Length: > 0 } provider } ? provider : feature.Provider;

    /// <summary>The account's own key for the feature's provider, when the feature runs on own keys at all; null otherwise.</summary>
    public static ModelProviderKeyDto? OwnKey(FeatureEntry feature, UserProfile? profile) =>
        feature.Key == FeatureKeys.Platform ? null : profile?.ModelProviderKeys.GetValueOrDefault(feature.Provider) is { Ciphertext.Length: > 0 } key ? key : null;

    /// <summary>An own key a chosen model can run on: set, and not refused or unreadable the last time it was used.</summary>
    public static bool Usable(ModelProviderKeyDto? key) => key is not null && !Failing.Contains(ModelProviders.StateOf(key));

    /// <summary>
    /// The model the feature runs on for this account now, and which key: "own" (the account's), "platform", or "missing" (it needs
    /// the account's own key and there is none). The choice counts only on a usable own key; everything else runs the first model.
    /// </summary>
    public static (string? Model, string Key) Effective(FeatureEntry feature, UserProfile? profile)
    {
        // A model the platform runs itself: the account's choice stands on no key at all.
        if (Chosen(feature, profile) is { RunsOnPlatform: true } studio) return (studio.Id, FeatureKeys.Platform);
        var own = OwnKey(feature, profile);
        var usable = Usable(own);
        var model = usable ? Choice(feature, profile) ?? feature.DefaultModel : feature.DefaultModel;
        var key = own is null ? (feature.Key == FeatureKeys.Own ? "missing" : "platform") : usable || !FallsBack(feature) ? "own" : "platform";
        return (model, key);
    }

    /// <summary>
    /// Whether an own key that cannot be used puts the feature on the platform's key: every feature that runs on either does, on its
    /// first model (decision 7 of Synion.Docs#1; the owner, 2026-10-07: told on the account page and by the director). The edge then
    /// leaves that key off the feature's commands (CompositionEnricher.StampFeature). A feature that runs only on the account's own
    /// key has nothing to fall back to: it still fails by name.
    /// </summary>
    private static bool FallsBack(FeatureEntry feature) => feature.Key == FeatureKeys.OwnOrPlatform;

    /// <summary>The effective model of a feature by id, for the edge's stamp; null when the document has no such feature.</summary>
    public static string? EffectiveModel(AppSettings? settings, string featureId, UserProfile? profile) =>
        FeatureCatalogue.Find(settings, featureId) is { } feature ? Effective(feature, profile).Model : null;

    /// <summary>
    /// get-tenant-profile integrations.features: each feature with what it does, its commands, its provider, the model it runs on
    /// now and the key that pays for it, the account's choice, and EVERY model it lists with whether the account can choose it now
    /// and, when not, why. The same answer an agent and the account page read.
    /// </summary>
    public static object[] ToWire(UserProfile profile, AppSettings? settings) => FeatureCatalogue.Of(settings).Where(f => f.Models.Count > 0).Select(feature =>
    {
        var provider = ModelProviders.Of(settings).FirstOrDefault(p => p.Id == feature.Provider);
        var name = provider?.Name ?? feature.Provider;
        var own = OwnKey(feature, profile);
        var usable = Usable(own);
        var (model, key) = Effective(feature, profile);
        var chosen = Choice(feature, profile);
        return (object)new
        {
            id = feature.Id,
            name = feature.Name,
            use = feature.Use,
            commands = feature.Commands,
            provider = feature.Provider,
            providerName = name,
            model,
            chosenModel = chosen,
            models = feature.Ranked.Select((m, i) => new
            {
                id = m.Id,
                note = m.Note,
                provider = m.Provider ?? feature.Provider,
                isDefault = i == 0,
                available = i == 0 || usable || m.RunsOnPlatform,
                reason = i == 0 || usable || m.RunsOnPlatform ? null
                    : own is null ? $"Runs only on your own {name} key, billed to it: set it on the account page, under Integrations."
                    : $"Your {name} key needs attention ({ModelProviders.StateOf(own)}): fix it on the account page, under Integrations, to run this model."
            }).ToArray(),
            canChoose = feature.HasModelChoice,
            key,
            keyHint = own?.Hint,
            keyState = own is null ? null : ModelProviders.StateOf(own),
            ownKeyRequired = feature.Key == FeatureKeys.Own,
            note = key switch
            {
                "platform" when Chosen(feature, profile) is { RunsOnPlatform: true } studio => $"Runs on the studio's own {studio.Id}: no key of yours is used or billed.",
                "own" when usable => $"Runs on your {name} key (ending in {own!.Hint}), billed to it.",
                "own" => $"Your {name} key (ending in {own!.Hint}) needs attention ({ModelProviders.StateOf(own)}): set it again on the account page.",
                "platform" when own is not null => $"Your {name} key (ending in {own.Hint}) needs attention ({ModelProviders.StateOf(own)}), so it runs on the platform's {name} key with {model} until the person sets it again on the account page.",
                "missing" => $"Needs your own {name} key: the platform has none for it. Only the person sets it, on the account page under Integrations.",
                _ when feature.Key == FeatureKeys.Platform => $"Runs on the platform's {name} key.",
                _ when feature.HasModelChoice => $"Runs on the platform's {name} key with its first model; with the account's own {name} key set, it runs on that, and another of its models can be chosen.",
                _ => $"Runs on the platform's {name} key; with the account's own {name} key set, it runs on that, billed to it."
            }
        };
    }).ToArray();
}
