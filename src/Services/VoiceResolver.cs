using Contracts.Model;
using Contracts.Model.Accounting;   // Voices, AppSettings live in Contracts.Model
using Contracts.Model.Composing;
using Contracts.Model.Writing;

namespace Services;

/// <summary>One scene's voice as the hierarchy resolved it: where it came from, and either a Synion voice name or a profile (by key; the profile itself when the account keeps it).</summary>
public sealed record ResolvedVoice(string Level, string? Voice, string? ProfileKey, VoiceProfileDto? Profile)
{
    public bool IsProfile => ProfileKey is not null;
    public string Provider => Profile?.Provider ?? "openai";
    public static readonly ResolvedVoice Studio = new("studio", "neutral", null, null);
}

/// <summary>
/// THE VOICE HIERARCHY (owner, 2026-09-22): a take speaks each scene with the finest grain that says so — the SCENE's own voice (on the
/// script), else the TAKE's (narrate-script Profile/Voice), else the PRODUCTION's (choose-voice), else the ACCOUNT's default
/// (set-default-voice), else the studio's own voice. Resolved here, at the edge, once per scene, and stamped on the take: the Generator
/// knows nothing of levels, only of the voice each scene speaks with; the plan an agent reads is the same resolution.
/// </summary>
public static class VoiceResolver
{
    public static ResolvedVoice Resolve(SceneDto scene, string? takeProfile, string? takeVoice, ProductionDto? production, UserProfile? account)
    {
        var level = Pick("scene", scene.Profile, scene.Voice) ?? Pick("take", takeProfile, takeVoice) ?? Pick("production", production?.VoiceProfile, production?.Voice) ?? Pick("account", account?.DefaultVoiceProfile, account?.DefaultVoice) ?? ResolvedVoice.Studio;
        return level.ProfileKey is null ? level : level with { Profile = account?.VoiceProfiles.GetValueOrDefault(level.ProfileKey) };
    }

    private static ResolvedVoice? Pick(string level, string? profile, string? voice) =>
        !string.IsNullOrWhiteSpace(profile) ? new ResolvedVoice(level, null, profile.Trim().ToLowerInvariant(), null)
        : !string.IsNullOrWhiteSpace(voice) ? new ResolvedVoice(level, voice.Trim().ToLowerInvariant(), null, null)
        : null;

    /// <summary>Why this scene cannot speak as resolved, naming the LEVEL the decision came from — or null when it can.</summary>
    public static string? Refusal(int sceneIndex, ResolvedVoice r, UserProfile? account, AppSettings? settings) => Refuse(sceneIndex, r, account, settings)?.Message;

    /// <summary>The same refusal with the code a query answers: PROFILE_NOT_FOUND, PROFILE_DRAFT, PROVIDER_UNKNOWN, PROVIDER_KEY_MISSING, INVALID_PARAMETER.</summary>
    /// <param name="allowDraft">
    /// A profile the person has NOT approved yet may still be spoken (2026-09-22): only preview-voice passes true, because hearing
    /// a draft is exactly how a person decides to approve it. A take never does — that is what approval is for.
    /// </param>
    public static (string Code, string Message)? Refuse(int sceneIndex, ResolvedVoice r, UserProfile? account, AppSettings? settings, bool allowDraft = false)
    {
        var at = r.Level switch { "scene" => $"scene {sceneIndex}'s own voice", "take" => "this take's Profile/Voice", "production" => "the production's choose-voice", "account" => "the account's set-default-voice", _ => "the studio's voice" };
        if (r.IsProfile)
        {
            if (r.Profile is null) return ("PROFILE_NOT_FOUND", $"{Cap(at)} names voice profile '{r.ProfileKey}', which this account does not keep: list-voice-profiles shows the organisation's voices; set-voice-profile proposes one.");
            if (!r.Profile.IsApproved && !allowDraft) return ("PROFILE_DRAFT", $"{Cap(at)} names voice profile '{r.ProfileKey}', which is a draft: send approve-voice-profile once the person has said the voice is right, then narrate. To HEAR it first, preview-voice takes a draft.");
            var provider = SpeechProviders.Find(r.Profile.Provider);
            if (provider is null) return ("PROVIDER_UNKNOWN", $"{Cap(at)} names voice profile '{r.ProfileKey}' on provider '{r.Profile.Provider}', which this studio no longer speaks through ({SpeechProviders.Names}).");
            if (provider.KeyRequired && !(account?.ModelProviderKeys.ContainsKey(provider.Id) ?? false))
                return ("PROVIDER_KEY_MISSING", $"{Cap(at)} names voice profile '{r.ProfileKey}', which speaks through {provider.Name}, and the account has no {provider.Name} key: connect one (set-model-provider-key — the person saves it in a one-line workspace file, you send it; or the account page). Nothing is billed until then.");
            return null;
        }
        return Voices.Offers(settings?.Voices, r.Voice) ? null : ("INVALID_PARAMETER", $"{Cap(at)} names '{r.Voice}', which is not one of the studio's voices: {Voices.Unknown(settings?.Voices, r.Voice!)}");
    }

    private static string Cap(string s) => char.ToUpperInvariant(s[0]) + s[1..];
}
