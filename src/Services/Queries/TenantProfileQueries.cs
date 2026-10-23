using Contracts;
using Contracts.Model;
using Contracts.Model.Accounting;

namespace Services.Queries;

/// <summary>
/// The identity query — "who am I?". An agent holding a tenant API key discovers whose behalf it is
/// acting on and what plan that tenant is on, without scraping tenant ids out of catalogue URLs.
/// Never exposes the key hash.
/// </summary>
public static class TenantProfileQueries
{
    /// <summary>The profile as both reads answer it: the account's own (get-tenant-profile) and the admin lane's (get-account-profile).</summary>
    private const string ProfileResponse = """
        {
          "type": "object",
          "required": ["tenantId", "license"],
          "properties": {
            "tenantId":          { "type": "string", "description": "The authenticated tenant id. Use it as TenantId in every command." },
            "workspace":         { "type": ["object", "null"], "description": "Set when this account is a SHARED WORKSPACE (several people work in it; list-workspace-members names them): its name and the person who owns it. Null on a person's own account.", "properties": { "name": { "type": ["string", "null"] }, "ownerId": { "type": ["string", "null"], "description": "The owner's own account id: only they change its keys, voices and settings." } } },
            "email":             { "type": ["string", "null"], "description": "The account email of the person this tenant belongs to." },
            "license":           { "type": "string", "description": "Plan name, e.g. Beta." },
            "licenseExpiration": { "type": ["string", "null"], "format": "date-time" },
            "features":          { "type": "array", "items": { "type": "string" } },
            "featureSettings": {
              "type": "array",
              "description": "The account's settings per feature (2026-10-04), beside its keys: each setting with the value in force (the account's own, else the default), its default and its bounds. The person changes one through you (set-feature-setting) or on the account page; clear-feature-setting puts it back to the default.",
              "items": { "type": "object", "properties": {
                "feature":  { "type": "string", "description": "e.g. storyboards." },
                "settings": { "type": "array", "items": { "type": "object", "properties": {
                  "name":        { "type": "string", "description": "e.g. maxPanels." },
                  "label":       { "type": "string", "description": "The setting in the person's words, as the account page names it (e.g. Panels in one storyboard)." },
                  "value":       { "type": "integer", "description": "The value in force." },
                  "default":     { "type": "integer" },
                  "minimum":     { "type": "integer" },
                  "maximum":     { "type": "integer" },
                  "description": { "type": "string", "description": "What the setting bounds, and what refuses past it." }
                } } }
              } }
            },
            "memberSince":       { "type": ["string", "null"], "format": "date-time" },
        "defaultProject":    { "type": ["object", "null"], "description": "The project the guided start uses without asking (set-default-project), with its name; null when none is set, or the one set is no longer active (the guided start then asks).", "properties": { "id": { "type": "string" }, "name": { "type": "string" } } },
            "hasApiKey":         { "type": "boolean" },
            "apiKeyLabel":       { "type": ["string", "null"], "description": "Who the current key was issued to (an agent's label); null for a key minted on the account page." },
            "apiKeyGeneratedAt": { "type": ["string", "null"], "format": "date-time" },
            "integrations": {
              "type": "object",
              "description": "Third parties the account is connected to. youtube is null when the platform has publishing off. modelProviders lists the providers the account may bring its own key for. voiceProfiles lists the organisation's own voices (list-voice-profiles has the full answer with the providers' knobs).",
              "properties": {
                "features": { "type": "array", "description": "The studio's features, each with the provider and model it runs on and the key that pays for it (2026-10-06): the account page's Integrations tab, by feature. One key per provider serves every feature of that provider that runs on the account's key, the director included; a feature has no key of its own. key: own = the account's (keyHint, keyState as in modelProviders), platform = the platform's, missing = it needs the account's own key and there is none (storyboards; only the person sets a key, on the account page).", "items": { "type": "object", "properties": {
                  "id":             { "type": "string", "description": "director, writing, design, voice, transcription, storyboards: features.json, the studio's one document of its features." },
                  "name":           { "type": "string", "description": "The feature in the person's words, e.g. Script writing." },
                  "use":            { "type": "string", "description": "What it does, in a sentence." },
                  "commands":       { "type": "array", "items": { "type": "string" }, "description": "The commands it serves (none for the director, the page's own assistant)." },
                  "provider":       { "type": "string", "description": "The provider it runs on, e.g. openai." },
                  "providerName":   { "type": "string" },
                  "model":          { "type": "string", "description": "The provider's model it runs on now: the account's choice on its own usable key, else the feature's first, the platform's." },
                  "chosenModel":    { "type": ["string", "null"], "description": "The account's choice for the feature (set-feature-setting, Name model), or null for the platform's first. It runs on the account's own usable key, or on the platform's when the platform runs that model itself (models[].provider is not the feature's); otherwise model says what runs instead." },
                  "canChoose":      { "type": "boolean", "description": "Whether the feature has more than one model. False: nothing to choose." },
                  "models":         { "type": "array", "description": "Every model the feature can run on, in order: the first is the platform's (the choose-a-model workflow).", "items": { "type": "object", "properties": {
                    "id":        { "type": "string" },
                    "note":      { "type": "string", "description": "What the model is like, in a sentence a person chooses by." },
                    "provider":  { "type": "string", "description": "The provider this model runs on: the feature's, or another the platform runs itself: such a model is chosen with no key of the account's, and is never the default." },
                    "isDefault": { "type": "boolean", "description": "The platform's model: what runs without the account's own key." },
                    "available": { "type": "boolean", "description": "Whether the account can choose it now: the first always, a model the platform runs itself always, the others only on the account's own usable key." },
                    "reason":    { "type": ["string", "null"], "description": "Why it is not available, with where the person sets the key." }
                  } } },
                  "key":            { "type": "string", "enum": ["own", "platform", "missing"] },
                  "keyHint":        { "type": ["string", "null"], "description": "The last four characters of the account's own key for the provider, whenever it has one: when key is own, and when key is platform because that key needs attention (the director answers on the platform's key then)." },
                  "keyState":       { "type": ["string", "null"], "description": "The state of the account's own key for the provider, whenever it has one (as modelProviders.state)." },
                  "ownKeyRequired": { "type": "boolean", "description": "True when only the account's own key runs it: the platform has none for it." },
                  "note":           { "type": "string" }
                } } },
                "modelProviders": { "type": "array", "items": { "type": "object", "properties": {
                  "id":         { "type": "string", "description": "The provider, e.g. openai." },
                  "name":       { "type": "string" },
                  "use":        { "type": "string", "description": "What the studio uses it for, in a sentence." },
                  "platformKey": { "type": "boolean", "description": "Whether the platform has a key of its own for this provider. False (ElevenLabs): the provider speaks only with the account's key — nothing works there until a person connects one." },
                  "configured": { "type": "boolean", "description": "The account has its own key: that provider's work is billed to it. False = the platform's key is used (or, with platformKey false, nothing is)." },
                  "keyHint":    { "type": ["string", "null"], "description": "The last four characters of the account's key, never more." },
                  "setAt":      { "type": ["string", "null"], "format": "date-time" },
                  "state":      { "type": "string", "enum": ["unconfigured", "unknown", "ok", "invalid", "revoked", "quota", "unreadable"], "description": "The credential's state from the LAST call made with the account's own key: unknown = never used yet; ok = it worked; invalid | revoked | quota = what the provider said; unreadable = the studio could not decrypt it. A person fixes any of the last four on the account page; you cannot." },
                  "lastCheckedAt": { "type": ["string", "null"], "format": "date-time", "description": "When the state was last learned." },
                  "note":       { "type": "string" }
                } } },
                "voiceProfiles": { "type": "array", "description": "The organisation's own voices (set-voice-profile, approved with approve-voice-profile). The same shape as list-voice-profiles.profiles: key, name, provider, voiceId, modelId, outputFormat, settings (the provider's own knobs by name), languages, purpose, status (draft | approved), setAt, approvedAt, usable.", "items": { "type": "object" } },
                "youtube": { "type": ["object", "null"], "properties": {
                  "connected":    { "type": "boolean", "description": "A channel is connected: publish-to-youtube works." },
                  "channelId":    { "type": ["string", "null"] },
                  "channelTitle": { "type": ["string", "null"] },
                  "connectedAt":  { "type": ["string", "null"], "format": "date-time" },
                  "defaults":     { "type": "object", "properties": { "privacy": { "type": "string" }, "categoryId": { "type": "string" } }, "description": "What a publication uses when unsaid (set-youtube-defaults)." },
                  "connectUrl":   { "type": "string", "description": "Where the PERSON connects (or replaces) the channel: they sign in and approve Google's consent screen once. Hand it over; you cannot do it for them." },
                  "note":         { "type": "string" }
                } }
              }
            },
            "activity": {
              "type": "object",
              "description": "What the account has done so far, counted when you ask (never stale): projects {active, archived}, productions {draft, rendered, archived}, captures {ready, failed, pending, footageSeconds}, scripts {ready, failed, pending}, narrations {scenesReady, charactersVoiced}, cards {ready}, renders {ready, failed, pending, videoSeconds}, sessions {pending, ready, expired, dropped}.",
              "properties": {
                "projects":    { "type": "object", "properties": { "active": { "type": "integer" }, "archived": { "type": "integer" } } },
                "productions": { "type": "object", "properties": { "draft": { "type": "integer" }, "rendered": { "type": "integer" }, "archived": { "type": "integer" } } },
                "captures":    { "type": "object", "properties": { "ready": { "type": "integer" }, "failed": { "type": "integer" }, "pending": { "type": "integer" }, "footageSeconds": { "type": "integer" } } },
                "scripts":     { "type": "object", "properties": { "ready": { "type": "integer" }, "failed": { "type": "integer" }, "pending": { "type": "integer" } } },
                "narrations":  { "type": "object", "properties": { "scenesReady": { "type": "integer" }, "charactersVoiced": { "type": "integer", "description": "The characters of every ready narration scene." }, "charactersBilled": { "type": "integer", "description": "The characters a provider was actually asked to convert: charactersVoiced minus what audio reuse copied for free (2026-09-22)." }, "thisMonth": { "type": "object", "description": "This calendar month's speech by provider (2026-10-07). Speech made before narrations said who spoke them is not in it.", "properties": { "since": { "type": ["string", "null"], "format": "date-time", "description": "The first instant of the month, UTC." }, "byProvider": { "type": "array", "description": "One row per provider that spoke this month, the most spoken first; empty when none did.", "items": { "type": "object", "properties": { "provider": { "type": "string" }, "providerName": { "type": "string" }, "charactersBilled": { "type": "integer", "description": "The characters this provider was asked to convert." }, "charactersReused": { "type": "integer", "description": "The characters copied from speech already made, for free." } } } } } } } },
                "cards":       { "type": "object", "properties": { "ready": { "type": "integer" } } },
                "renders":     { "type": "object", "properties": { "ready": { "type": "integer" }, "failed": { "type": "integer" }, "pending": { "type": "integer" }, "videoSeconds": { "type": "integer" } } },
                "sessions":    { "type": "object", "properties": { "pending": { "type": "integer" }, "ready": { "type": "integer" }, "expired": { "type": "integer" }, "dropped": { "type": "integer" } } }
              }
            },
            "usage": {
              "type": "object",
              "type": ["object", "null"],
              "description": "What the account has used of its limits, counted when you ask with the same counts a refusal uses (Sudio.Docs#131); null when it cannot be read just now. Each daily limit is a ROLLING 24 hours: an item counts for 24 hours from when it was made, so nextFreeAt is when the next one frees up. Say it before the person meets a limit, and say when it frees up when they have.",
              "properties": {
                "window": { "type": "string" },
                "limits": { "type": "array", "items": { "type": "object", "properties": {
                  "feature":    { "type": "string", "description": "storyboards | films | sharing | transcripts" },
                  "name":       { "type": "string", "description": "The limit: boardsPerDay, filmsPerDay (the account's own settings, featureSettings), sharesPerDay, sendsPerDay, transcriptsPerDay (the studio's)." },
                  "label":      { "type": "string" },
                  "used":       { "type": "integer", "description": "Can be above limit: a lowered setting, or a realistic board's keyframes, which are never refused for the day." },
                  "limit":      { "type": "integer" },
                  "remaining":  { "type": "integer" },
                  "nextFreeAt": { "type": ["string", "null"], "format": "date-time", "description": "When one more can be made: with room left, when the oldest counted item leaves the 24 hours; at or past the limit, when enough have left for one to fit. Null when nothing is counted." },
                  "note":       { "type": ["string", "null"], "description": "How the limit counts, when it is not one per item." }
                } } },
                "finishedVideo": { "type": "object", "description": "The video the studio cut this calendar month (UTC), by when each became ready: ready renders made by the studio, not videos brought in. Measured now for the plans to come; nothing is limited by it today.", "properties": {
                  "since": { "type": "string", "format": "date-time" }, "renders": { "type": "integer" }, "seconds": { "type": "integer" }, "minutes": { "type": "number" }
                } }
              }
            }
          }
        }
        """;

    public static void RegisterWith(QueryEndpoint endpoint, IDataReader reader, AppSettings? settings = null)
    {
        endpoint.Register(new QueryRegistration(
            Schema: "get-tenant-profile",
            Version: "1.0",
            Description: "Who am I? The authenticated tenant's identity and account status: tenant id, account email, licence, the API key's provenance, activity — what this account has made on the platform so far (projects, productions, captures, scripts, voice, cards, renders, sessions, with the footage and video seconds and the characters voiced) — integrations: whether a YouTube channel is connected for publish-to-youtube (with the connectUrl to hand the person when it is not), the studio's FEATURES (director, script writing, look design, voice, transcripts, storyboards: each with the commands it serves, the provider, the model it runs on now and every model it can run on (the first is the platform's; another is chosen with set-feature-setting Name model, and runs only on the account's own key, billed to it), and the key that pays for it now, own, platform or missing; one key per provider serves every feature of that provider that runs on the account's key, the director included), and the model providers — which ones the account has brought its own key for (the studio's calls to that provider are then billed to it; a storyboard is drawn ONLY on the account's own OpenAI key) — and featureSettings: the account's settings per feature with the value in force, the default and the bounds (storyboards: maxPanels, the most panels one storyboard may have, and boardsPerDay; set-feature-setting changes one when the person asks, clear-feature-setting puts it back). Call this first to establish whose behalf you act on, which TenantId to put in commands, and what already exists before you start anything.",
            ParametersSchema: $$"""
                {
                  "description": "The authenticated tenant's own profile. Takes no parameters — the tenant is established by the API key.",
                  "parameters": { "type": "object", "properties": {} },
                  "response": {{ProfileResponse}}
                }
                """,
            Execute: (tenantId, _) => GetTenantProfileAsync(reader, settings, tenantId)));

        // 2026-09-22: the organisation's voices and what the studio speaks through.
        endpoint.Register(new QueryRegistration(
            Schema: "list-voice-profiles",
            Version: "1.0",
            Description: "WHAT VOICES ARE AVAILABLE — the whole answer, for when the person asks. (1) voices: the studio's own Sudio voices, ALWAYS available, spoken by the platform's OpenAI text-to-speech at no set-up (name one on narrate-script's Voice). (2) providers: the speech providers the studio can also speak through — ElevenLabs is OPTIONAL and usable once the account's own key is connected (keyRequired true, keyConfigured says whether it is; set-model-provider-key says how the key reaches you without passing through the chat). (3) profiles: the organisation's own voices as profiles (set-voice-profile, approve-voice-profile on the person's word) — an APPROVED, usable one is named on narrate-script's Profile and the take is billed to the organisation. Tell the person: the Sudio voices by name and what each is for; that ElevenLabs is available as an option once they connect their key; and, once it is connected, that they can keep voice profiles at account level and pick any of them per production's take. Configuration only: never a key.",
            ParametersSchema: """
                {
                  "description": "Takes no parameters — the tenant is established by the API key.",
                  "parameters": { "type": "object", "properties": {} },
                  "response": { "type": "object", "properties": {
                    "voices": { "type": "array", "description": "The Sudio voices: always available, no set-up, on the platform's own provider. id is what narrate-script's Voice takes; use says what each is for.", "items": { "type": "object", "properties": { "id": { "type": "string" }, "use": { "type": "string" }, "provider": { "type": "string" }, "available": { "type": "boolean" } } } },
                    "defaultVoice": { "type": "object", "description": "The account's default (set-default-voice): profile OR voice, or both null = the studio's neutral voice. THE HIERARCHY: a scene's own voice (revise-scene Voice/Profile) wins over the production's (choose-voice), which wins over this default, which wins over the studio's.", "properties": { "profile": { "type": ["string", "null"] }, "voice": { "type": ["string", "null"] }, "hierarchy": { "type": "string" } } },
                    "guidance": { "type": "string", "description": "One sentence to relay when the person asks what voices there are." },
                    "profiles": { "type": "array", "items": { "type": "object", "properties": {
                      "key": { "type": "string" }, "name": { "type": "string" }, "provider": { "type": "string" }, "voiceId": { "type": "string" }, "modelId": { "type": ["string", "null"] }, "outputFormat": { "type": ["string", "null"] },
                      "settings": { "type": "object", "description": "The provider's own knobs by name, as set." }, "languages": { "type": "array", "items": { "type": "string" } }, "purpose": { "type": ["string", "null"] },
                      "status": { "type": "string", "enum": ["draft", "approved"], "description": "Only approved can be named on narrate-script; approve-voice-profile when the person says the voice is right." },
                      "setAt": { "type": "string", "format": "date-time" }, "approvedAt": { "type": ["string", "null"], "format": "date-time" },
                      "usable": { "type": "boolean", "description": "Approved AND its provider's key is connected (or the provider needs none): narrate-script will accept it now." }
                    } } },
                    "providers": { "type": "array", "items": { "type": "object", "properties": {
                      "id": { "type": "string" }, "name": { "type": "string" }, "keyRequired": { "type": "boolean", "description": "The account must connect its own key (a person, set-model-provider-key); false = the platform's key serves." },
                      "keyConfigured": { "type": "boolean" }, "knobs": { "type": "array", "items": { "type": "object", "properties": { "name": { "type": "string" }, "kind": { "type": "string" }, "bounds": { "type": "string" } } } }, "note": { "type": "string" }
                    } } }
                  } }
                }
                """,
            Execute: async (tenantId, _) =>
            {
                var (found, profile) = await reader.TryGetUserProfileAsync(tenantId);
                if (!found) return QueryResult.Error("DATA_ERROR", "The account store could not be read; try again.");
                if (profile is null) return QueryResult.Missing("TENANT_NOT_FOUND", $"No profile found for tenant '{tenantId}'.");
                var synion = Voices.Of(settings?.Voices).Select(v => new { id = v.Id, use = v.Use, provider = "openai", available = true }).ToArray();
                var elevenKeyed = profile.ModelProviderKeys.ContainsKey("elevenlabs");
                var approved = profile.VoiceProfiles.Values.Count(v => v.IsApproved);
                var guidance = $"The studio's voices ({string.Join(", ", synion.Select(v => v.id))}) are always available, at no set-up. ElevenLabs is available as an option "
                    + (elevenKeyed
                        ? $"and the account's ElevenLabs key is connected: the organisation keeps {approved} approved voice profile(s) at account level and any production's take can name one (narrate-script Profile); set-voice-profile adds more."
                        : "once the account's own ElevenLabs key is connected — the person saves it in a one-line file in the workspace and you send it with set-model-provider-key (never through the chat), or they set it on the account page. Then voice profiles can be kept at account level and named per production's take.");
                return QueryResult.Ok(new { voices = synion, guidance, defaultVoice = DefaultVoiceToWire(profile), profiles = VoiceProfilesToWire(profile), providers = SpeechProviders.ToWire(profile) });
            }));
    }

    /// <summary>
    /// One account's profile on the platform catalogue, for the admin lane (Synion.Docs#93, slice 2): the admin site's account
    /// page reads it with the administrator's own session, so the site needs no platform key to show an account. The same
    /// answer as the account's own get-tenant-profile, keys hinted and never served.
    /// </summary>
    public static void RegisterPlatform(QueryEndpoint endpoint, IDataReader reader, AppSettings? settings = null)
    {
        endpoint.Register(new QueryRegistration(
            Schema: "get-account-profile",
            Version: "1.0",
            Scope: QueryLanes.Admin,
            Description: "One account in full, read from the admin lane: what get-tenant-profile answers the account itself - its email, licence, the key's provenance, its integrations and features, its settings and what it has made so far. Name the account with account (its tenantId on list-accounts).",
            ParametersSchema: $$"""
                {
                  "description": "The named account's profile.",
                  "parameters": {
                    "type": "object",
                    "properties": {
                      "account": { "type": "string", "description": "The account to read: the tenantId on list-accounts." }
                    },
                    "required": ["account"]
                  },
                  "response": {{ProfileResponse}}
                }
                """,
            Execute: (_, p) =>
            {
                // Named `account`, not `tenantId`: the gate strips a caller's tenantId so no tenant query can be pointed elsewhere; this lane reads every account.
                var tenantId = QueryParameters.Get(p, "account");
                return string.IsNullOrWhiteSpace(tenantId)
                    ? Task.FromResult(QueryResult.Error("INVALID_PARAMETER", "account is required: the account to read (its tenantId on list-accounts)."))
                    : GetTenantProfileAsync(reader, settings, tenantId);
            }));
    }

    /// <summary>The account's default voice (set-default-voice): the bottom of the hierarchy scene > production > account > the studio's; both null = the studio's neutral voice.</summary>
    public static object DefaultVoiceToWire(UserProfile p) => new { profile = p.DefaultVoiceProfile, voice = p.DefaultVoice, hierarchy = "scene > production > account > studio" };

    /// <summary>The organisation's voice profiles as the page and an agent read them: whole (they are configuration), with whether a take can name each one now.</summary>
    public static object VoiceProfilesToWire(UserProfile p) => p.VoiceProfiles.Values.OrderBy(v => v.Key, StringComparer.Ordinal).Select(v =>
    {
        var provider = SpeechProviders.Find(v.Provider);
        return new
        {
            key = v.Key, name = v.Name, provider = v.Provider, voiceId = v.VoiceId, modelId = v.ModelId, outputFormat = v.OutputFormat,
            settings = v.Settings, languages = v.Languages, purpose = v.Purpose, status = v.Status, setAt = v.SetAt, approvedAt = v.ApprovedAt,
            usable = v.IsApproved && provider is not null && (!provider.KeyRequired || p.ModelProviderKeys.ContainsKey(provider.Id))
        };
    }).ToArray();

    private static async Task<QueryResult> GetTenantProfileAsync(IDataReader reader, AppSettings? settings, string tenantId)
    {
        var (found, profile) = await reader.TryGetUserProfileAsync(tenantId);
        if (!found)
            return QueryResult.Error("DATA_ERROR", "The account store could not be read; try again.");
        if (profile is null)
            return QueryResult.Missing("TENANT_NOT_FOUND", $"No profile found for tenant '{tenantId}'.");
        // The activity is read on every call (an aggregation, never stored); an unreadable index answers zeros, never a failed profile.
        var (_, activity) = await reader.TryGetActivityAsync(tenantId);
        var defaultProject = await DefaultProjectAsync(reader, tenantId, profile);
        // What the account has used of its limits, and its finished video this month (Sudio.Docs#131): read with the profile, never stored.
        var usage = await UsageQueries.ReadAsync(reader, settings, tenantId, profile, DateTime.UtcNow);

        return QueryResult.Ok(new
        {
            tenantId,
            // A shared workspace's account (Synion.Docs#94): its name and owner; null on a person's own account.
            workspace = profile.IsWorkspace ? new { name = profile.Name, ownerId = profile.OwnerId } : null,
            email = profile.Email,
            license = profile.LicenseName,
            licenseExpiration = profile.LicenseExpiration == default ? (DateTime?)null : DateTime.SpecifyKind(profile.LicenseExpiration, DateTimeKind.Utc),
            features = profile.Features ?? [],
            // The account's settings per feature (2026-10-04): the value in force, the default and the bounds of each.
            featureSettings = FeatureSettings.ToWire(settings, profile),
            memberSince = profile.BillingStart == default ? (DateTime?)null : profile.BillingStart,
            defaultProject = defaultProject is null ? null : new { id = defaultProject.Id, name = defaultProject.Name },
            hasApiKey = profile.HasApiKey,
            apiKeyLabel = profile.HasApiKey ? profile.ApiKeyLabel : null,
            apiKeyGeneratedAt = profile.HasApiKey ? profile.ApiKeyGeneratedAt : null,
            integrations = new { youtube = YouTubeToWire(profile, settings, tenantId), features = FeatureModels.ToWire(profile, settings), modelProviders = ModelProviders.ToWire(profile, settings), voiceProfiles = VoiceProfilesToWire(profile), defaultVoice = DefaultVoiceToWire(profile) },
            activity = ActivityToWire(activity),
            usage
        });
    }

    /// <summary>The account's default project when it is still active (Sudio.Docs#66); one archived since, or unreadable, is none: the guided start asks.</summary>
    public static async Task<Contracts.Model.Composing.ProjectDto?> DefaultProjectAsync(IDataReader reader, string tenantId, UserProfile? profile)
    {
        if (string.IsNullOrWhiteSpace(profile?.DefaultProjectId)) return null;
        var (ok, project) = await reader.TryGetProjectAsync(tenantId, profile.DefaultProjectId);
        return ok && project is { IsActive: true } ? project : null;
    }

    /// <summary>The YouTube connection as an agent or the account page reads it; null when the platform has the lane off. Never the token.</summary>
    public static object? YouTubeToWire(UserProfile p, AppSettings? settings, string tenantId)
    {
        if (settings is null || !settings.YouTube.Enabled) return null;
        var connected = p.HasYouTube;
        return new
        {
            connected,
            channelId = connected ? p.YouTubeChannelId : null,
            channelTitle = connected ? p.YouTubeChannelTitle : null,
            connectedAt = connected ? p.YouTubeConnectedAt : null,
            defaults = new { privacy = p.YouTubePrivacy ?? settings.YouTube.DefaultPrivacy, categoryId = p.YouTubeCategoryId ?? settings.YouTube.DefaultCategoryId },
            connectUrl = $"{settings.SiteUrl.TrimEnd('/')}/tenants/{tenantId}/account#integrations",
            note = connected
                ? "publish-to-youtube puts a READY render on this channel. Until Google's compliance audit of Sudio passes, every upload lands PRIVATE whatever privacy is asked; the person can make it public in YouTube Studio."
                : "No channel yet: only the person you work for can connect one (they sign in at connectUrl and approve Google's consent screen once). Hand them the link, then publish."
        };
    }

    /// <summary>The counts as an agent (or the account page) reads them. A project written before 2026-09-09 reads "draft": it is active.</summary>
    public static object ActivityToWire(Contracts.Model.Accounting.ActivityDto a) => new
    {
        projects = new { active = a.Count("Project", "active", "draft"), archived = a.Count("Project", "archived") },
        productions = new { draft = a.Count("Production", "draft"), rendered = a.Count("Production", "rendered"), archived = a.Count("Production", "archived") },
        captures = new { ready = a.Asset("capture", "ready"), failed = a.Asset("capture", "failed"), pending = a.Asset("capture", "pending"), footageSeconds = a.FootageSeconds },
        scripts = new { ready = a.Count("Script", "ready"), failed = a.Count("Script", "failed"), pending = a.Count("Script", "pending") },
        narrations = new
        {
            scenesReady = a.Asset("narration", "ready"), charactersVoiced = a.CharactersVoiced, charactersBilled = a.CharactersBilled,
            // This month's speech by provider (2026-10-07, Synion.Docs#11): what each was asked to convert, and what was copied for free.
            thisMonth = new
            {
                since = a.VoiceMonthStart,
                byProvider = a.VoiceThisMonth.OrderByDescending(v => v.CharactersBilled + v.CharactersReused).Select(v => new
                {
                    provider = v.Provider, providerName = SpeechProviders.Find(v.Provider)?.Name ?? v.Provider, charactersBilled = v.CharactersBilled, charactersReused = v.CharactersReused
                }).ToArray()
            }
        },
        cards = new { ready = a.Asset("clip", "ready") },
        renders = new { ready = a.Asset("render", "ready"), failed = a.Asset("render", "failed"), pending = a.Asset("render", "pending"), videoSeconds = a.VideoSeconds },
        sessions = new { pending = a.Count("Session", "pending"), ready = a.Count("Session", "ready"), expired = a.Count("Session", "expired"), dropped = a.Count("Session", "dropped") }
    };
}
