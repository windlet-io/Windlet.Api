using System.Collections.Concurrent;
using Contracts;
using Contracts.Model;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Services.Assistant;

/// <summary>The model one turn of the director runs on: the client, the model, whose key pays, and a sentence for the person when it fell back.</summary>
public sealed record AssistantModel(IChatClient Client, string Model, bool OwnKey, string? Notice);

/// <summary>Resolves, for every turn, the model the director runs on for the account (2026-10-06, Synion.Docs#1).</summary>
public interface IAssistantModels
{
    /// <summary>Null when the director has no model at all (no platform key): the panel says it is off.</summary>
    Task<AssistantModel?> ForAsync(string tenantId, CancellationToken ct);
}

/// <summary>
/// The director on the account's own OpenAI key when it has one (2026-10-06, Synion.Docs#1: one key per provider serves every
/// feature of it, the director included), with the model the account chose for it, else the platform's key and the director
/// feature's first model. An own key the provider refused, or that this host cannot read, runs the platform's first model on the
/// platform's key, and the person is told in a sentence: a conversation cannot fail as a fact the way a script can. The key is
/// decrypted for the turn (<see cref="ProviderKeyCipher"/>) and lives only in the client made for that turn: never kept, never
/// logged, so a rotated key is gone with its turn (Copilot's review of #51). Only the platform's clients are kept, one per model.
/// The provider's client is the host's to make (<paramref name="factory"/>: key, model): the one provider file stays in the Api host.
/// </summary>
public sealed class AssistantModels(AppSettings settings, IDataReader reader, ILogger<AssistantModels> logger, Func<string, string, IChatClient> factory) : IAssistantModels
{
    private readonly Func<string, string, IChatClient> _factory = factory;
    /// <summary>The platform's clients, by model: as many as the director's list names.</summary>
    private readonly ConcurrentDictionary<string, IChatClient> _platform = new(StringComparer.Ordinal);

    public async Task<AssistantModel?> ForAsync(string tenantId, CancellationToken ct)
    {
        var feature = FeatureCatalogue.Find(settings, FeatureModels.Director);
        var first = feature?.DefaultModel ?? settings.Assistant.Model;
        if (feature is null) return Platform(first, null);
        var (ok, profile) = await reader.TryGetUserProfileAsync(tenantId);
        if (!ok) return Platform(first, null);
        var own = FeatureModels.OwnKey(feature, profile);
        if (own is null) return Platform(first, null);
        if (!FeatureModels.Usable(own))
            return Platform(first, $"Your OpenAI key (ending in {own.Hint}) needs attention ({ModelProviders.StateOf(own)}), so I am answering on the platform's key with {first}{AlsoOnIt(feature)}. You can set it again on your Account page, under Integrations.");
        var key = ProviderKeyCipher.TryDecrypt(settings.Assistant.EncryptionKey, own.Ciphertext);
        if (key is null)
        {
            logger.LogError("The director could not read the account's own OpenAI key for tenant {TenantId}: answering on the platform's key", tenantId);
            return Platform(first, $"I could not read your OpenAI key, so I am answering on the platform's key with {first}. Setting it again on your Account page, under Integrations, fixes it.");
        }
        var model = FeatureModels.Effective(feature, profile).Model ?? first;
        logger.LogInformation("The director runs on {Model} with the account's own key for tenant {TenantId}", model, tenantId);
        return new AssistantModel(_factory(key, model), model, true, null);
    }

    /// <summary>
    /// The other features on the same provider that fall back with the director (2026-10-07, decision 7 of Synion.Docs#1), named as the
    /// features document names them: ", and script writing, look design, voice and transcripts run on it too, each on its first model".
    /// </summary>
    private string AlsoOnIt(FeatureEntry director)
    {
        var names = FeatureCatalogue.Of(settings)
            .Where(f => f.Id != director.Id && f.Key == FeatureKeys.OwnOrPlatform && string.Equals(f.Provider, director.Provider, StringComparison.Ordinal))
            .Select(f => f.Name.ToLowerInvariant()).ToList();
        if (names.Count == 0) return "";
        var list = names.Count == 1 ? names[0] : string.Join(", ", names.Take(names.Count - 1)) + " and " + names[^1];
        return $", and {list} {(names.Count == 1 ? "runs" : "run")} on it too, {(names.Count == 1 ? "on its" : "each on its")} first model";
    }

    private AssistantModel? Platform(string model, string? notice) =>
        string.IsNullOrWhiteSpace(settings.Assistant.OpenAiApiKey) || string.IsNullOrWhiteSpace(model) ? null
        : new AssistantModel(_platform.GetOrAdd(model, m => _factory(settings.Assistant.OpenAiApiKey, m)), model, false, notice);
}
