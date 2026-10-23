using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Contracts.Model;
using Contracts.Model.Accounting;
using Contracts;

namespace Services;

/// <summary>
/// The IDENTITY of a piece of speech (2026-09-22): ONE function, computed here at the edge and stamped
/// on the take, so the plan an agent reads and the take the studio makes cannot disagree about what "the same audio" is. Two scenes
/// with the same hash — same provider, language, words, voice, model, format and knobs — are the same speech: the second is a copy,
/// never a purchase. The words are normalised so a re-wrapped sentence is the same speech and a changed word is not.
/// </summary>
public static partial class AudioIdentity
{
    /// <summary>What the studio asks a provider that answers PCM for, whatever the profile's own format says: the format is part of the identity because it is part of the bytes.</summary>
    public const string PcmFormat = "pcm_44100";
    /// <summary>The voice feature's first model (features.json), the one every Synion voice spoke with before an account could run another: identities made with it stay as they were.</summary>
    public const string DefaultSpeechModel = "gpt-4o-mini-tts";
    /// <summary>The platform's own voice line — provider, model and the WAV it answers — as one token. Since 2026-10-07 (Synion.Docs#1) the model is the one the edge stamps for the account's voice feature; this is the token of the first.</summary>
    public const string PlatformSpeech = "openai/" + DefaultSpeechModel + "/wav";

    [GeneratedRegex(@"\s+")] private static partial Regex Whitespace();

    /// <summary>NFC, trimmed, inner whitespace collapsed: the words as a voice would read them, not as a writer wrapped them.</summary>
    public static string NormaliseText(string? text) => Whitespace().Replace((text ?? string.Empty).Normalize(NormalizationForm.FormC).Trim(), " ");

    public static string Hash(string provider, string language, string text, string voiceId, string? modelId, string? format, IReadOnlyDictionary<string, string>? settings, string? direction = null)
    {
        var canonical = new SortedDictionary<string, object?>(StringComparer.Ordinal)
        {
            ["direction"] = direction ?? string.Empty,
            ["format"] = (format ?? string.Empty).ToLowerInvariant(),
            ["language"] = (language ?? "en").Trim().ToLowerInvariant(),
            ["model"] = modelId ?? string.Empty,
            ["provider"] = provider.Trim().ToLowerInvariant(),
            ["settings"] = new SortedDictionary<string, string>(settings?.ToDictionary(kv => kv.Key, kv => kv.Value) ?? new Dictionary<string, string>(), StringComparer.Ordinal),
            ["text"] = NormaliseText(text),
            ["voice"] = voiceId
        };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(canonical);
        return Convert.ToHexStringLower(SHA256.HashData(bytes));
    }

    /// <summary>An organisation's profile speaking these words: the provider answers PCM (ElevenLabs) or its own format, so the identity says which.</summary>
    public static string ForProfile(VoiceProfileDto p, string language, string text, string? speechModel = null) =>
        Hash(p.Provider, language, text, p.VoiceId, p.ModelId ?? OpenAiModelOf(p.Provider, speechModel), string.Equals(p.Provider, "elevenlabs", StringComparison.OrdinalIgnoreCase) ? PcmFormat : p.OutputFormat, p.Settings);

    /// <summary>
    /// The model an OpenAI profile that names none speaks with (2026-10-07, Synion.Docs#1): the voice feature's, written into the identity
    /// only when it is not the first, so the speech made before the account could choose stays the same speech. A profile that names
    /// its own model speaks with that (the owner's answer), and another provider's profile never takes the OpenAI feature's model.
    /// </summary>
    private static string? OpenAiModelOf(string provider, string? speechModel) =>
        string.Equals(provider, "openai", StringComparison.OrdinalIgnoreCase) && speechModel is { Length: > 0 } m && !string.Equals(m, DefaultSpeechModel, StringComparison.Ordinal) ? m : null;

    /// <summary>
    /// A Synion voice speaking these words: the platform's provider and model (<see cref="PlatformSpeech"/>), the Synion voice NAME — the edge
    /// never learns a provider's voice names, and the catalogue's mapping is configuration that changes with the platform token — and the
    /// direction (language + tone) the studio reads them with.
    /// </summary>
    public static string ForSynionVoice(string voice, string language, string? tone, string text, string? speechModel = null) =>
        Hash("openai", language, text, voice.Trim().ToLowerInvariant(), speechModel is { Length: > 0 } m ? $"openai/{m}/wav" : PlatformSpeech, "wav", null, direction: $"{(language ?? "en").Trim().ToLowerInvariant()}|{tone?.Trim().ToLowerInvariant() ?? string.Empty}");
}

/// <summary>One scene as a take will treat it: its words and identity, and the speech already made that it can copy (a HIT) or nothing (a MISS).</summary>
/// <param name="Caption">The words the render will DRAW for this scene when they differ from the words the voice READS (2026-09-22); null = the same words.</param>
public sealed record PlannedNarration(int Index, string Text, int Characters, string AudioHash, Contracts.Model.Composing.AssetDto? Reuse, ResolvedVoice Voice, string? Caption = null)
{
    public string CacheStatus => Reuse is null ? "miss" : "hit";
    /// <summary>Which project the copy comes from: another of this tenant's, when the same words were already spoken there (2026-09-22).</summary>
    public string? ReuseProjectId => Reuse?.ProjectId;
}

/// <summary>
/// The narration PLAN: the same computation for the plan-narration query an agent reads BEFORE spending
/// and for the narrate-script edge that stamps the take, so what was shown is what happens. Reuse is looked for across the whole
/// TENANT (2026-09-22): a hit is COPIED under the new scene's own key in its own project, so each project's retention sweeps only
/// its own bytes and one project's sweep can never silence another's take. It was project-only until the copy made that safe.
/// </summary>
public static class NarrationPlanner
{
    /// <param name="voiceOf">Each scene's voice as the hierarchy resolved it (VoiceResolver): the identity of the speech depends on who speaks it.</param>
    /// <param name="speechModel">The model the account runs the voice on (FeatureModels.Effective, 2026-10-07): part of the identity of what it speaks.</param>
    public static async Task<(bool Ok, List<PlannedNarration> Scenes)> PlanAsync(string tenantId, Contracts.Model.Writing.ScriptDto script, Func<Contracts.Model.Writing.SceneDto, ResolvedVoice> voiceOf, IDataReader reader, AppSettings? settings, string? speechModel = null)
    {
        var language = string.IsNullOrWhiteSpace(script.Language) ? "en" : script.Language;
        var worded = script.Scenes.Where(s => !string.IsNullOrWhiteSpace(s.Narration)).OrderBy(s => s.Index).ToList();
        var voices = worded.ToDictionary(s => s.Index, voiceOf);
        var hashes = worded.ToDictionary(s => s.Index, s => voices[s.Index] is { Profile: { } p } ? AudioIdentity.ForProfile(p, language, s.Narration, speechModel) : AudioIdentity.ForSynionVoice(voices[s.Index].Voice ?? "neutral", language, script.Tone, s.Narration, speechModel));
        var (ok, existing) = await reader.TryGetNarrationsByHashAsync(tenantId, hashes.Values.Distinct().ToList());
        if (!ok) return (false, []);
        // The newest READY copy of each identity, with bytes and a measured length: anything less is not a copy the Renderer can time.
        var byHash = existing
            .Where(a => !string.IsNullOrWhiteSpace(a.StorageKey) && a.Bytes > 0 && a.Narration is { DurationMs: > 0 } && (a.AudioHash ?? a.Narration.AudioHash) is not null)
            .GroupBy(a => a.AudioHash ?? a.Narration!.AudioHash!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(a => a.CreatedAt).First(), StringComparer.Ordinal);
        return (true, worded.Select(s => new PlannedNarration(s.Index, AudioIdentity.NormaliseText(s.Narration), s.Narration.Length, hashes[s.Index], byHash.GetValueOrDefault(hashes[s.Index]), voices[s.Index], s.Caption)).ToList());
    }
}
