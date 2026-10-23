using System.Globalization;
using Contracts.Model.Accounting;

namespace Services;

/// <summary>
/// The speech providers the studio can speak through (2026-09-22; owner: provider-agnostic profiles) — the ONE
/// place that knows a provider's vocabulary: which knobs it takes and their bounds, whether the platform holds a key for it or the
/// account must connect its own. Accounting keeps a profile's knobs as the provider's own names and never reads them; the
/// Generator's adapter reads the ones it knows. Adding a provider (a self-hosted engine, say): an adapter in the Generator's router,
/// an entry here, and — if it takes a key — an entry in <see cref="ModelProviders"/>. Nothing else moves.
/// </summary>
public static class SpeechProviders
{
    public sealed record Knob(string Name, string Kind, double? Min = null, double? Max = null)
    {
        public string Bounds => Kind == "boolean" ? "true|false" : Kind == "string" ? "text" : $"{Min?.ToString(CultureInfo.InvariantCulture)}-{Max?.ToString(CultureInfo.InvariantCulture)}";
    }
    /// <param name="KeyRequired">The account must connect its own key (no platform key exists); a self-hosted engine takes none.</param>
    public sealed record Provider(string Id, string Name, bool KeyRequired, IReadOnlyList<Knob> Knobs, string Note);

    public static readonly IReadOnlyList<Provider> All =
    [
        new("elevenlabs", "ElevenLabs", KeyRequired: true,
            [new("stability", "number", 0, 1), new("similarity_boost", "number", 0, 1), new("style", "number", 0, 1), new("use_speaker_boost", "boolean"), new("speed", "number", 0.7, 1.2)],
            "The organisation's own ElevenLabs voices. Needs the account's ElevenLabs key (set-model-provider-key by a person); narration is billed to that account per character."),
        new("openai", "OpenAI", KeyRequired: false,
            [new("speed", "number", 0.25, 4.0)],
            "OpenAI's voices (alloy, nova, shimmer, onyx…) with a model such as gpt-4o-mini-tts. The platform's key serves unless the account connected its own.")
    ];

    public static Provider? Find(string? id) => id is null ? null : All.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));

    public static string Names => string.Join(", ", All.Select(p => p.Id));

    /// <summary>
    /// Why a profile cannot be kept as sent, in words, or null when every knob is one the provider takes and within its bounds.
    /// A knob is refused by name; nothing is dropped or clamped (the aggregate would refuse the whole profile in silence).
    /// </summary>
    public static string? Refusal(string? providerId, IReadOnlyDictionary<string, string>? settings)
    {
        var provider = Find(providerId);
        if (provider is null) return $"'{providerId}' is not a provider this studio speaks through ({Names}). list-voice-profiles says what each one takes.";
        foreach (var (name, raw) in settings ?? new Dictionary<string, string>())
        {
            var knob = provider.Knobs.FirstOrDefault(k => string.Equals(k.Name, name, StringComparison.Ordinal));
            if (knob is null) return $"{provider.Name} takes no setting '{name}': its knobs are {string.Join(", ", provider.Knobs.Select(k => $"{k.Name} ({k.Bounds})"))}.";
            switch (knob.Kind)
            {
                case "number":
                    if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) || double.IsNaN(v)) return $"{provider.Name}'s '{name}' is a number ({knob.Bounds}), not '{raw}'.";
                    if (v < knob.Min || v > knob.Max) return $"{provider.Name}'s '{name}' must be within {knob.Bounds}; {raw} is out of bounds and nothing is clamped.";
                    break;
                case "boolean":
                    if (!bool.TryParse(raw, out _)) return $"{provider.Name}'s '{name}' is true or false, not '{raw}'.";
                    break;
            }
        }
        return null;
    }

    /// <summary>The provider's knobs as ONE bounded token each — the shape the account keeps (a number as written, a boolean as true/false, a string as is).</summary>
    public static Dictionary<string, string>? Tokens(System.Text.Json.Nodes.JsonNode? settings, out string? refusal)
    {
        refusal = null;
        if (settings is null) return null;
        if (settings is not System.Text.Json.Nodes.JsonObject o) { refusal = "Settings must be an object of the provider's knobs by name."; return null; }
        var tokens = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (k, v) in o)
        {
            // A number as written (0.82, 2, 1e-3 — the provider reads the same text), a boolean as true/false, a string as is; an object or array is no knob.
            var token = v is System.Text.Json.Nodes.JsonValue jv ? jv.GetValueKind() switch
            {
                System.Text.Json.JsonValueKind.True => "true",
                System.Text.Json.JsonValueKind.False => "false",
                System.Text.Json.JsonValueKind.Number => jv.ToJsonString(),
                System.Text.Json.JsonValueKind.String => jv.GetValue<string>().Trim(),
                _ => null
            } : null;
            if (string.IsNullOrEmpty(token) || token.Length > 64) { refusal = $"Setting '{k}' must be a number, true/false or a short string."; return null; }
            tokens[k.Trim().ToLowerInvariant()] = token;
        }
        return tokens;
    }

    /// <summary>The catalogue as list-voice-profiles serves it: what the studio speaks through, what each takes, whether the account must connect a key, and whether it has.</summary>
    public static object ToWire(UserProfile? account) => All.Select(p => new
    {
        id = p.Id,
        name = p.Name,
        keyRequired = p.KeyRequired,
        keyConfigured = account?.ModelProviderKeys.ContainsKey(p.Id) ?? false,
        knobs = p.Knobs.Select(k => new { name = k.Name, kind = k.Kind, bounds = k.Bounds }).ToArray(),
        note = p.Note
    }).ToArray();
}
