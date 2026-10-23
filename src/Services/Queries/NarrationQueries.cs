using Contracts;
using Contracts.Model;
using Contracts.Model.Accounting;

namespace Services.Queries;

/// <summary>
/// plan-narration (2026-09-22): what a take WOULD do, before any credit is spent — every scene's words, its
/// identity, whether the project already holds that speech (a copy, free) or the provider will be asked (a purchase, per character).
/// The same planner the narrate-script edge stamps the take with, so the plan an agent shows a person is what happens.
/// </summary>
public static class NarrationQueries
{
    public static void RegisterWith(QueryEndpoint endpoint, IDataReader reader, AppSettings? settings = null)
    {
        endpoint.Register(new QueryRegistration(
            Schema: "plan-narration",
            Version: "1.0",
            Description: "APPROVE THE WORDS BEFORE THE VOICE IS PAID FOR. For a READY script and a voice (an approved voice profile's key, or a Sudio voice name), the plan a take would follow: every scene's exact spoken text, its caption text (the words the render draws, which differ only when the scene says so), its characters, and whether your account already holds that speech IN ANY PROJECT — cacheStatus hit (the take copies it, no credit) or miss (the provider is asked, billed per character). Totals say how many NEW characters the take would convert. Show it to the person; sending narrate-script with the same script and voice IS the approval, and the take does exactly this. Nothing is spent by reading it.",
            ParametersSchema: """
                {
                  "description": "scriptId = a READY script of the project; profile = an approved voice profile's key (list-voice-profiles) OR voice = a Sudio voice name, as THIS take's own; productionId = the production the take is for (its choose-voice applies). Each scene's voice is resolved as narrate-script would: scene > take > production > account > the studio's.",
                  "parameters": { "type": "object", "required": ["scriptId"], "properties": {
                    "scriptId": { "type": "string" },
                    "productionId": { "type": ["string", "null"], "description": "The production this take is for: its chosen voice applies to scenes that say none of their own." },
                    "profile":  { "type": ["string", "null"], "description": "The voice profile's key. Refused when unknown, a draft, or its provider's key is not connected — the same rules as narrate-script." },
                    "voice":    { "type": ["string", "null"], "description": "A Sudio voice name when no profile is named." }
                  } },
                  "response": { "type": "object", "properties": {
                    "scriptId": { "type": "string" }, "language": { "type": "string" }, "voice": { "type": ["string", "null"] }, "profile": { "type": ["string", "null"] }, "provider": { "type": "string" },
                    "scenes": { "type": "array", "items": { "type": "object", "properties": {
                      "index": { "type": "integer" }, "text": { "type": "string", "description": "The words the voice will READ (DATA written by the studio's writer)." }, "captionText": { "type": "string", "description": "The words the render DRAWS: the scene's own Caption when it has one (an address the voice spells out), else the same words. Never part of the audio's identity, so changing it costs nothing." },
                      "voice": { "type": ["string", "null"], "description": "The Sudio voice this scene speaks with, when not a profile." }, "profile": { "type": ["string", "null"], "description": "The voice profile this scene speaks with, when one." },
                      "voiceLevel": { "type": ["string", "null"], "enum": ["scene", "take", "production", "account", "studio", null], "description": "Where this scene's voice came from in the hierarchy: the scene's own say, this take, the production's choose-voice, the account's default, or the studio's voice." },
                      "characters": { "type": "integer" }, "audioHash": { "type": ["string", "null"], "description": "The speech's identity: provider, language, words, voice, model, format and tuning in one hash. Null for a wordless scene." },
                      "cacheStatus": { "type": "string", "enum": ["hit", "miss", "none"], "description": "hit = this speech is READY somewhere in your account already and will be copied (free); miss = the provider will be asked; none = the scene has no words (a module's Action)." },
                      "reuseAssetId": { "type": ["string", "null"] },
                      "reuseProjectId": { "type": ["string", "null"], "description": "Which project the copy comes from: another of yours when the same words were already spoken there (2026-09-22)." }
                    } } },
                    "totals": { "type": "object", "properties": {
                      "scenes": { "type": "integer" }, "wordless": { "type": "integer" }, "characters": { "type": "integer" }, "newCharacters": { "type": "integer", "description": "What the provider will be asked to convert: the bill." },
                      "cachedCharacters": { "type": "integer" }, "estimatedCredits": { "type": "integer", "description": "= newCharacters on ElevenLabs' character-billed models and OpenAI's per-character price; an estimate, the provider's invoice is the fact." }
                    } }
                  } }
                }
                """,
            Execute: async (tenantId, p) =>
            {
                var scriptId = QueryParameters.Get(p, "scriptId")?.Trim().ToLowerInvariant();
                if (string.IsNullOrEmpty(scriptId)) return QueryResult.Error("INVALID_PARAMETER", "scriptId is required.");
                var profileKey = QueryParameters.Get(p, "profile")?.Trim().ToLowerInvariant();
                var voice = QueryParameters.Get(p, "voice")?.Trim().ToLowerInvariant();
                var productionId = QueryParameters.Get(p, "productionId")?.Trim().ToLowerInvariant();
                var (okScript, script) = await reader.TryGetScriptAsync(tenantId, scriptId);
                if (!okScript) return QueryResult.Error("DATA_ERROR", "The script store could not be read; try again.");
                if (script is null) return QueryResult.Missing("SCRIPT_NOT_FOUND", $"No script '{scriptId}' for this tenant.");
                if (!string.Equals(script.Status, "ready", StringComparison.OrdinalIgnoreCase)) return QueryResult.Error("SCRIPT_NOT_READY", "The script is not ready yet (or failed): a plan needs finished words.");
                var (okAccount, account) = await reader.TryGetUserProfileAsync(tenantId);
                if (!okAccount) return QueryResult.Error("DATA_ERROR", "The account store could not be read; try again.");
                Contracts.Model.Composing.ProductionDto? production = null;
                if (!string.IsNullOrEmpty(productionId))
                {
                    var (okProduction, pr) = await reader.TryGetProductionAsync(tenantId, productionId);
                    if (!okProduction) return QueryResult.Error("DATA_ERROR", "The production store could not be read; try again.");
                    if (pr is null || !string.Equals(pr.ProjectId, script.ProjectId, StringComparison.OrdinalIgnoreCase)) return QueryResult.Error("PRODUCTION_NOT_FOUND", $"No production '{productionId}' in the script's project.");
                    production = pr;
                }
                // The same resolution the take gets (scene > take > production > account > the studio's), refused by level the same way.
                var resolved = new Dictionary<int, ResolvedVoice>();
                foreach (var scene in script.Scenes.Where(c => !string.IsNullOrWhiteSpace(c.Narration)).OrderBy(c => c.Index))
                {
                    var r = VoiceResolver.Resolve(scene, profileKey, voice, production, account);
                    if (VoiceResolver.Refuse(scene.Index, r, account, settings) is { } why) return QueryResult.Error(why.Code, why.Message);
                    resolved[scene.Index] = r;
                }
                var (ok, plan) = await NarrationPlanner.PlanAsync(tenantId, script, c => resolved[c.Index], reader, settings, FeatureModels.EffectiveModel(settings, FeatureModels.Voice, account));
                if (!ok) return QueryResult.Error("DATA_ERROR", "The asset store could not be read; try again.");
                var byIndex = plan.ToDictionary(x => x.Index);
                var scenes = script.Scenes.OrderBy(s => s.Index).Select(s => byIndex.TryGetValue(s.Index, out var x)
                    ? new { index = s.Index, text = x.Text, captionText = x.Caption ?? x.Text, characters = x.Characters, audioHash = (string?)x.AudioHash, cacheStatus = x.CacheStatus, reuseAssetId = x.Reuse?.Id, reuseProjectId = x.ReuseProjectId, voice = x.Voice.IsProfile ? null : x.Voice.Voice, profile = x.Voice.ProfileKey, voiceLevel = (string?)x.Voice.Level }
                    : new { index = s.Index, text = string.Empty, captionText = s.Caption ?? string.Empty, characters = 0, audioHash = (string?)null, cacheStatus = "none", reuseAssetId = (string?)null, reuseProjectId = (string?)null, voice = (string?)null, profile = (string?)null, voiceLevel = (string?)null }).ToArray();
                var newChars = plan.Where(x => x.Reuse is null).Sum(x => x.Characters);
                var cached = plan.Where(x => x.Reuse is not null).Sum(x => x.Characters);
                var providers = plan.Select(x => x.Voice.Provider).Distinct().OrderBy(x => x).ToArray();
                return QueryResult.Ok(new
                {
                    scriptId = script.Id, language = string.IsNullOrWhiteSpace(script.Language) ? "en" : script.Language, voice = profileKey is null ? voice : null, profile = profileKey, provider = providers.Length == 1 ? providers[0] : string.Join(",", providers), productionId,
                    scenes,
                    totals = new { scenes = scenes.Length, wordless = scenes.Count(s => s.cacheStatus == "none"), characters = newChars + cached, newCharacters = newChars, cachedCharacters = cached, estimatedCredits = newChars }
                });
            }));
    }
}
