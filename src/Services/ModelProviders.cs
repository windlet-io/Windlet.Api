using Contracts.Model;
using Contracts.Model.Accounting;

namespace Services;

/// <summary>
/// The model providers an account may bring its own key for (2026-09-13): the catalogue the account page draws its cards from.
/// Vague on purpose about what each is used for — the studio's components are the platform's business, a person only needs to
/// know that work billed to that provider goes on their key once it is set. The key itself: encrypted on the account by
/// Synion.Accounting, copied onto the model commands at the edge (<see cref="CompositionEnricher"/>), NEVER served here.
/// </summary>
public static class ModelProviders
{
    /// <summary>The providers in force (2026-10-06): the features document's ModelProviders, so a provider is one entry there.</summary>
    public static IReadOnlyList<ModelProviderEntry> Of(AppSettings? settings) => FeatureCatalogue.ProvidersOf(settings);

    /// <summary>
    /// The credential's STATE as the page and an agent read it: from the last KEY-level answer the
    /// provider gave the account's own key, folded onto the account by the Synchroniser. unconfigured = no key; unknown = a key
    /// never used yet; ok = its last call succeeded; invalid | revoked | quota | unreadable = what the last refusal said.
    /// </summary>
    public static string StateOf(ModelProviderKeyDto? key)
    {
        if (key is null) return "unconfigured";
        // The LAST answer decides: the projection clears a failure on the next success, but a document is read as it is — a success dated after the failure is the later word.
        if (key.LastFailure is not null && key.LastOkAt is { } ok && key.LastFailureAt is { } failed && ok > failed) return "ok";
        return key.LastFailure switch
        {
            null => key.LastOkAt is null ? "unknown" : "ok",
            "PROVIDER_KEY_INVALID" or "PROVIDER_KEY_MISSING" => "invalid",
            "PROVIDER_KEY_REVOKED" => "revoked",
            "PROVIDER_QUOTA_EXCEEDED" => "quota",
            "PROVIDER_KEY_UNREADABLE" => "unreadable",
            _ => "invalid"
        };
    }

    public static bool Offers(AppSettings? settings, string? id) => id is not null && Of(settings).Any(p => string.Equals(p.Id, id, StringComparison.Ordinal));

    private static DateTime? Later(DateTime? a, DateTime? b) => a is null ? b : b is null ? a : a > b ? a : b;

    /// <summary>The providers as the account page (and an agent, through get-tenant-profile) read them: configured or not, the key's hint, never the ciphertext.</summary>
    public static object ToWire(UserProfile p, AppSettings? settings) => Of(settings).Select(provider =>
    {
        var key = p.ModelProviderKeys.GetValueOrDefault(provider.Id);
        var state = StateOf(key);
        return new
        {
            id = provider.Id,
            name = provider.Name,
            use = provider.Use,
            platformKey = provider.PlatformKey,
            configured = key is not null,
            keyHint = key?.Hint,
            setAt = key?.SetAt,
            state,
            lastCheckedAt = key is null ? null : Later(key.LastFailureAt, key.LastOkAt),
            note = key is not null
                ? state switch
                {
                    "ok" or "unknown" => $"The account's own {provider.Name} key (ending in {key.Hint}) is used; that work is billed to it. Only the person can change it, on the account page.",
                    "quota" => $"The account's own {provider.Name} key (ending in {key.Hint}) is set, but {provider.Name} reports its quota used up: work with it fails until the plan renews or a person sets another key.",
                    "revoked" => $"The account's own {provider.Name} key (ending in {key.Hint}) was disabled by {provider.Name}: a person sets a new one on the account page.",
                    "unreadable" => $"The account's own {provider.Name} key (ending in {key.Hint}) cannot be read by the studio: a person sets it again on the account page.",
                    _ => $"The account's own {provider.Name} key (ending in {key.Hint}) was refused by {provider.Name} the last time it was used: a person sets it again on the account page."
                }
                : provider.PlatformKey
                    ? $"No key of the account's own: the platform's {provider.Name} key is used. Only the person can set one, on the account page."
                    : $"No {provider.Name} key: the studio has none of its own for this provider, so nothing is billed there until a person connects the organisation's key on the account page."
        };
    }).ToArray();
}
