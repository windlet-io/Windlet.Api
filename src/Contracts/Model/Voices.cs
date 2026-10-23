namespace Contracts.Model;

/// <summary>
/// One of the studio's voices as the catalogue document describes it: Synion's own name and the sentence an agent
/// chooses by. The per-provider mapping lives in the same document but is the Generator's business — the edge only
/// publishes what an agent picks from, and never learns a provider's voice names.
/// </summary>
public class VoiceEntry
{
    public string Id { get; set; } = string.Empty;
    public string Use { get; set; } = string.Empty;
}

/// <summary>
/// The studio's voices as the edge publishes them. ONE document (voices.json — in production a single ConfigMap
/// shared with Synion.Generator) is the source: it fills the narrate-script schema's enum, the sentence that names
/// them, the refusal when an agent asks for one the studio does not have, and the recipe's own line. Nothing here
/// restates a vocabulary — the edge cannot disagree with the component that speaks.
/// </summary>
public static class Voices
{
    /// <summary>The four the studio has always had: what stands if the document is missing, so a misconfigured deploy narrates as it did yesterday.</summary>
    public static readonly VoiceEntry[] Floor =
    [
        new() { Id = "neutral", Use = "the default: even and unhurried" },
        new() { Id = "warm", Use = "onboarding and support" },
        new() { Id = "bright", Use = "social and demos" },
        new() { Id = "deep", Use = "release notes" }
    ];

    public const string Default = "neutral";

    public static IReadOnlyList<VoiceEntry> Of(IEnumerable<VoiceEntry>? configured)
    {
        var usable = (configured ?? []).Where(v => !string.IsNullOrWhiteSpace(v.Id))
            .Select(v => new VoiceEntry { Id = v.Id.Trim().ToLowerInvariant(), Use = v.Use.Trim() }).ToList();
        return usable.Count > 0 ? usable : Floor;
    }

    public static IReadOnlyList<string> Ids(IEnumerable<VoiceEntry>? configured) => Of(configured).Select(v => v.Id).ToList();

    public static bool Offers(IEnumerable<VoiceEntry>? configured, string? voice) =>
        !string.IsNullOrWhiteSpace(voice) && Ids(configured).Contains(voice.Trim().ToLowerInvariant());

    /// <summary>"neutral — the default…; warm — onboarding and support; …": what an agent reads to choose one.</summary>
    public static string Described(IEnumerable<VoiceEntry>? configured) =>
        string.Join("; ", Of(configured).Select(v => string.IsNullOrWhiteSpace(v.Use) ? v.Id : $"{v.Id} — {v.Use}"));

    /// <summary>The refusal an agent gets for a voice the studio does not have — a sentence, not a schema dump.</summary>
    public static string Unknown(IEnumerable<VoiceEntry>? configured, string asked) =>
        $"'{asked}' is not one of the studio's voices. Choose one of: {Described(configured)}.";
}
