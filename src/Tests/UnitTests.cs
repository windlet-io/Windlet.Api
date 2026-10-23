using Api.Baas.Auth;
using Api.Baas.Services;
using CloudEventData;
using Contracts.Model;
using Contracts.Model.Accounting;
using Contracts.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging.Abstractions;
using Services;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Tests.Fakes;

namespace Tests;

/// <summary>
/// Every command schema file under Api/Schemas must be a parseable object schema with valid
/// patterns and the routing/scoping facts the edge relies on. The provider fails CLOSED on an
/// unreadable file — the command vanishes from the catalogue — which is the right runtime posture
/// and the wrong thing to discover in production. This test is the gate.
/// </summary>
[TestFixture]
public class SchemaFilesTests
{
    /// <summary>
    /// The director's approval card shows a command's impact.warning to the PERSON word for word (Synion.Docs#102): a warning says
    /// only what happens. What an agent must say or confirm first is the agent's to read, in the description.
    /// </summary>
    [Test]
    public void Every_warning_says_what_happens_and_never_tells_the_agent_what_to_do()
    {
        var toTheAgent = new[] { "Confirm", "confirm", "Say ", "say which", "agreement", "before sending", "Before sending", "ask.", "get the person" };
        var wrong = new List<string>();
        foreach (var file in Directory.GetFiles(RealSchemaProvider.SchemasDir(), "schema.json", SearchOption.AllDirectories))
        {
            var root = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!;
            if (root["impact"]?["warning"]?.GetValue<string>() is not { } warning) continue;
            if (toTheAgent.FirstOrDefault(warning.Contains) is { } said) wrong.Add($"{Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(file)))}: \"{said}\" in \"{warning}\"");
        }
        Assert.That(wrong, Is.Empty, "a warning is read by the person; what the agent must do goes in the description");

        string Description(string name) => System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(RealSchemaProvider.SchemasDir(), name, "1.0", "schema.json")))!["description"]!.GetValue<string>();
        Assert.That(Description("remove-asset"), Does.Contain("get the person's explicit agreement"), "the instruction moved, it was not dropped");
        Assert.That(Description("shoot-film"), Does.Contain("get the person's agreement"));
        Assert.That(Description("close-account"), Does.Contain("explicit agreement"));
    }

    [Test]
    public void Every_schema_file_parses_and_declares_source_scope_and_a_description()
    {
        var files = Directory.GetFiles(RealSchemaProvider.SchemasDir(), "schema.json", SearchOption.AllDirectories);
        Assert.That(files, Is.Not.Empty);

        var broken = new List<string>();
        foreach (var file in files)
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                var root = doc.RootElement;
                if (!root.TryGetProperty("type", out var t) || t.GetString() != "object") broken.Add($"{file}: missing \"type\": \"object\"");
                if (!root.TryGetProperty("properties", out var props)) { broken.Add($"{file}: missing properties"); continue; }
                if (!root.TryGetProperty("description", out _)) broken.Add($"{file}: missing description (agents read it)");
                if (!root.TryGetProperty("x-source", out _)) broken.Add($"{file}: missing x-source (routing)");
                if (!root.TryGetProperty("x-scope", out _)) broken.Add($"{file}: missing x-scope (classify it)");
                if (!root.TryGetProperty("additionalProperties", out var ap) || ap.ValueKind != JsonValueKind.False) broken.Add($"{file}: additionalProperties must be false");
                // The runtime reads TenantId, falling back to UserId (the account commands key the owner by user id).
                // An admin-lane command (x-scope admin, or the service's own request/claim of an admin registration) keys the ADMINISTRATOR:
                // the edge binds AdminId to the credential (Synion.Docs#93), and the platform route is the only one it is sent on.
                var scope = root.TryGetProperty("x-scope", out var sc) ? sc.GetString() : null;
                var isPublic = scope == "public";
                // AdminId, or AuthorId on an answer the administrator writes (submit-support-reply): bound to the credential either way.
                var keysAnAdministrator = props.TryGetProperty("AdminId", out _) || props.TryGetProperty("AuthorId", out _);
                // The admin lane's own schemas key the ADMINISTRATOR, bound to the credential at the edge: the admin-scope ones, and the
                // service's own request and claim of an admin registration (NeverOnBest). Every other non-public schema keeps its tenant.
                var schemaName = Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(file))!);
                var adminLane = scope == "admin" || schemaName is "request-admin-registration" or "claim-admin-registration";
                if (!isPublic && !adminLane && !props.TryGetProperty("TenantId", out _) && !props.TryGetProperty("UserId", out _)) broken.Add($"{file}: no TenantId/UserId — the command-level tenant check would be bypassed");
                if (scope == "admin" && !keysAnAdministrator) broken.Add($"{file}: an admin-lane command names the administrator (AdminId, or AuthorId on an answer)");
                foreach (var prop in props.EnumerateObject())
                    if (prop.Value.TryGetProperty("pattern", out var p) && p.ValueKind == JsonValueKind.String)
                        try { _ = new System.Text.RegularExpressions.Regex(p.GetString()!); }
                        catch (ArgumentException ex) { broken.Add($"{file}: {prop.Name} pattern invalid: {ex.Message}"); }
                if (root.TryGetProperty("impact", out var impact))
                {
                    if (!impact.TryGetProperty("categories", out var cats) || cats.GetArrayLength() == 0) broken.Add($"{file}: impact.categories required");
                    if (!impact.TryGetProperty("confirmation", out var conf) || conf.GetString() is not ("recommended" or "required")) broken.Add($"{file}: impact.confirmation must be recommended|required");
                }
            }
            catch (JsonException ex)
            {
                broken.Add($"{file}: {ex.Message}");
            }
        }

        Assert.That(broken, Is.Empty, string.Join(Environment.NewLine, broken));
    }

    [Test]
    public void Studio_commands_route_to_their_component_and_account_commands_to_accounting()
    {
        var provider = new RealSchemaProvider();
        var schemas = provider.GetAvailableSchemas().ToDictionary(s => s.Name);
        foreach (var (name, component) in new[] { ("start-project", "composer"), ("record-walkthrough", "capturer"), ("rehearse-walkthrough", "capturer"), ("render-production", "renderer"), ("start-production", "composer"), ("set-brand", "composer"), ("draft-script", "screenwriter"), ("narrate-script", "generator"), ("transcribe-asset", "generator"), ("design-card", "designer"), ("choose-intro", "composer"), ("record-brief", "composer"), ("adopt-render", "composer"), ("submit-script", "screenwriter"), ("design-storyboard", "generator"), ("share-storyboard", "accounting"), ("set-feature-setting", "accounting"), ("clear-feature-setting", "accounting"), ("shoot-film", "generator") })
        {
            Assert.That(schemas[name].Source, Is.EqualTo(component), name);
            Assert.That(schemas[name].IsPlatformOnly, Is.False, name);
        }
        // The storyboard process manager's (storyboard-pm, 2026-10-04; a film's shoot 2026-10-08): the Generator's, sendable by the platform credential only.
        foreach (var name in new[] { "check-storyboard-design", "abandon-storyboard-design", "check-film-shoot", "abandon-film-shoot" })
        {
            Assert.That(schemas[name].Source, Is.EqualTo("generator"), name);
            Assert.That(schemas[name].IsPlatformOnly, Is.True, name);
        }
        foreach (var name in new[] { "onboard-individual", "generate-api-key", "claim-registration" })
        {
            Assert.That(schemas[name].Source, Is.EqualTo("accounting"), name);
            Assert.That(schemas[name].IsPlatformOnly, Is.True, name);
        }
        // The janitor's command: routed to the project's component, sendable by the platform credential only.
        Assert.That(schemas["purge-asset"].Source, Is.EqualTo("composer"));
        Assert.That(schemas["purge-asset"].IsPlatformOnly, Is.True);
        Assert.That(schemas["request-registration"].IsPublic, Is.True);
        Assert.That(schemas["request-registration"].IsPlatformOnly, Is.False);
        Assert.That(schemas["approve-registration"].IsTenantScoped, Is.True);
        Assert.That(schemas["deny-registration"].IsTenantScoped, Is.True);
    }
}

[TestFixture]
public class BestWorkflowCatalogueTests
{

    [Test]
    public void The_narrate_schema_publishes_the_studios_voice_catalogue_and_never_a_list_of_its_own()
    {
        var settings = new AppSettings
        {
            Voices =
            [
                new VoiceEntry { Id = "Neutral", Use = "the default" },
                new VoiceEntry { Id = "storyteller", Use = "a narrative cut" }
            ]
        };
        var served = JsonDocument.Parse(new VoiceAwareSchemaProvider(new RealSchemaProvider(), settings).GetSchema("narrate-script", "1.0"))
            .RootElement.GetProperty("properties").GetProperty("Voice");
        Assert.That(served.GetProperty("enum").EnumerateArray().Select(v => v.GetString()), Is.EqualTo(new[] { "neutral", "storyteller" }),
            "the enum an agent validates against IS the configured catalogue, so it cannot offer a voice the Generator does not have");
        Assert.That(served.GetProperty("description").GetString(), Does.Contain("storyteller — a narrative cut").And.Contain("default neutral"));

        var floor = JsonDocument.Parse(new VoiceAwareSchemaProvider(new RealSchemaProvider(), new AppSettings()).GetSchema("narrate-script", "1.0"))
            .RootElement.GetProperty("properties").GetProperty("Voice").GetProperty("enum").EnumerateArray().Select(v => v.GetString());
        Assert.That(floor, Is.EqualTo(new[] { "neutral", "warm", "bright", "deep" }), "no document configured: the four the studio has always had");

        var other = new VoiceAwareSchemaProvider(new RealSchemaProvider(), settings).GetSchema("draft-script", "1.0");
        Assert.That(other, Is.EqualTo(new RealSchemaProvider().GetSchema("draft-script", "1.0")), "every other schema is served exactly as it is on disk");
    }

    // 2026-09-22: the organisation's own voice, resolved and stamped at the edge; the knobs checked by name.
    [Test]
    public void A_voice_profiles_knobs_are_checked_by_name_against_its_provider_and_nothing_is_clamped()
    {
        Assert.That(SpeechProviders.Refusal("elevenlabs", new Dictionary<string, string> { ["stability"] = "0.82", ["similarity_boost"] = "0.78", ["style"] = "0.08", ["use_speaker_boost"] = "true", ["speed"] = "0.94" }), Is.Null, "the ticket's reference profile passes whole");
        Assert.That(SpeechProviders.Refusal("elevenlabs", new Dictionary<string, string> { ["speed"] = "1.5" }), Does.Contain("'speed'").And.Contain("0.7-1.2").And.Contain("nothing is clamped"));
        Assert.That(SpeechProviders.Refusal("elevenlabs", new Dictionary<string, string> { ["length_scale"] = "1.1" }), Does.Contain("takes no setting 'length_scale'").And.Contain("stability (0-1)"));
        Assert.That(SpeechProviders.Refusal("elevenlabs", new Dictionary<string, string> { ["use_speaker_boost"] = "yes" }), Does.Contain("true or false"));
        Assert.That(SpeechProviders.Refusal("openai", new Dictionary<string, string> { ["speed"] = "1.5" }), Is.Null, "OpenAI's speed runs to 4");
        Assert.That(SpeechProviders.Refusal("openai", new Dictionary<string, string> { ["stability"] = "0.5" }), Does.Contain("OpenAI takes no setting 'stability'"));
        Assert.That(SpeechProviders.Refusal("local-piper", null), Does.Contain("not a provider this studio speaks through").And.Contain("elevenlabs, openai"), "a self-hosted engine joins by an adapter and an entry here — never by silence");
        Assert.That(SpeechProviders.Refusal("elevenlabs", null), Is.Null, "no knobs: the provider's own defaults");

        var ce = new CloudEventData.CloudEventRequest { Data = new JsonObject { ["TenantId"] = "t1", ["Key"] = "george-uk", ["Name"] = "George", ["Provider"] = "elevenlabs", ["VoiceId"] = "JBFqnCBsd6RMkjVDRZzb", ["Settings"] = new JsonObject { ["stability"] = 0.82, ["use_speaker_boost"] = true, ["speed"] = 0.94 } } };
        Assert.That(CompositionEnricher.EnrichAsync("set-voice-profile", ce, "t1", new Tests.Fakes.FakeDataReader()).Result, Is.Null, "numbers and booleans as JSON are read as the tokens the account keeps");
        var bad = new CloudEventData.CloudEventRequest { Data = new JsonObject { ["TenantId"] = "t1", ["Key"] = "george-uk", ["Name"] = "George", ["Provider"] = "elevenlabs", ["VoiceId"] = "x", ["Settings"] = new JsonObject { ["style"] = 2 } } };
        Assert.That(CompositionEnricher.EnrichAsync("set-voice-profile", bad, "t1", new Tests.Fakes.FakeDataReader()).Result, Does.Contain("'style'").And.Contain("0-1"));
        var nested = new CloudEventData.CloudEventRequest { Data = new JsonObject { ["TenantId"] = "t1", ["Key"] = "k", ["Name"] = "N", ["Provider"] = "elevenlabs", ["VoiceId"] = "x", ["Settings"] = new JsonObject { ["style"] = new JsonObject { ["a"] = 1 } } } };
        Assert.That(CompositionEnricher.EnrichAsync("set-voice-profile", nested, "t1", new Tests.Fakes.FakeDataReader()).Result, Does.Contain("number, true/false or a short string"));
    }

    // 2026-09-22: one identity for the same speech; a hit is copied, a miss is bought; the plan is what the take does.
    [Test]
    public void The_audio_identity_is_one_deterministic_function_of_everything_that_shapes_the_bytes()
    {
        static Contracts.Model.Accounting.VoiceProfileDto G(string voiceId = "JBFqnCBsd6RMkjVDRZzb", string format = "mp3_44100_128", Dictionary<string, string>? settings = null) =>
            new() { Key = "george-uk", Provider = "elevenlabs", VoiceId = voiceId, ModelId = "eleven_multilingual_v2", OutputFormat = format, Settings = settings ?? new() { ["stability"] = "0.82", ["speed"] = "0.94" } };
        var george = G();
        var a = AudioIdentity.ForProfile(george, "en", "Open the  expenses page.\n");
        Assert.That(a, Has.Length.EqualTo(64).And.Match("^[0-9a-f]+$"));
        Assert.That(AudioIdentity.ForProfile(george, "en", "Open the expenses page."), Is.EqualTo(a), "a re-wrapped sentence is the same speech");
        Assert.That(AudioIdentity.ForProfile(george, "EN", "Open the expenses page."), Is.EqualTo(a), "the language tag's case is not speech");
        Assert.That(AudioIdentity.ForProfile(G(settings: new() { ["speed"] = "0.94", ["stability"] = "0.82" }), "en", "Open the expenses page."), Is.EqualTo(a), "the knobs' order is not speech");
        Assert.That(AudioIdentity.ForProfile(george, "en", "Open the expense page."), Is.Not.EqualTo(a), "a changed word is other speech");
        Assert.That(AudioIdentity.ForProfile(G(settings: new() { ["stability"] = "0.9", ["speed"] = "0.94" }), "en", "Open the expenses page."), Is.Not.EqualTo(a), "a changed knob is other speech");
        Assert.That(AudioIdentity.ForProfile(G(voiceId: "other"), "en", "Open the expenses page."), Is.Not.EqualTo(a));
        Assert.That(AudioIdentity.ForProfile(george, "fr", "Open the expenses page."), Is.Not.EqualTo(a), "another language is another reading");
        Assert.That(AudioIdentity.ForProfile(G(format: "mp3_44100_192"), "en", "Open the expenses page."), Is.EqualTo(a), "the org's own format is not what the studio asks ElevenLabs for (PCM): not part of the bytes");

        var s1 = AudioIdentity.ForSynionVoice("warm", "en", "calm", "Hello there.");
        Assert.That(AudioIdentity.ForSynionVoice("Warm", "en", "calm", "Hello  there. "), Is.EqualTo(s1));
        Assert.That(AudioIdentity.ForSynionVoice("warm", "en", "brisk", "Hello there."), Is.Not.EqualTo(s1), "the tone is part of the direction the words are read with");
        Assert.That(AudioIdentity.ForSynionVoice("neutral", "en", "calm", "Hello there."), Is.Not.EqualTo(s1));
        Assert.That(s1, Is.Not.EqualTo(a));

        // The model that speaks is part of the speech (2026-10-07, Synion.Docs#1), the voice feature's first one implicit, so nothing
        // made before changes identity; a profile's own model wins (the owner's answer); an ElevenLabs profile never takes OpenAI's.
        Assert.That(AudioIdentity.ForSynionVoice("warm", "en", "calm", "Hello there.", AudioIdentity.DefaultSpeechModel), Is.EqualTo(s1), "the first model is the speech made before");
        Assert.That(AudioIdentity.ForSynionVoice("warm", "en", "calm", "Hello there.", "gpt-5-tts"), Is.Not.EqualTo(s1), "another model is other speech");
        var nova = new Contracts.Model.Accounting.VoiceProfileDto { Key = "nova-org", Provider = "openai", VoiceId = "nova" };
        var n = AudioIdentity.ForProfile(nova, "en", "Hello there.");
        Assert.That(AudioIdentity.ForProfile(nova, "en", "Hello there.", AudioIdentity.DefaultSpeechModel), Is.EqualTo(n));
        Assert.That(AudioIdentity.ForProfile(nova, "en", "Hello there.", "gpt-5-tts"), Is.Not.EqualTo(n), "a profile that names no model speaks with the feature's");
        var hd = new Contracts.Model.Accounting.VoiceProfileDto { Key = "nova-hd", Provider = "openai", VoiceId = "nova", ModelId = "tts-1-hd" };
        Assert.That(AudioIdentity.ForProfile(hd, "en", "Hello there.", "gpt-5-tts"), Is.EqualTo(AudioIdentity.ForProfile(hd, "en", "Hello there.")), "a profile's own model wins");
        Assert.That(AudioIdentity.ForProfile(george, "en", "Open the  expenses page.\n", "gpt-5-tts"), Is.EqualTo(a), "another provider's profile never takes the OpenAI feature's model");
    }

    [Test]
    public async Task A_take_copies_the_speech_the_project_already_holds_and_the_plan_says_so_before_anything_is_spent()
    {
        var reader = new Tests.Fakes.FakeDataReader();
        const string tenant = "t1"; const string pid = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f"; const string sid = "6dcde0d6-039d-4b7e-8b81-fc284261c80d";
        var script = new Contracts.Model.Writing.ScriptDto { Id = sid, TenantId = tenant, ProjectId = pid, Status = "ready", Language = "en", Tone = "calm", Scenes =
            [new Contracts.Model.Writing.SceneDto { Index = 0, Narration = "Welcome to the expenses page.", InMs = 0, OutMs = 3000 }, new Contracts.Model.Writing.SceneDto { Index = 1, Narration = "", InMs = 3000, OutMs = 5000 }, new Contracts.Model.Writing.SceneDto { Index = 2, Narration = "Click Add expense.", InMs = 5000, OutMs = 8000 }] };
        reader.Scripts.Add(script);
        var settings = new AppSettings { Voices = [new VoiceEntry { Id = "neutral", Use = "x" }] };
        var hit = AudioIdentity.ForSynionVoice("neutral", "en", "calm", "Welcome to the expenses page.");
        // An earlier take of the same words, in this project, READY and measured — plus an OLDER copy in another project and a pending one.
        reader.Assets.Add(new Contracts.Model.Composing.AssetDto { Id = "asset://narration/aaaa1111-0000-4000-8000-000000000001", TenantId = tenant, ProjectId = pid, Kind = "narration", Status = "ready", StorageKey = $"{tenant}/{pid}/narration/aaaa1111", ContentType = "audio/wav", Bytes = 90_000, AudioHash = hit, CreatedAt = DateTime.UtcNow.AddHours(-2), Narration = new Contracts.Model.Composing.AssetNarrationDto { NarrationId = "old-take", SceneIndex = 3, Text = "Welcome to the expenses page.", DurationMs = 2100, AudioHash = hit } });
        // Another project's copy is a source too (reuse spans the account, 2026-09-22), with bytes and a length: only its age keeps it out.
        reader.Assets.Add(new Contracts.Model.Composing.AssetDto { Id = "asset://narration/aaaa1111-0000-4000-8000-000000000002", TenantId = tenant, ProjectId = "bbbbbbbb-0000-4000-8000-000000000009", Kind = "narration", Status = "ready", StorageKey = "k", Bytes = 80_000, AudioHash = hit, CreatedAt = DateTime.UtcNow.AddHours(-5), Narration = new Contracts.Model.Composing.AssetNarrationDto { DurationMs = 2100, AudioHash = hit } });
        reader.Assets.Add(new Contracts.Model.Composing.AssetDto { Id = "asset://narration/aaaa1111-0000-4000-8000-000000000003", TenantId = tenant, ProjectId = pid, Kind = "narration", Status = "pending", StorageKey = "k", AudioHash = hit, Narration = new Contracts.Model.Composing.AssetNarrationDto { AudioHash = hit } });
        // The same identity, READY and newer, but with no bytes: never a source — a copy of nothing is a silent scene.
        reader.Assets.Add(new Contracts.Model.Composing.AssetDto { Id = "asset://narration/aaaa1111-0000-4000-8000-000000000004", TenantId = tenant, ProjectId = pid, Kind = "narration", Status = "ready", StorageKey = "k4", Bytes = 0, AudioHash = hit, CreatedAt = DateTime.UtcNow, Narration = new Contracts.Model.Composing.AssetNarrationDto { DurationMs = 2100, AudioHash = hit } });

        var (ok, plan) = await NarrationPlanner.PlanAsync(tenant, script, _ => ResolvedVoice.Studio, reader, settings);
        Assert.That(ok, Is.True);
        Assert.That(plan.Select(p => (p.Index, p.CacheStatus, p.Reuse?.Id)), Is.EqualTo(new[] { (0, "hit", (string?)"asset://narration/aaaa1111-0000-4000-8000-000000000001"), (2, "miss", null) }), "the NEWEST ready copy with bytes and a length, anywhere in the account: this project's, newer than the other project's; a pending scene or an empty file: never; a wordless scene is not planned");
        Assert.That(plan[0].Characters, Is.EqualTo("Welcome to the expenses page.".Length));

        var ce = new CloudEventData.CloudEventRequest { Data = new JsonObject { ["CorrelationId"] = "9a1b2c3d-4e5f-4a6b-8c7d-0e1f2a3b4c5d", ["TenantId"] = tenant, ["ProjectId"] = pid, ["ScriptId"] = sid, ["Voice"] = "neutral", ["Model"] = "smuggled" } };
        Assert.That(await CompositionEnricher.EnrichAsync("narrate-script", ce, tenant, reader, settings), Is.Null);
        Assert.That(((JsonObject)ce.Data!)["Model"]!.GetValue<string>(), Is.EqualTo("gpt-4o-mini-tts"), "the model the account runs the voice on, whatever a caller sent (2026-10-07, Synion.Docs#1)");
        var scenes = ((JsonObject)ce.Data!)["Script"]!["Scenes"]!.AsArray();
        Assert.That(scenes[0]!["AudioHash"]!.GetValue<string>(), Is.EqualTo(hit));
        Assert.That((scenes[0]!["Reuse"]!["AssetId"]!.GetValue<string>(), scenes[0]!["Reuse"]!["StorageKey"]!.GetValue<string>(), scenes[0]!["Reuse"]!["DurationMs"]!.GetValue<int>(), scenes[0]!["Reuse"]!["Bytes"]!.GetValue<long>()),
            Is.EqualTo(("asset://narration/aaaa1111-0000-4000-8000-000000000001", $"{tenant}/{pid}/narration/aaaa1111", 2100, 90_000L)), "the copy to make, stamped whole: the Generator reads no asset");
        Assert.That(scenes[1]!["AudioHash"], Is.Null, "a wordless scene has no identity and no copy");
        Assert.That((scenes[0]!["Voice"]!.GetValue<string>(), scenes[0]!["VoiceProfile"]), Is.EqualTo(("neutral", (JsonNode?)null)), "nothing finer said: every scene speaks with the studio's voice, stamped");
        Assert.That((scenes[2]!["AudioHash"]!.GetValue<string>(), scenes[2]!["Reuse"]), Is.EqualTo((AudioIdentity.ForSynionVoice("neutral", "en", "calm", "Click Add expense."), (JsonNode?)null)), "a miss carries its identity so THIS take becomes the next take's hit");

        var endpoint = new QueryEndpoint(); Services.Queries.NarrationQueries.RegisterWith(endpoint, reader, settings);
        var result = await endpoint.ExecuteAsync(tenant, "plan-narration", new Dictionary<string, string?> { ["scriptId"] = sid, ["voice"] = "neutral" });
        var wire = JsonSerializer.SerializeToNode(result.Data)!;
        Assert.That(wire["scenes"]!.AsArray().Select(s => (s!["index"]!.GetValue<int>(), s["cacheStatus"]!.GetValue<string>())), Is.EqualTo(new[] { (0, "hit"), (1, "none"), (2, "miss") }));
        Assert.That((wire["totals"]!["newCharacters"]!.GetValue<int>(), wire["totals"]!["cachedCharacters"]!.GetValue<int>(), wire["totals"]!["wordless"]!.GetValue<int>(), wire["totals"]!["estimatedCredits"]!.GetValue<int>()),
            Is.EqualTo(("Click Add expense.".Length, "Welcome to the expenses page.".Length, 1, "Click Add expense.".Length)), "the bill is the misses; the plan is the same computation the take is stamped with");
        Assert.That(wire["scenes"]![0]!["captionText"]!.GetValue<string>(), Is.EqualTo("Welcome to the expenses page."));
        Assert.That((await endpoint.ExecuteAsync(tenant, "plan-narration", new Dictionary<string, string?> { ["scriptId"] = sid, ["profile"] = "nobody" })).ErrorCode, Is.EqualTo("PROFILE_NOT_FOUND"));
    }

    // ── 2026-09-22: the last four of Yochai's requests ──

    // §A: the same speech is never bought twice ANYWHERE in the account — a hit is a copy under the new project's own key,
    // so each project's retention still sweeps only its own bytes. It was project-only until the copy made that safe.
    [Test]
    public async Task Speech_already_made_in_another_project_of_the_account_is_copied_not_bought_again()
    {
        var reader = new Tests.Fakes.FakeDataReader();
        const string tenant = "t1"; const string here = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f"; const string elsewhere = "4f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c40"; const string sid = "6dcde0d6-039d-4b7e-8b81-fc284261c80d";
        var settings = new AppSettings { Voices = [new VoiceEntry { Id = "neutral", Use = "x" }] };
        reader.Scripts.Add(new Contracts.Model.Writing.ScriptDto { Id = sid, TenantId = tenant, ProjectId = here, Status = "ready", Language = "en", Scenes =
            [new Contracts.Model.Writing.SceneDto { Index = 0, Narration = "Welcome to the expenses walkthrough.", InMs = 0, OutMs = 3000 },
             new Contracts.Model.Writing.SceneDto { Index = 1, Narration = "Something nobody has said before.", InMs = 3000, OutMs = 6000 }] });
        var hash = AudioIdentity.ForSynionVoice("neutral", "en", null, "Welcome to the expenses walkthrough.");
        reader.Assets.Add(new Contracts.Model.Composing.AssetDto { Id = "asset://narration/aaaa1111-0000-4000-8000-000000000001", TenantId = tenant, ProjectId = elsewhere, Kind = "narration", Status = "ready",
            StorageKey = $"{tenant}/{elsewhere}/narration/aaaa1111-0000-4000-8000-000000000001", Bytes = 90_000, AudioHash = hash, ContentType = "audio/wav", CreatedAt = DateTime.UtcNow.AddDays(-3),
            NarrationJson = "{\"durationMs\":2100,\"audioHash\":\"" + hash + "\"}" });

        var endpoint = new QueryEndpoint(); Services.Queries.NarrationQueries.RegisterWith(endpoint, reader, settings);
        var plan = await endpoint.ExecuteAsync(tenant, "plan-narration", new Dictionary<string, string?> { ["scriptId"] = sid });
        var scenes = System.Text.Json.JsonSerializer.SerializeToNode(plan.Data)!["scenes"]!.AsArray();
        Assert.That((scenes[0]!["cacheStatus"]!.GetValue<string>(), scenes[0]!["reuseProjectId"]!.GetValue<string>()), Is.EqualTo(("hit", elsewhere)), "the same words in the same voice, spoken in another project of this account: a copy, and the plan says where from");
        Assert.That(scenes[1]!["cacheStatus"]!.GetValue<string>(), Is.EqualTo("miss"));

        var ce = new CloudEventData.CloudEventRequest { Data = new JsonObject { ["CorrelationId"] = "9a1b2c3d-4e5f-4a6b-8c7d-0e1f2a3b4c5d", ["TenantId"] = tenant, ["ProjectId"] = here, ["ScriptId"] = sid } };
        Assert.That(await CompositionEnricher.EnrichAsync("narrate-script", ce, tenant, reader, settings), Is.Null);
        var stamped = ((JsonObject)ce.Data!)["Script"]!["Scenes"]!.AsArray();
        Assert.That(stamped[0]!["Reuse"]!["StorageKey"]!.GetValue<string>(), Does.Contain(elsewhere), "the take copies the other project's object under this scene's own key: the source project's sweep deletes only its own");
        Assert.That(stamped[1]!["Reuse"], Is.Null);
    }

    // §B: the words the voice READS and the words the render DRAWS, kept apart — and a caption never touches the audio's identity.
    [Test]
    public async Task A_scene_may_draw_other_words_than_it_speaks_and_a_caption_never_changes_what_the_voice_costs()
    {
        var reader = new Tests.Fakes.FakeDataReader();
        const string tenant = "t1"; const string pid = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f"; const string sid = "6dcde0d6-039d-4b7e-8b81-fc284261c80d";
        var settings = new AppSettings { Voices = [new VoiceEntry { Id = "neutral", Use = "x" }] };
        const string spoken = "Write to support at example dot com.";
        reader.Scripts.Add(new Contracts.Model.Writing.ScriptDto { Id = sid, TenantId = tenant, ProjectId = pid, Status = "ready", Language = "en", Scenes =
            [new Contracts.Model.Writing.SceneDto { Index = 0, Narration = spoken, Caption = "Write to support@example.com.", InMs = 0, OutMs = 3000 }] });

        var endpoint = new QueryEndpoint(); Services.Queries.NarrationQueries.RegisterWith(endpoint, reader, settings);
        var plan = await endpoint.ExecuteAsync(tenant, "plan-narration", new Dictionary<string, string?> { ["scriptId"] = sid });
        var scene = System.Text.Json.JsonSerializer.SerializeToNode(plan.Data)!["scenes"]![0]!;
        Assert.That((scene["text"]!.GetValue<string>(), scene["captionText"]!.GetValue<string>()), Is.EqualTo((spoken, "Write to support@example.com.")), "the voice reads one thing and the render draws another");
        Assert.That(scene["audioHash"]!.GetValue<string>(), Is.EqualTo(AudioIdentity.ForSynionVoice("neutral", "en", null, spoken)),
            "the identity is the SPOKEN words alone: improving a caption can never cost a credit");
    }

    // §C: one sentence in one voice, before a whole script is bought — and a DRAFT profile is welcome here and nowhere else.
    [Test]
    public async Task A_voice_preview_is_one_sentence_it_takes_a_draft_profile_and_it_copies_speech_the_account_already_holds()
    {
        var reader = new Tests.Fakes.FakeDataReader();
        const string tenant = "t1"; const string pid = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f";
        var settings = new AppSettings { Voices = [new VoiceEntry { Id = "neutral", Use = "x" }, new VoiceEntry { Id = "warm", Use = "x" }] };
        reader.Projects.Add(new Contracts.Model.Composing.ProjectDto { Id = pid, TenantId = tenant, Status = "draft", Name = "p" });
        var draft = new Contracts.Model.Accounting.VoiceProfileDto { Key = "george-uk", Name = "George", Provider = "elevenlabs", VoiceId = "JBFq", ModelId = "eleven_multilingual_v2", Status = "draft" };
        reader.FakeUserProfile!.VoiceProfiles = new() { ["george-uk"] = draft };
        reader.FakeUserProfile.ModelProviderKeys = new() { ["elevenlabs"] = new Contracts.Model.Accounting.ModelProviderKeyDto { Ciphertext = "AAAAcipher", Hint = "GEOR" } };
        CloudEventData.CloudEventRequest Ce(string text, string? voice = null, string? profile = null) => new() { Data = new JsonObject { ["CorrelationId"] = "7d2e4f6a-8b1c-4d3e-9f0a-1b2c3d4e5f60", ["TenantId"] = tenant, ["ProjectId"] = pid, ["Text"] = text, ["Voice"] = voice, ["Profile"] = profile } };

        var drafted = Ce("Welcome to the expenses walkthrough.", profile: "george-uk");
        Assert.That(await CompositionEnricher.EnrichAsync("preview-voice", drafted, tenant, reader, settings), Is.Null, "hearing a draft is how a person decides to approve it");
        var d = (JsonObject)drafted.Data!;
        Assert.That((d["VoiceProfile"]!["Key"]!.GetValue<string>(), d["VoiceProfile"]!["Provider"]!.GetValue<string>()), Is.EqualTo(("george-uk", "elevenlabs")));
        Assert.That(d["AudioHash"]!.GetValue<string>(), Is.EqualTo(AudioIdentity.ForProfile(draft, "en", "Welcome to the expenses walkthrough.")), "the same identity a take computes: the sentence heard here is the sentence a script copies");
        Assert.That(d["ModelProviderKeys"]!["elevenlabs"], Is.Not.Null, "billed to the organisation's own account");

        // A take still refuses that draft, and says how to hear it.
        const string sid = "6dcde0d6-039d-4b7e-8b81-fc284261c80d";
        reader.Scripts.Add(new Contracts.Model.Writing.ScriptDto { Id = sid, TenantId = tenant, ProjectId = pid, Status = "ready", Language = "en", Scenes = [new Contracts.Model.Writing.SceneDto { Index = 0, Narration = "One.", InMs = 0, OutMs = 3000 }] });
        var take = new CloudEventData.CloudEventRequest { Data = new JsonObject { ["CorrelationId"] = "9a1b2c3d-4e5f-4a6b-8c7d-0e1f2a3b4c5d", ["TenantId"] = tenant, ["ProjectId"] = pid, ["ScriptId"] = sid, ["Profile"] = "george-uk" } };
        Assert.That(await CompositionEnricher.EnrichAsync("narrate-script", take, tenant, reader, settings), Does.Contain("is a draft").And.Contain("preview-voice takes a draft"));

        // Too many words is not a preview; the account's default speaks when nothing is said.
        Assert.That(await CompositionEnricher.EnrichAsync("preview-voice", Ce(new string('w', 301)), tenant, reader, settings), Does.Contain("ONE sentence"));
        Assert.That(await CompositionEnricher.EnrichAsync("preview-voice", Ce("One.", voice: "warm", profile: "george-uk"), tenant, reader, settings), Does.Contain("Say ONE of Voice"));
        var studio = Ce("One sentence, plainly.");
        Assert.That(await CompositionEnricher.EnrichAsync("preview-voice", studio, tenant, reader, settings), Is.Null);
        Assert.That(((JsonObject)studio.Data!)["Voice"]!.GetValue<string>(), Is.EqualTo("neutral"), "nothing said anywhere: the studio's own voice");

        // And speech the account already holds is copied, wherever it was spoken.
        var hash = AudioIdentity.ForSynionVoice("neutral", "en", null, "One sentence, plainly.");
        reader.Assets.Add(new Contracts.Model.Composing.AssetDto { Id = "asset://narration/aaaa1111-0000-4000-8000-000000000001", TenantId = tenant, ProjectId = "another-project", Kind = "narration", Status = "ready",
            StorageKey = "k", Bytes = 90_000, AudioHash = hash, ContentType = "audio/wav", NarrationJson = "{\"durationMs\":2100}" });
        var again = Ce("One sentence, plainly.");
        Assert.That(await CompositionEnricher.EnrichAsync("preview-voice", again, tenant, reader, settings), Is.Null);
        Assert.That(((JsonObject)again.Data!)["Reuse"]!["AssetId"]!.GetValue<string>(), Is.EqualTo("asset://narration/aaaa1111-0000-4000-8000-000000000001"), "heard once, never bought twice");
    }

    // §D: a walkthrough MODULE is two scenes — an Explanation and the Action it opens — and the edge keeps the pair honest.
    [Test]
    public async Task A_module_is_checked_as_a_pair_and_every_refusal_names_the_scene_and_the_fix()
    {
        var reader = new Tests.Fakes.FakeDataReader();
        const string tenant = "t1"; const string pid = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f"; const string capture = "asset://capture/a1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5d";
        reader.Assets.Add(new Contracts.Model.Composing.AssetDto { Id = capture, TenantId = tenant, ProjectId = pid, Kind = "capture", Status = "ready", DurationSeconds = 20,
            StepsJson = "[{\"index\":0,\"kind\":\"navigate\",\"atMs\":0},{\"index\":1,\"kind\":\"click\",\"text\":\"Key metrics\",\"atMs\":5200,\"box\":{\"x\":10,\"y\":10,\"width\":100,\"height\":20}}]" });
        CloudEventData.CloudEventRequest Ce(params object[] scenes) => new() { Data = System.Text.Json.Nodes.JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(new
        { CorrelationId = "6dcde0d6-039d-4b7e-8b81-fc284261c80d", TenantId = tenant, ProjectId = pid, CaptureId = capture, Scenes = scenes }))!.AsObject() };
        object Explanation(object? outMs = null, string? narration = "Key metrics puts valuation side by side.", string? module = "key-metrics", string? caption = null, int[]? marks = null)
            => new { Title = "The tab", InMs = 4000, OutMs = outMs, Narration = narration, Caption = caption, Role = "explanation", Module = module, EmphasisSteps = marks };
        object Action(string? narration = null, string? module = "key-metrics") => new { Title = "The tab", InMs = 4000, OutMs = 7200, Narration = narration, Role = "action", Module = module };
        object Plain() => new { Title = "And back", InMs = 7200, OutMs = 14000, Narration = "The overview is one click away again." };

        // A pair that holds: the explanation's out point is the studio's, both halves begin on the same frame, and the plain scene is untouched.
        var ok = Ce(Explanation(marks: [1]), Action(), Plain());
        Assert.That(await CompositionEnricher.EnrichAsync("submit-script", ok, tenant, reader), Is.Null);
        var stamped = ((JsonObject)ok.Data!)["Scenes"]!.AsArray();
        Assert.That(stamped[0]!["OutMs"]!.GetValue<int>(), Is.EqualTo(4500), "an Explanation is one still frame at InMs: the studio sets its out point");
        Assert.That((stamped[1]!["InMs"]!.GetValue<int>(), stamped[1]!["OutMs"]!.GetValue<int>()), Is.EqualTo((4000, 7200)), "the Action begins on the SAME frame the still shows");

        // Every way a pair can fail, in words, naming the scene and what to do.
        Assert.That(await CompositionEnricher.EnrichAsync("submit-script", Ce(Explanation(), Action(narration: "And we click it."), Plain()), tenant, reader),
            Does.Contain("Scene 2 is the Action of module 'key-metrics'").And.Contain("carries no words"));
        Assert.That(await CompositionEnricher.EnrichAsync("submit-script", Ce(Explanation(outMs: 9000), Action(), Plain()), tenant, reader),
            Does.Contain("Scene 1 is an Explanation").And.Contain("leave OutMs out"));
        Assert.That(await CompositionEnricher.EnrichAsync("submit-script", Ce(Action(), Plain()), tenant, reader),
            Does.Contain("Scene 1 is the Action of module 'key-metrics', which has no Explanation"));
        // Something between the two halves: the scenes must not overlap either, so this is said with times that leave room.
        Assert.That(await CompositionEnricher.EnrichAsync("submit-script",
            Ce(Explanation(), new { Title = "In between", InMs = 4500, OutMs = 7000, Narration = "Something else entirely." }, new { Title = "The tab", InMs = 7000, OutMs = 9000, Narration = (string?)null, Role = "action", Module = "key-metrics" }), tenant, reader),
            Does.Contain("The action follows its explanation immediately"));
        Assert.That(await CompositionEnricher.EnrichAsync("submit-script", Ce(Explanation(), Explanation(), Action()), tenant, reader),
            Does.Contain("has 2 Explanations"));
        Assert.That(await CompositionEnricher.EnrichAsync("submit-script", Ce(Explanation(module: null), Plain()), tenant, reader),
            Does.Contain("names no Module"));
        Assert.That(await CompositionEnricher.EnrichAsync("submit-script", Ce(new { Title = "x", InMs = 0, OutMs = 3000, Narration = "Words.", Module = "key-metrics" }, Plain()), tenant, reader),
            Does.Contain("names Module 'key-metrics' but no Role"));

        // An Explanation highlights what its ACTION operates: the click happens in the scene after it, so its own single frame cannot contain it.
        Assert.That(await CompositionEnricher.EnrichAsync("submit-script", Ce(Explanation(marks: [1]), Plain()), tenant, reader),
            Does.Contain("outside its Action"), "an explanation with no action of its own has no window to mark in");
        // A module is BOTH halves, and they begin on the SAME frame.
        Assert.That(await CompositionEnricher.EnrichAsync("submit-script", Ce(Explanation(), Plain()), tenant, reader),
            Does.Contain("which has no Action").And.Contain("leave it a plain scene"));
        Assert.That(await CompositionEnricher.EnrichAsync("submit-script",
            Ce(Explanation(), new { Title = "The tab", InMs = 4600, OutMs = 7200, Narration = (string?)null, Role = "action", Module = "key-metrics" }, Plain()), tenant, reader),
            Does.Contain("Both halves begin on the SAME frame"), "a still from one moment over a click from another shows a UI state the action never opened on");

        // The walkthrough-modules recipe tells an agent to send draft-script Pattern "modules": the schema must take it, or the
        // advertised workflow is refused before the writer ever sees it.
        var draft = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(RealSchemaProvider.SchemasDir(), "draft-script", "1.0", "schema.json")))!;
        Assert.That(draft["properties"]!["Pattern"], Is.Not.Null);
        Assert.That(draft["additionalProperties"]!.GetValue<bool>(), Is.False, "which is why it has to be declared");
    }

    // §D on the render: the composition carries the role and the caption, and get-script reads a module back as one learning step.
    [Test]
    public async Task The_render_is_told_which_half_each_scene_is_and_get_script_reads_a_module_back_as_one_step()
    {
        var reader = new Tests.Fakes.FakeDataReader();
        const string tenant = "t1"; const string pid = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f"; const string sid = "6dcde0d6-039d-4b7e-8b81-fc284261c80d";
        reader.Scripts.Add(new Contracts.Model.Writing.ScriptDto { Id = sid, TenantId = tenant, ProjectId = pid, Status = "ready", Language = "en", Scenes =
            [new Contracts.Model.Writing.SceneDto { Index = 0, Title = "The tab", Narration = "Write to support at example dot com.", Caption = "Write to support@example.com.", InMs = 4000, OutMs = 4500, Role = "explanation", Module = "key-metrics" },
             new Contracts.Model.Writing.SceneDto { Index = 1, Title = "The tab", Narration = "", InMs = 4000, OutMs = 7200, Role = "action", Module = "key-metrics" }] });

        var endpoint = new QueryEndpoint(); Services.Queries.ScriptQueries.RegisterWith(endpoint, reader);
        var wire = System.Text.Json.JsonSerializer.SerializeToNode((await endpoint.ExecuteAsync(tenant, "get-script", new Dictionary<string, string?> { ["scriptId"] = sid })).Data)!;
        var modules = wire["modules"]!.AsArray();
        Assert.That(modules, Has.Count.EqualTo(1), "the production page shows a module as ONE learning step");
        Assert.That((modules[0]!["key"]!.GetValue<string>(), modules[0]!["explanation"]!.GetValue<int>(), modules[0]!["action"]!.GetValue<int>()), Is.EqualTo(("key-metrics", 0, 1)));
        Assert.That(wire["scenes"]![0]!["caption"]!.GetValue<string>(), Is.EqualTo("Write to support@example.com."), "and the scenes are still both there, in playing order");
        Assert.That(wire["scenes"]![1]!["role"]!.GetValue<string>(), Is.EqualTo("action"));
    }

    // Synion.Docs#83, slice C: a script being written carries draft-script's handling, as an asset does; a listed one that ended leaves out its steps.
    [Test]
    public async Task A_script_being_written_carries_its_handling_and_a_listed_one_that_ended_leaves_out_its_steps()
    {
        var reader = new Tests.Fakes.FakeDataReader();
        const string tenant = "t1"; const string pid = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f"; const string sid = "6dcde0d6-039d-4b7e-8b81-fc284261c80e";
        reader.Scripts.Add(new Contracts.Model.Writing.ScriptDto { Id = sid, TenantId = tenant, ProjectId = pid, Status = "pending", Language = "en",
            HandlingJson = """{"Command":"draft-script","Status":"running","StartedAt":"2026-10-15T18:00:00Z","Steps":[{"Event":"ScriptRequestedV1","At":"2026-10-15T18:00:00Z"}],"Estimate":{"At":"2026-10-15T18:00:00Z","Runs":3,"TypicalSeconds":18,"UpToSeconds":25,"RemainingSeconds":18,"Longer":false}}""" });
        var endpoint = new QueryEndpoint(); Services.Queries.ScriptQueries.RegisterWith(endpoint, reader);
        var wire = System.Text.Json.JsonSerializer.SerializeToNode((await endpoint.ExecuteAsync(tenant, "get-script", new Dictionary<string, string?> { ["scriptId"] = sid })).Data)!;
        var h = wire["handling"]!;
        Assert.That((h["command"]!.GetValue<string>(), h["status"]!.GetValue<string>(), h["estimate"]!["remainingSeconds"]!.GetValue<int>()), Is.EqualTo(("draft-script", "running", 18)));
        Assert.That(h["steps"]!.AsArray().Single()!["event"]!.GetValue<string>(), Is.EqualTo("ScriptRequestedV1"));

        reader.Scripts[0].Handling = null;
        reader.Scripts[0].HandlingJson = """{"Command":"draft-script","Status":"completed","StartedAt":"2026-10-15T18:00:00Z","EndedAt":"2026-10-15T18:00:18Z","Steps":[{"Event":"ScriptRequestedV1","At":"2026-10-15T18:00:00Z"},{"Event":"ScriptDraftedV1","At":"2026-10-15T18:00:18Z"}]}""";
        var listed = System.Text.Json.JsonSerializer.SerializeToNode((await endpoint.ExecuteAsync(tenant, "list-scripts", new Dictionary<string, string?> { ["projectId"] = pid })).Data)!;
        var ended = listed["scripts"]![0]!["handling"]!;
        Assert.That((ended["status"]!.GetValue<string>(), ended["steps"]), Is.EqualTo(("completed", (System.Text.Json.Nodes.JsonNode?)null)), "a list keeps no steps of what ended");
    }

    // Sudio.Docs#115: a script carries its newest voice take, a step per scene, apart from the writer's handling; none before one.
    [Test]
    public async Task A_script_being_voiced_carries_its_take_and_a_listed_one_that_ended_leaves_out_its_steps()
    {
        var reader = new Tests.Fakes.FakeDataReader();
        const string tenant = "t1"; const string pid = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f"; const string sid = "6dcde0d6-039d-4b7e-8b81-fc284261c80e"; const string take = "0b5e1c7a-2d4f-4e6b-9a8c-1f3e5d7b9c2a";
        reader.Scripts.Add(new Contracts.Model.Writing.ScriptDto { Id = sid, TenantId = tenant, ProjectId = pid, Status = "ready", Language = "en" });
        var endpoint = new QueryEndpoint(); Services.Queries.ScriptQueries.RegisterWith(endpoint, reader);
        async Task<System.Text.Json.Nodes.JsonNode> Read(string query, string key, string value) =>
            System.Text.Json.JsonSerializer.SerializeToNode((await endpoint.ExecuteAsync(tenant, query, new Dictionary<string, string?> { [key] = value })).Data)!;
        Assert.That((await Read("get-script", "scriptId", sid))["take"], Is.Null, "never voiced: no take");

        reader.Scripts[0].TakeId = take;
        reader.Scripts[0].TakeHandlingJson = """{"Command":"narrate-script","Status":"running","StartedAt":"2026-10-15T18:00:00Z","Steps":[{"Event":"NarrationRequestedV1","At":"2026-10-15T18:00:00Z"},{"Event":"SceneNarratedV1","At":"2026-10-15T18:00:04Z","Index":0}],"Estimate":{"At":"2026-10-15T18:00:04Z","Runs":2,"TypicalSeconds":12,"UpToSeconds":15,"RemainingSeconds":8,"Longer":false}}""";
        var running = (await Read("get-script", "scriptId", sid))["take"]!;
        Assert.That((running["narrationId"]!.GetValue<string>(), running["handling"]!["command"]!.GetValue<string>(), running["handling"]!["estimate"]!["remainingSeconds"]!.GetValue<int>()), Is.EqualTo((take, "narrate-script", 8)));
        Assert.That(running["handling"]!["steps"]!.AsArray().Last()!["index"]!.GetValue<int>(), Is.EqualTo(0), "a step per scene, by its index");
        Assert.That((await Read("get-script", "scriptId", sid))["handling"], Is.Null, "apart from the writer's handling");

        reader.Scripts[0].TakeHandling = null;
        reader.Scripts[0].TakeHandlingJson = """{"Command":"narrate-script","Status":"completed","StartedAt":"2026-10-15T18:00:00Z","EndedAt":"2026-10-15T18:00:12Z","Steps":[{"Event":"NarrationRequestedV1","At":"2026-10-15T18:00:00Z"},{"Event":"SceneNarratedV1","At":"2026-10-15T18:00:12Z","Index":0}]}""";
        var ended = (await Read("list-scripts", "projectId", pid))["scripts"]![0]!["take"]!["handling"]!;
        Assert.That((ended["status"]!.GetValue<string>(), ended["steps"]), Is.EqualTo(("completed", (System.Text.Json.Nodes.JsonNode?)null)), "a list keeps no steps of what ended");
    }

    [Test]
    public void A_publication_on_its_way_carries_its_handling()
    {
        var wire = System.Text.Json.JsonSerializer.SerializeToNode(Services.Queries.PublicationQueries.ToWire(new Contracts.Model.Publishing.PublicationDto
        {
            Id = "p1", Status = "pending",
            HandlingJson = """{"Command":"publish-to-youtube","Status":"running","StartedAt":"2026-10-15T18:00:00Z","Steps":[{"Event":"PublicationRequestedV1","At":"2026-10-15T18:00:00Z"}],"Estimate":{"At":"2026-10-15T18:00:00Z","Runs":2,"TypicalSeconds":40,"UpToSeconds":60,"RemainingSeconds":40,"Longer":false}}"""
        }))!;
        Assert.That((wire["handling"]!["command"]!.GetValue<string>(), wire["handling"]!["estimate"]!["remainingSeconds"]!.GetValue<int>()), Is.EqualTo(("publish-to-youtube", 40)));
        Assert.That(System.Text.Json.JsonSerializer.SerializeToNode(Services.Queries.PublicationQueries.ToWire(new Contracts.Model.Publishing.PublicationDto { Id = "p0" }))!["handling"], Is.Null, "one from before it has none");
    }

    // Sudio.Docs#66: the default project is the account's and active, read as sent; none clears it with no read.
    [Test]
    public async Task A_default_project_must_be_an_active_project_of_the_account()
    {
        const string tenant = "t1", active = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f", archived = "4f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f";
        var reader = new Tests.Fakes.FakeDataReader();
        reader.Projects.Add(new Contracts.Model.Composing.ProjectDto { Id = active, TenantId = tenant, Name = "Acme Cloud", Status = "active" });
        reader.Projects.Add(new Contracts.Model.Composing.ProjectDto { Id = archived, TenantId = tenant, Name = "Old", Status = "archived" });
        CloudEventRequest Ce(string? projectId) => new() { Data = new JsonObject { ["TenantId"] = tenant, ["ProjectId"] = projectId } };
        Assert.That(await Services.CompositionEnricher.EnrichAsync("set-default-project", Ce(active), tenant, reader), Is.Null);
        Assert.That(await Services.CompositionEnricher.EnrichAsync("set-default-project", Ce(null), tenant, reader), Is.Null, "none clears it");
        Assert.That(await Services.CompositionEnricher.EnrichAsync("set-default-project", Ce(archived), tenant, reader), Does.Contain("archived").And.Contain("cannot be the default"));
        Assert.That(await Services.CompositionEnricher.EnrichAsync("set-default-project", Ce("5f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f"), tenant, reader), Does.Contain("no project of this account").And.Contain("list-projects"));
        Assert.That(await Services.CompositionEnricher.EnrichAsync("set-default-project", Ce(active.ToUpperInvariant()), tenant, reader), Does.Contain("no project of this account"), "a project's id is case-exact");

        // "New project, every time": start-project forwarded a moment ago, its project not read yet; the default waits for it, once.
        var fresh = "7f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f";
        var expectations = new Services.CompositionExpectations();
        await expectations.ForwardingAsync("start-project", new CloudEventRequest { Data = new JsonObject { ["CorrelationId"] = fresh, ["TenantId"] = tenant, ["Name"] = "New" } }, tenant, reader);
        var settings = new Contracts.Model.AppSettings { Rendering = new Contracts.Model.RenderingSettings { SettleMs = 2000, SettlePollMs = 50 } };
        var lands = Task.Run(async () => { await Task.Delay(200); reader.Projects.Add(new Contracts.Model.Composing.ProjectDto { Id = fresh, TenantId = tenant, Name = "New", Status = "active" }); });
        Assert.That(await Services.CompositionEnricher.EnrichAsync("set-default-project", Ce(fresh), tenant, reader, settings, expectations), Is.Null, "the project started a moment ago is waited for");
        await lands;
    }

    [Test]
    public async Task The_guided_start_asks_the_project_first_and_skips_it_for_the_accounts_default()
    {
        const string tenant = "t1", acme = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f";
        var reader = new Tests.Fakes.FakeDataReader { FakeUserProfile = new Contracts.Model.Accounting.UserProfile { Id = tenant, LicenseName = "Beta" } };
        reader.Projects.Add(new Contracts.Model.Composing.ProjectDto { Id = acme, TenantId = tenant, Name = "Acme Cloud", Status = "active" });
        reader.Projects.Add(new Contracts.Model.Composing.ProjectDto { Id = "6f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f", TenantId = tenant, Name = "Zoho Desk", Status = "active" });
        var endpoint = new QueryEndpoint(); Services.Queries.WelcomeQueries.RegisterWith(endpoint, reader);
        async Task<System.Text.Json.Nodes.JsonNode> Project() =>
            System.Text.Json.JsonSerializer.SerializeToNode((await endpoint.ExecuteAsync(tenant, "tutorial-wizard", new Dictionary<string, string?>())).Data)!["questions"]![0]!;

        var asked = await Project();
        Assert.That(asked["id"]!.GetValue<string>(), Is.EqualTo("project"));
        Assert.That(asked["options"]!.AsArray().Select(o => o!.GetValue<string>()), Is.EquivalentTo(new[] { "Acme Cloud", "Zoho Desk", "New project" }));
        Assert.That(asked["fills"]!.GetValue<string>(), Does.Contain("set-default-project"), "the offer to use it every time");

        reader.FakeUserProfile.DefaultProjectId = acme;
        var wizard = System.Text.Json.JsonSerializer.SerializeToNode((await endpoint.ExecuteAsync(tenant, "tutorial-wizard", new Dictionary<string, string?>())).Data)!;
        Assert.That(wizard["questions"]![0]!["id"]!.GetValue<string>(), Is.EqualTo("page"), "the default is not a question at all: nothing to confirm");
        var answered = wizard["answered"]!.AsArray().Single()!;
        Assert.That((answered["id"]!.GetValue<string>(), answered["answer"]!.GetValue<string>(), answered["projectId"]!.GetValue<string>()), Is.EqualTo(("project", "Acme Cloud", acme)));
        Assert.That(answered["note"]!.GetValue<string>(), Does.Contain("names another platform").And.Contain("list-projects").And.Contain("start-project"), "a platform named in the request still wins, in its project or a new one");

        reader.Projects[0].Status = "archived";
        Assert.That((await Project())["id"]!.GetValue<string>(), Is.EqualTo("project"), "a default archived since is none: the guided start asks again");
    }

    // The scene ceiling lives in four places and they drift apart silently: revise-scene's SceneIndex maximum sat at 19 from
    // 2026-09-17 until 2026-09-22, so scenes 20..119 of a 120-scene script could not be revised at all. This test is the alarm.
    [Test]
    public void The_scene_ceiling_is_the_same_number_wherever_it_is_written()
    {
        var dir = RealSchemaProvider.SchemasDir();
        System.Text.Json.Nodes.JsonNode Schema(string name) => System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(dir, name, "1.0", "schema.json")))!;
        var max = Schema("submit-script")["properties"]!["Scenes"]!["maxItems"]!.GetValue<int>();
        Assert.That(max, Is.EqualTo(240), "the ScreenWriter's Scripts.MaxScenes and the Generator's Narrations.MaxScenes are this number too, and the Renderer's Timeline.MaxScenes is above it");
        Assert.That(Schema("revise-scene")["properties"]!["SceneIndex"]!["maximum"]!.GetValue<int>(), Is.EqualTo(max - 1),
            "every scene a script may hold must be revisable: the last index is one below the ceiling");
    }

    // 2026-09-22 (owner): THE VOICE HIERARCHY — scene > take > production > account > the studio's. Resolved per scene at the edge, refused by level.
    [Test]
    public async Task Each_scene_speaks_with_the_finest_grain_that_says_so_and_a_refusal_names_the_level()
    {
        var reader = new Tests.Fakes.FakeDataReader();
        const string tenant = "t1"; const string pid = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f"; const string sid = "6dcde0d6-039d-4b7e-8b81-fc284261c80d"; const string prod = "5c1d9e2a-7b3f-4a8c-9d0e-1f2a3b4c5d6e";
        var settings = new AppSettings { Voices = [new VoiceEntry { Id = "neutral", Use = "x" }, new VoiceEntry { Id = "warm", Use = "x" }, new VoiceEntry { Id = "deep", Use = "x" }] };
        reader.Scripts.Add(new Contracts.Model.Writing.ScriptDto { Id = sid, TenantId = tenant, ProjectId = pid, Status = "ready", Language = "en", Scenes =
            [new Contracts.Model.Writing.SceneDto { Index = 0, Narration = "Scene says George.", InMs = 0, OutMs = 3000, Profile = "george-uk" },
             new Contracts.Model.Writing.SceneDto { Index = 1, Narration = "Scene says deep.", InMs = 3000, OutMs = 6000, Voice = "deep" },
             new Contracts.Model.Writing.SceneDto { Index = 2, Narration = "Scene says nothing.", InMs = 6000, OutMs = 9000 }] });
        reader.Productions.Add(new Contracts.Model.Composing.ProductionDto { Id = prod, TenantId = tenant, ProjectId = pid, Status = "draft", Voice = "warm" });
        var george = new Contracts.Model.Accounting.VoiceProfileDto { Key = "george-uk", Name = "George", Provider = "elevenlabs", VoiceId = "JBFq", ModelId = "eleven_multilingual_v2", Status = "approved" };
        var alan = new Contracts.Model.Accounting.VoiceProfileDto { Key = "alan", Name = "Alan", Provider = "openai", VoiceId = "onyx", Status = "approved" };
        reader.FakeUserProfile!.VoiceProfiles = new() { ["george-uk"] = george, ["alan"] = alan };
        reader.FakeUserProfile.ModelProviderKeys = new() { ["elevenlabs"] = new Contracts.Model.Accounting.ModelProviderKeyDto { Ciphertext = "AAAAcipher", Hint = "GEOR" } };
        reader.FakeUserProfile.DefaultVoiceProfile = "alan";
        CloudEventData.CloudEventRequest Ce(string? takeVoice = null, string? takeProfile = null, string? production = prod) => new() { Data = new JsonObject { ["CorrelationId"] = "9a1b2c3d-4e5f-4a6b-8c7d-0e1f2a3b4c5d", ["TenantId"] = tenant, ["ProjectId"] = pid, ["ScriptId"] = sid, ["ProductionId"] = production, ["Voice"] = takeVoice, ["Profile"] = takeProfile } };
        static (string? voice, string? profile) Of(JsonNode s) => (s["Voice"]?.GetValue<string>(), s["VoiceProfile"]?["Key"]?.GetValue<string>());

        // Nothing on the take: scene > production > (account never reached: the production says).
        var a = Ce(); Assert.That(await CompositionEnricher.EnrichAsync("narrate-script", a, tenant, reader, settings), Is.Null);
        var sa = ((JsonObject)a.Data!)["Script"]!["Scenes"]!.AsArray();
        Assert.That(sa.Select(s => Of(s!)), Is.EqualTo(new[] { ((string?)null, (string?)"george-uk"), ("deep", null), ("warm", null) }), "the scene's profile, the scene's voice, then the production's voice for the scene that says nothing");
        // The take says a voice: it sits between the scene and the production.
        var b = Ce(takeVoice: "neutral"); Assert.That(await CompositionEnricher.EnrichAsync("narrate-script", b, tenant, reader, settings), Is.Null);
        Assert.That(Of(((JsonObject)b.Data!)["Script"]!["Scenes"]!.AsArray()[2]!), Is.EqualTo(((string?)"neutral", (string?)null)), "scene > take > production");
        // No production named: the account's default speaks for the scene that says nothing.
        var c = Ce(production: null); Assert.That(await CompositionEnricher.EnrichAsync("narrate-script", c, tenant, reader, settings), Is.Null);
        Assert.That(Of(((JsonObject)c.Data!)["Script"]!["Scenes"]!.AsArray()[2]!), Is.EqualTo(((string?)null, (string?)"alan")), "the account's default profile, stamped whole");
        // Nothing anywhere: the studio's voice.
        reader.FakeUserProfile.DefaultVoiceProfile = null;
        var d = Ce(production: null); Assert.That(await CompositionEnricher.EnrichAsync("narrate-script", d, tenant, reader, settings), Is.Null);
        Assert.That(Of(((JsonObject)d.Data!)["Script"]!["Scenes"]!.AsArray()[2]!), Is.EqualTo(((string?)"neutral", (string?)null)));

        // A refusal names the LEVEL the decision came from.
        george.Status = "draft";
        Assert.That(await CompositionEnricher.EnrichAsync("narrate-script", Ce(), tenant, reader, settings), Does.StartWith("Scene 0's own voice names voice profile 'george-uk', which is a draft"));
        george.Status = "approved"; reader.FakeUserProfile.ModelProviderKeys = [];
        Assert.That(await CompositionEnricher.EnrichAsync("narrate-script", Ce(), tenant, reader, settings), Does.Contain("Scene 0's own voice").And.Contain("no ElevenLabs key"));
        reader.FakeUserProfile.ModelProviderKeys = new() { ["elevenlabs"] = new Contracts.Model.Accounting.ModelProviderKeyDto { Ciphertext = "AAAAcipher", Hint = "GEOR" } };
        reader.Productions[0].Voice = "morgan-freeman";
        Assert.That(await CompositionEnricher.EnrichAsync("narrate-script", Ce(), tenant, reader, settings), Does.StartWith("The production's choose-voice names 'morgan-freeman', which is not one of the studio's voices"));
        reader.Productions[0].Voice = "warm";
        Assert.That(await CompositionEnricher.EnrichAsync("narrate-script", Ce(production: "9c3a7f4e-5d6b-4e8f-a0b1-2c3d4e5f6a7b"), tenant, reader, settings), Does.Contain("No production"));

        // The plan resolves the same way and says the level.
        var endpoint = new QueryEndpoint(); Services.Queries.NarrationQueries.RegisterWith(endpoint, reader, settings);
        var wire = JsonSerializer.SerializeToNode((await endpoint.ExecuteAsync(tenant, "plan-narration", new Dictionary<string, string?> { ["scriptId"] = sid, ["productionId"] = prod })).Data)!;
        Assert.That(wire["scenes"]!.AsArray().Select(s => (s!["voiceLevel"]!.GetValue<string>(), s["profile"]?.GetValue<string>(), s["voice"]?.GetValue<string>())), Is.EqualTo(new[] { ("scene", (string?)"george-uk", (string?)null), ("scene", null, "deep"), ("production", null, "warm") }));
        Assert.That(wire["provider"]!.GetValue<string>(), Is.EqualTo("elevenlabs,openai"), "a take may speak through two providers");
        var refused = await endpoint.ExecuteAsync(tenant, "plan-narration", new Dictionary<string, string?> { ["scriptId"] = sid, ["profile"] = "nobody" });
        Assert.That(refused.ErrorCode, Is.EqualTo("PROFILE_NOT_FOUND"), "the code stays fine-grained; the message names the level (this take)");
    }

    [Test]
    public async Task A_take_that_names_a_profile_gets_it_stamped_whole_when_approved_and_keyed_and_is_refused_by_name_otherwise()
    {
        var reader = new Tests.Fakes.FakeDataReader();
        const string tenant = "t1"; const string pid = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f"; const string sid = "6dcde0d6-039d-4b7e-8b81-fc284261c80d";
        reader.Scripts.Add(new Contracts.Model.Writing.ScriptDto { Id = sid, TenantId = tenant, ProjectId = pid, Status = "ready", Language = "en", Scenes = [new Contracts.Model.Writing.SceneDto { Index = 0, Narration = "One.", InMs = 0, OutMs = 3000 }] });
        var settings = new AppSettings { Voices = [new VoiceEntry { Id = "neutral", Use = "the default" }] };
        CloudEventData.CloudEventRequest Ce(string? profile, string? voice = null) => new() { Data = new JsonObject { ["CorrelationId"] = "9a1b2c3d-4e5f-4a6b-8c7d-0e1f2a3b4c5d", ["TenantId"] = tenant, ["ProjectId"] = pid, ["ScriptId"] = sid, ["Profile"] = profile, ["Voice"] = voice,
            ["VoiceProfile"] = new JsonObject { ["Provider"] = "elevenlabs", ["VoiceId"] = "smuggled" } } };

        Assert.That(await CompositionEnricher.EnrichAsync("narrate-script", Ce("george-uk"), tenant, reader, settings), Does.StartWith("This take's Profile/Voice names voice profile 'george-uk'").And.Contain("set-voice-profile"), "the refusal names the level of the hierarchy the profile came from");
        var george = new Contracts.Model.Accounting.VoiceProfileDto { Key = "george-uk", Name = "George", Provider = "elevenlabs", VoiceId = "JBFqnCBsd6RMkjVDRZzb", ModelId = "eleven_multilingual_v2", OutputFormat = "mp3_44100_128", Settings = new() { ["stability"] = "0.82", ["speed"] = "0.94" }, Status = "draft" };
        reader.FakeUserProfile!.VoiceProfiles = new() { ["george-uk"] = george };
        Assert.That(await CompositionEnricher.EnrichAsync("narrate-script", Ce("george-uk"), tenant, reader, settings), Does.Contain("is a draft").And.Contain("approve-voice-profile"), "the agent approves on the person's word: the refusal names the command, not a page");
        george.Status = "approved";
        Assert.That(await CompositionEnricher.EnrichAsync("narrate-script", Ce("george-uk"), tenant, reader, settings), Does.Contain("no ElevenLabs key").And.Contain("set-model-provider-key"), "approved but the provider's key is not connected: refused, nothing billed");
        reader.FakeUserProfile.ModelProviderKeys = new() { ["elevenlabs"] = new Contracts.Model.Accounting.ModelProviderKeyDto { Ciphertext = "AAAAcipher", Hint = "GEOR" } };

        var ok = Ce("GEORGE-UK", voice: "morgan-freeman");
        Assert.That(await CompositionEnricher.EnrichAsync("narrate-script", ok, tenant, reader, settings), Is.Null, "approved and keyed: accepted; with a profile the Sudio voice name is a label and is not checked");
        var stamped = ((JsonObject)ok.Data!)["VoiceProfile"]!.AsObject();
        Assert.That((stamped["Key"]!.GetValue<string>(), stamped["Provider"]!.GetValue<string>(), stamped["VoiceId"]!.GetValue<string>(), stamped["ModelId"]!.GetValue<string>(), stamped["Settings"]!["stability"]!.GetValue<string>()),
            Is.EqualTo(("george-uk", "elevenlabs", "JBFqnCBsd6RMkjVDRZzb", "eleven_multilingual_v2", "0.82")), "the account's profile, whole — never the caller's smuggled one");
        Assert.That(((JsonObject)ok.Data!)["ModelProviderKeys"]!["elevenlabs"]!.GetValue<string>(), Is.EqualTo("AAAAcipher"), "the provider's key rides encrypted beside it");

        var plain = Ce(null, voice: "neutral");
        Assert.That(await CompositionEnricher.EnrichAsync("narrate-script", plain, tenant, reader, settings), Is.Null);
        Assert.That(((JsonObject)plain.Data!).ContainsKey("VoiceProfile"), Is.False, "no profile named: the smuggled one is wiped, a Sudio voice speaks");
        Assert.That(await CompositionEnricher.EnrichAsync("narrate-script", Ce(null, voice: "morgan-freeman"), tenant, reader, settings), Does.Contain("not one of the studio's voices"), "without a profile the voice name is checked as before");

        var wire = JsonSerializer.SerializeToNode(Services.Queries.TenantProfileQueries.VoiceProfilesToWire(reader.FakeUserProfile))!.AsArray();
        Assert.That((wire[0]!["key"]!.GetValue<string>(), wire[0]!["usable"]!.GetValue<bool>(), wire[0]!["settings"]!["speed"]!.GetValue<string>()), Is.EqualTo(("george-uk", true, "0.94")));
        reader.FakeUserProfile.ModelProviderKeys = [];
        Assert.That(JsonSerializer.SerializeToNode(Services.Queries.TenantProfileQueries.VoiceProfilesToWire(reader.FakeUserProfile))!.AsArray()[0]!["usable"]!.GetValue<bool>(), Is.False, "approved but unkeyed is not usable yet");
        // "What voices are there?" — the whole answer in one query (owner, 2026-09-22): the Synion voices always, ElevenLabs as an option, the profiles.
        var endpoint = new QueryEndpoint(); Services.Queries.TenantProfileQueries.RegisterWith(endpoint, reader, settings);
        var whole = JsonSerializer.SerializeToNode((await endpoint.ExecuteAsync(tenant, "list-voice-profiles", new Dictionary<string, string?>())).Data)!;
        Assert.That(whole["voices"]!.AsArray().Select(v => (v!["id"]!.GetValue<string>(), v["available"]!.GetValue<bool>())), Is.EqualTo(new[] { ("neutral", true) }), "the Sudio voices, always available");
        Assert.That(whole["guidance"]!.GetValue<string>(), Does.Contain("always available").And.Contain("ElevenLabs is available as an option once").And.Contain("one-line file").And.Not.Contain("paste"), "no key yet: the way to connect it, without the chat");
        reader.FakeUserProfile.ModelProviderKeys = new() { ["elevenlabs"] = new Contracts.Model.Accounting.ModelProviderKeyDto { Ciphertext = "AAAAcipher", Hint = "GEOR" } };
        whole = JsonSerializer.SerializeToNode((await endpoint.ExecuteAsync(tenant, "list-voice-profiles", new Dictionary<string, string?>())).Data)!;
        Assert.That(whole["guidance"]!.GetValue<string>(), Does.Contain("key is connected").And.Contain("1 approved voice profile"));
        Assert.That(whole.ToJsonString(), Does.Not.Contain("cipher"));
        reader.FakeUserProfile.ModelProviderKeys = [];
        var providers = JsonSerializer.SerializeToNode(SpeechProviders.ToWire(reader.FakeUserProfile))!.AsArray();
        Assert.That(providers.Select(p => (p!["id"]!.GetValue<string>(), p["keyRequired"]!.GetValue<bool>(), p["keyConfigured"]!.GetValue<bool>())), Is.EqualTo(new[] { ("elevenlabs", true, false), ("openai", false, false) }));
        Assert.That(providers.ToJsonString(), Does.Not.Contain("cipher"));
    }

    [Test]
    public async Task A_voice_the_studio_does_not_have_is_refused_in_words_before_any_store_is_read()
    {
        var reader = new Tests.Fakes.FakeDataReader();   // deliberately empty: the voice is answered without it
        const string tenant = "t1"; const string pid = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f";
        var settings = new AppSettings { Voices = [new VoiceEntry { Id = "neutral", Use = "the default" }, new VoiceEntry { Id = "storyteller", Use = "a narrative cut" }] };
        CloudEventData.CloudEventRequest Ce(string? voice) => new()
        {
            Data = new System.Text.Json.Nodes.JsonObject
            {
                ["CorrelationId"] = "9a1b2c3d-4e5f-4a6b-8c7d-0e1f2a3b4c5d", ["TenantId"] = tenant, ["ProjectId"] = pid,
                ["ScriptId"] = "6dcde0d6-039d-4b7e-8b81-fc284261c80d", ["Voice"] = voice
            }
        };

        var refusal = await Services.CompositionEnricher.EnrichAsync("narrate-script", Ce("morgan-freeman"), tenant, reader, settings);
        Assert.That(refusal, Does.Contain("'morgan-freeman' is not one of the studio's voices").And.Contain("storyteller — a narrative cut"),
            "the agent is told what it can have, not that its payload failed a schema");

        Assert.That(await Services.CompositionEnricher.EnrichAsync("narrate-script", Ce("STORYTELLER"), tenant, reader, settings),
            Does.Not.Contain("voices"), "a voice the catalogue offers passes the voice gate, whatever its case");
        Assert.That(await Services.CompositionEnricher.EnrichAsync("narrate-script", Ce(null), tenant, reader, settings),
            Does.Not.Contain("voices"), "no voice said means the default, not a refusal");
    }

    [Test]
    public void The_shipped_voice_document_is_readable_and_keeps_the_four_the_read_model_already_records()
    {
        var path = Path.Combine(Path.GetDirectoryName(RealSchemaProvider.SchemasDir())!, "voices.json");
        Assert.That(File.Exists(path), Is.True, $"the catalogue document ships with the edge: {path}");
        var configured = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(path)).GetProperty("Voices")
            .EnumerateArray().Select(v => new VoiceEntry { Id = v.GetProperty("Id").GetString()!, Use = v.GetProperty("Use").GetString()! }).ToList();
        var ids = Voices.Ids(configured);
        Assert.That(ids, Is.SupersetOf(new[] { "neutral", "warm", "bright", "deep" }),
            "an id is what every narration in the read model records: the four are kept for good");
        Assert.That(ids, Has.Count.EqualTo(ids.Distinct().Count()), "no id twice");
        Assert.That(configured.All(v => v.Use.Length > 0), Is.True, "every voice says what it is for; that sentence is what an agent chooses by");
        Assert.That(Voices.Offers(configured, "NEUTRAL"), Is.True);
        Assert.That(Voices.Unknown(configured, "morgan-freeman"), Does.StartWith("'morgan-freeman' is not one of").And.Contain("neutral — "));
    }

    [Test]
    public void Every_step_names_a_real_catalogue_entry()
    {
        var commands = new RealSchemaProvider().GetAvailableSchemas().Select(s => s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var queries = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "get-tenant-profile", "get-page-context", "list-voice-profiles", "get-sample", "tutorial-wizard", "list-music", "plan-narration", "get-onboarding-info", "get-registration", "list-projects", "get-project", "list-productions", "get-production", "list-assets", "get-asset", "get-script", "list-scripts", "get-session", "list-sessions", "list-publications", "get-publication", "get-support-thread", "list-looks", "list-storyboard-styles", "get-look", "list-shares", "get-share", "list-workspaces", "list-workspace-members", "list-invitations", "list-changes", "list-presence" };

        foreach (var cmd in BestWorkflowCatalogue.WorkflowsByCommand.Keys)
            Assert.That(commands, Does.Contain(cmd), $"workflow step names unknown command '{cmd}'");
        foreach (var q in BestWorkflowCatalogue.WorkflowsByQuery.Keys)
            Assert.That(queries, Does.Contain(q), $"workflow step names unknown query '{q}'");
    }

    [Test]
    public void Cross_links_are_derived_from_the_recipes()
    {
        Assert.That(BestWorkflowCatalogue.WorkflowsByCommand["start-project"], Does.Contain("io.synion.workflows.start-a-project"));
        Assert.That(BestWorkflowCatalogue.WorkflowsByQuery["get-tenant-profile"], Does.Contain("io.synion.workflows.produce-a-tutorial"));
        Assert.That(BestWorkflowCatalogue.BuildRecipe("no-such", "http://x", WorkflowSurface.Tenant), Is.Null);
    }

    [Test]
    public void A_download_url_names_its_file_so_a_browser_saves_it_instead_of_playing_it()
    {
        Assert.That(Services.AssetFileName.For("render", "asset://render/219e990c-bc8b-4d2c-b3f2-67e6be874f36", "video/mp4"), Is.EqualTo("render-219e990c.mp4"));
        Assert.That(Services.AssetFileName.For("narration", "asset://narration/08d2be84-715a-457d-9748-b25081e90c82", "audio/wav"), Is.EqualTo("narration-08d2be84.wav"));
        Assert.That(Services.AssetFileName.For("capture", "asset://capture/40e8efe2-57fb-487b-9b9c-2d46f7e8c873", "video/webm"), Is.EqualTo("capture-40e8efe2.webm"));
        Assert.That(Services.AssetFileName.For(null, "x", null), Is.EqualTo("asset-x.bin"));
        var minter = new FakeMinter();
        Services.Queries.ProjectQueries.ToWire(new Contracts.Model.Composing.AssetDto { Id = "asset://render/219e990c-bc8b-4d2c-b3f2-67e6be874f36", Kind = "render", Status = "ready", ContentType = "video/mp4", StorageKey = "k" }, DateTime.UtcNow, minter);
        Assert.That(minter.FileNames, Is.EqualTo(new[] { "render-219e990c.mp4" }), "the wire asks the minter to name the file");
    }

    [Test]
    public void A_purged_asset_is_still_listed_but_gets_no_download_url()
    {
        var minter = new FakeMinter();
        var purged = Services.Queries.ProjectQueries.ToWire(new Contracts.Model.Composing.AssetDto { Id = "asset://render/219e990c-bc8b-4d2c-b3f2-67e6be874f36", Kind = "render", Status = "ready", ContentType = "video/mp4", StorageKey = "k", PurgedAt = DateTime.UtcNow.AddDays(-1) }, DateTime.UtcNow, minter);
        var json = System.Text.Json.JsonSerializer.Serialize(purged);
        Assert.That(json, Does.Contain("\"purgedAt\":\"").And.Contain("\"downloadUrl\":null"));
        Assert.That(minter.FileNames, Is.Empty, "nothing is minted for bytes that are gone");
    }

    private sealed class FakeMinter : Services.IAssetUrlMinter
    {
        public List<string?> FileNames { get; } = new();
        public (string Url, DateTime ExpiresAt)? MintGet(string storageKey, DateTime nowUtc, string? downloadFileName = null, TimeSpan? lifetime = null) { FileNames.Add(downloadFileName); return MintGetCore(storageKey, nowUtc); }
        private (string Url, DateTime ExpiresAt)? MintGetCore(string storageKey, DateTime nowUtc) => ($"https://store.test/{storageKey}?sig=1", nowUtc.AddMinutes(15));
    }

    // 2026-09-22: a pending upload's null uploadUrl had two readings — never minted here, or lapsed — and an agent whose PUT the
    // store refused had no word for the second and no way back but a new asset id. Now the lapse is named and the repeat is the way.
    [Test]
    public void A_pending_upload_says_when_its_url_has_lapsed_and_nothing_else_carries_the_flag()
    {
        var now = new DateTime(2026, 9, 22, 12, 0, 0, DateTimeKind.Utc);
        System.Text.Json.Nodes.JsonNode Wire(Contracts.Model.Composing.AssetDto a) => System.Text.Json.JsonSerializer.SerializeToNode(Services.Queries.ProjectQueries.ToWire(a, now))!;
        var live = new Contracts.Model.Composing.AssetDto { Id = "asset://render/1", Kind = "render", Source = "upload", Status = "pending", UploadUrl = "https://store.test/put?sig=1", UploadUrlExpiresAt = now.AddMinutes(10) };
        var lapsed = new Contracts.Model.Composing.AssetDto { Id = "asset://render/2", Kind = "render", Source = "upload", Status = "pending", UploadUrl = "https://store.test/put?sig=2", UploadUrlExpiresAt = now.AddMinutes(-1) };
        var ready = new Contracts.Model.Composing.AssetDto { Id = "asset://render/3", Kind = "render", Source = "upload", Status = "ready", StorageKey = "k" };
        var recording = new Contracts.Model.Composing.AssetDto { Id = "asset://capture/4", Kind = "capture", Source = "capturer", Status = "pending" };
        Assert.That((Wire(live)["uploadUrlExpired"]!.GetValue<bool>(), Wire(live)["uploadUrl"]!.GetValue<string>()), Is.EqualTo((false, "https://store.test/put?sig=1")));
        Assert.That((Wire(lapsed)["uploadUrlExpired"]!.GetValue<bool>(), Wire(lapsed)["uploadUrl"]), Is.EqualTo((true, (System.Text.Json.Nodes.JsonNode?)null)), "lapsed: the URL is withheld and the reason is named");
        Assert.That(Wire(ready)["uploadUrlExpired"], Is.Null, "a ready asset has no upload to speak of");
        Assert.That(Wire(recording)["uploadUrlExpired"], Is.Null, "a recording the studio makes has no URL to lapse");
    }

    [Test]
    public void A_download_url_is_minted_only_for_ready_assets_and_only_when_storage_is_configured()
    {
        var now = new DateTime(2026, 9, 6, 16, 0, 0, DateTimeKind.Utc);
        var ready = new Contracts.Model.Composing.AssetDto { Id = "asset://capture/x", Status = "ready", StorageKey = "t/p/capture/x" };
        var pending = new Contracts.Model.Composing.AssetDto { Id = "asset://capture/y", Status = "pending", StorageKey = "t/p/capture/y" };
        string? Url(object wire) => (string?)wire.GetType().GetProperty("downloadUrl")!.GetValue(wire);
        Assert.That(Url(Services.Queries.ProjectQueries.ToWire(ready, now, new FakeMinter())), Is.EqualTo("https://store.test/t/p/capture/x?sig=1"));
        Assert.That(Url(Services.Queries.ProjectQueries.ToWire(pending, now, new FakeMinter())), Is.Null);
        Assert.That(Url(Services.Queries.ProjectQueries.ToWire(ready, now, new Services.NoAssetUrlMinter())), Is.Null);
        Assert.That(Url(Services.Queries.ProjectQueries.ToWire(ready, now)), Is.Null);
        Assert.That(new Services.S3AssetUrlMinter(new Contracts.Model.ObjectStorageSettings()).MintGet("k", now), Is.Null, "no keys = no URL, never an exception");
    }

    [Test]
    public void The_render_webhook_accepts_only_its_own_hmac_token()
    {
        const string secret = "s3cret"; const string tenant = "6f2a1c4e-1111-4bbb-9ccc-000000000001"; const string render = "9a1b2c3d-4e5f-4a6b-8c7d-0e1f2a3b4c5d";
        var token = Api.Controllers.RenderWebhooksController.Token(secret, tenant, render);
        Assert.That(Api.Controllers.RenderWebhooksController.Verify(secret, tenant, render, token), Is.True);
        Assert.That(Api.Controllers.RenderWebhooksController.Verify(secret, tenant, render.ToUpperInvariant(), token), Is.True, "ids are case-insensitive");
        Assert.That(Api.Controllers.RenderWebhooksController.Verify(secret, "other-tenant", render, token), Is.False);
        Assert.That(Api.Controllers.RenderWebhooksController.Verify(secret, tenant, render, token[..^1] + "0"), Is.False);
        Assert.That(Api.Controllers.RenderWebhooksController.Verify("", tenant, render, token), Is.False, "no secret configured = nothing verifies");
        Assert.That(Api.Controllers.RenderWebhooksController.Verify(secret, tenant, "not-a-uuid", token), Is.False);
    }

    private const string Prod = "5c1d9e2a-7b3f-4a8c-9d0e-1f2a3b4c5d6e";

    [Test]
    public async Task What_the_render_draws_over_the_footage_is_copied_from_what_was_already_recorded()
    {
        var reader = new Tests.Fakes.FakeDataReader();
        const string tenant = "t1"; const string pid = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f";
        const string capture = "asset://capture/a1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5d";
        const string script = "6dcde0d6-039d-4b7e-8b81-fc284261c80d";
        CloudEventData.CloudEventRequest Ce() => new() { Data = new System.Text.Json.Nodes.JsonObject { ["CorrelationId"] = "9a1b2c3d-4e5f-4a6b-8c7d-0e1f2a3b4c5d", ["TenantId"] = tenant, ["ProjectId"] = pid, ["ProductionId"] = Prod } };

        var production = new Contracts.Model.Composing.ProductionDto { Id = Prod, TenantId = tenant, ProjectId = pid, Status = "draft", FootageAssetId = capture, Captions = true, Emphasis = true, BriefJson = Tests.Fakes.FakeDataReader.SomeBriefJson };
        reader.Productions.Add(production);
        reader.Projects.Add(new Contracts.Model.Composing.ProjectDto { Id = pid, TenantId = tenant, Status = "active", Accent = "#2563eb" });

        // Both are made from the script's scenes, so without one the agent hears why instead of getting a render that ignored it.
        var refusal = await Services.CompositionEnricher.EnrichAsync("render-production", Ce(), tenant, reader);
        Assert.That(refusal, Does.Contain("choose-script").And.Contain("set-overlays"), "a render that silently drops what was asked for is a success nobody can tell from a lie");

        reader.Scripts.Add(new Contracts.Model.Writing.ScriptDto
        {
            Id = script, TenantId = tenant, ProjectId = pid, CaptureId = capture, Status = "ready",
            Scenes =
            [
                new Contracts.Model.Writing.SceneDto { Index = 0, Title = "Open", InMs = 0, OutMs = 5000, Narration = "We open the account page." },
                new Contracts.Model.Writing.SceneDto { Index = 1, Title = "Create", InMs = 5000, OutMs = 12000, Narration = "Click Create key.", EmphasisStep = 3 }
            ]
        });
        production.ScriptId = script;

        // Marking a click needs a Synion RECORDING: an uploaded video has no steps, and that is worth saying.
        refusal = await Services.CompositionEnricher.EnrichAsync("render-production", Ce(), tenant, reader);
        Assert.That(refusal, Does.Contain("carries no steps").And.Contain("record-walkthrough").And.Contain("request-upload kind capture"), "two ways to footage with steps (2026-09-18, #9)");

        reader.Assets.Add(new Contracts.Model.Composing.AssetDto
        {
            Id = capture, TenantId = tenant, ProjectId = pid, Kind = "capture", Status = "ready", Width = 1280, Height = 720,
            Steps =
            [
                new Contracts.Model.Composing.AssetStepDto { Index = 0, Kind = "goto", AtMs = 200 },
                new Contracts.Model.Composing.AssetStepDto { Index = 3, Kind = "click", AtMs = 6200, Box = new Contracts.Model.Composing.AssetBoxDto { X = 320, Y = 180, Width = 240, Height = 48 } }
            ]
        });

        // A script kept from before the edge held scenes to the Renderer's minimum: said here, not dropped by the Renderer.
        reader.Scripts[^1].Scenes[1].OutMs = 5460;
        Assert.That(await Services.CompositionEnricher.EnrichAsync("render-production", Ce(), tenant, reader), Does.Contain("Scene 1 is 460 ms long").And.Contain("at least 500 ms"));
        reader.Scripts[^1].Scenes[1].OutMs = 12000;

        var ce = Ce();
        Assert.That(await Services.CompositionEnricher.EnrichAsync("render-production", ce, tenant, reader), Is.Null);
        var comp = (System.Text.Json.Nodes.JsonObject)((System.Text.Json.Nodes.JsonObject)ce.Data!)["Composition"]!;
        var scenes = (System.Text.Json.Nodes.JsonArray)comp["Scenes"]!;

        Assert.That(scenes[0]!["Caption"]!.GetValue<string>(), Is.EqualTo("We open the account page."), "the caption IS the scene's narration: the words heard are the words read");
        Assert.That(scenes[0]!["Emphasis"], Is.Null, "a scene the writer left unmarked has no mark");
        var mark = (System.Text.Json.Nodes.JsonObject)scenes[1]!["Emphasis"]!;
        Assert.That((mark["X"]!.GetValue<int>(), mark["Y"]!.GetValue<int>(), mark["Width"]!.GetValue<int>(), mark["AtMs"]!.GetValue<int>()), Is.EqualTo((320, 180, 240, 6200)),
            "where and when the CAPTURE recorded that click — nothing is guessed and nothing is asked of the agent");
        Assert.That(mark["Kind"]?.GetValue<string>(), Is.Not.Null.And.Not.Empty, "the step's recorded kind rides with its mark: a typed step is heard as typing (Sudio.Docs#17)");
        Assert.That((comp["SourceWidth"]!.GetValue<int>(), comp["SourceHeight"]!.GetValue<int>()), Is.EqualTo((1280, 720)), "the recording's own frame: a box is in its pixels, not the render's");
        Assert.That(comp["Accent"]!.GetValue<string>(), Is.EqualTo("#2563eb"), "the mark is drawn in the product's colour, like the card");

        Assert.That(comp["BurnCaptions"]!.GetValue<bool>(), Is.True, "and the flag that says to draw them on the picture");

        // The cut's cards travel with it, each checked the way the intro is.
        production.Placements = [new Contracts.Model.Composing.PlacedCardDto { AssetId = "asset://clip/dddddddd-0000-4000-8000-00000000000c", At = "end" }];
        var missing = Ce();
        Assert.That(await Services.CompositionEnricher.EnrichAsync("render-production", missing, tenant, reader), Does.Contain("not a clip of this project").And.Contain("end"),
            "a card that is not this project's is named by WHERE it was placed, so the agent knows which one to fix");
        reader.Assets.Add(new Contracts.Model.Composing.AssetDto { Id = "asset://clip/dddddddd-0000-4000-8000-00000000000c", TenantId = tenant, ProjectId = pid, Kind = "clip", Status = "ready" });
        production.Placements = [.. production.Placements, new Contracts.Model.Composing.PlacedCardDto { AssetId = "asset://clip/dddddddd-0000-4000-8000-00000000000c", At = "after-scene", SceneIndex = 7 }];
        Assert.That(await Services.CompositionEnricher.EnrichAsync("render-production", Ce(), tenant, reader), Does.Contain("no scene 7"),
            "a card hung off a scene the script does not have is refused here, not dropped in the Renderer");
        production.Placements = [new Contracts.Model.Composing.PlacedCardDto { AssetId = "asset://clip/dddddddd-0000-4000-8000-00000000000c", At = "end" }];
        var placed = Ce();
        Assert.That(await Services.CompositionEnricher.EnrichAsync("render-production", placed, tenant, reader), Is.Null);
        var cards = (System.Text.Json.Nodes.JsonArray)((System.Text.Json.Nodes.JsonObject)((System.Text.Json.Nodes.JsonObject)placed.Data!)["Composition"]!)["Placements"]!;
        Assert.That(cards[0]!["At"]!.GetValue<string>(), Is.EqualTo("end"));
        production.Placements = [];

        // Turned off on a video WITHOUT a voice, the words are still drawn: they are all it says (2026-10-01; with a voice,
        // Captions alone decides: A_video_without_a_voice_draws_its_words_and_one_with_a_voice_keeps_the_choice). And the
        // words travel either way, because the subtitle track is written from them: a track can be switched off and
        // translated, and burned pixels cannot (2026-09-11).
        production.Captions = false; production.Emphasis = false;
        var plain = Ce();
        Assert.That(await Services.CompositionEnricher.EnrichAsync("render-production", plain, tenant, reader), Is.Null);
        var quiet = (System.Text.Json.Nodes.JsonObject)((System.Text.Json.Nodes.JsonObject)plain.Data!)["Composition"]!;
        Assert.That(quiet["Accent"], Is.Null);
        Assert.That(quiet["BurnCaptions"]!.GetValue<bool>(), Is.True, "no voice: the words are drawn whatever Captions says");
        Assert.That(((System.Text.Json.Nodes.JsonArray)quiet["Scenes"]!)[1]!["Caption"]!.GetValue<string>(), Is.EqualTo("Click Create key."),
            "the words still travel: every scripted cut gets a subtitle track, burned or not");
        Assert.That(((System.Text.Json.Nodes.JsonArray)quiet["Scenes"]!)[1]!["Emphasis"], Is.Null);
    }

    /// <summary>
    /// The director's silent video (2026-10-07, Synion.Docs#82): choose-narration on a production with no script was answered 202
    /// and then ignored, so the render was the whole recording, silent, while the director believed it voiced. Now it is refused by
    /// name; a choose-script this edge forwarded a moment before is waited for, so the two sent back to back still work.
    /// </summary>
    [Test]
    public async Task A_narration_is_chosen_only_on_a_production_with_a_script_and_one_just_chosen_is_waited_for()
    {
        var reader = new Tests.Fakes.FakeDataReader();
        var settings = new Contracts.Model.AppSettings { Rendering = new Contracts.Model.RenderingSettings { SettleMs = 200, SettlePollMs = 10 } };
        var expectations = new Services.CompositionExpectations();
        const string tenant = "t1"; const string pid = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f"; const string prod = "8e2d4c6a-1b3f-4a5e-9c7d-2f4a6b8c0d1e";
        const string script = "7d3e1c2b-5a4f-4e6d-8c9b-0a1b2c3d4e5f"; const string take = "9c8b7a6d-5e4f-4a3b-8c2d-1e0f9a8b7c6d";
        var production = new Contracts.Model.Composing.ProductionDto { Id = prod, TenantId = tenant, ProjectId = pid, Status = "draft", Revision = 3 };
        reader.Productions.Add(production);
        CloudEventData.CloudEventRequest Choose() => new() { Data = new System.Text.Json.Nodes.JsonObject { ["CorrelationId"] = prod, ["TenantId"] = tenant, ["NarrationId"] = take } };

        Assert.That(await Services.CompositionEnricher.EnrichAsync("choose-narration", Choose(), tenant, reader, settings, expectations),
            Does.StartWith("No script is chosen on this production yet: choose-script first").And.Contain("silent"), "refused by name, never a silent no-op");

        // choose-script forwarded by this edge a moment ago: the choice waits for it to land, then passes.
        await expectations.ForwardingAsync("choose-script", new CloudEventData.CloudEventRequest { Data = new System.Text.Json.Nodes.JsonObject { ["CorrelationId"] = prod, ["TenantId"] = tenant, ["ScriptId"] = script } }, tenant, reader);
        var reads = 0;
        reader.OnProductionRead = () => { if (++reads == 3) { production.ScriptId = script; production.Revision = 4; } };
        Assert.That(await Services.CompositionEnricher.EnrichAsync("choose-narration", Choose(), tenant, reader, settings, expectations), Is.Null);
        Assert.That(reads, Is.GreaterThanOrEqualTo(3), "it read the production again until the script landed");

        reader.OnProductionRead = null;
        Assert.That(await Services.CompositionEnricher.EnrichAsync("choose-narration", Choose(), tenant, reader, settings, expectations), Is.Null, "a script chosen: nothing to wait for");
        var schemas = new Tests.Fakes.RealSchemaProvider();
        Assert.That(System.Text.Json.JsonDocument.Parse(schemas.GetSchema("choose-narration", "1.0")).RootElement.GetProperty("description").GetString(), Does.Contain("refused until one is chosen"));
        Assert.That(System.Text.Json.JsonDocument.Parse(schemas.GetSchema("render-production", "1.0")).RootElement.GetProperty("description").GetString(),
            Does.Contain("BEFORE YOU SAY IT IS DONE, read the render with get-asset"), "the director reads this schema before it renders");
    }

    /// <summary>
    /// A customer's report (2026-09-22): choose-narration and render-production in the same second. The edge read the production
    /// before the new take reached it, and the render came back as the previous video's exact bytes under a new id.
    /// </summary>
    /// <summary>
    /// The edge waits for what it forwarded. A change sent right before render-production is missed
    /// once the production has moved past every render: the settle above sees nothing to wait for. So each forwarded composition
    /// command raises the revision the edge expects, and the render waits until the production reads it, cuts that, and forgets
    /// what never landed after one bounded wait.
    /// </summary>
    [Test]
    public async Task A_render_waits_for_the_composition_commands_this_edge_forwarded_and_cuts_them()
    {
        var reader = new Tests.Fakes.FakeDataReader();
        var settings = new Contracts.Model.AppSettings { Rendering = new Contracts.Model.RenderingSettings { SettleMs = 60, SettlePollMs = 10 } };
        var expectations = new Services.CompositionExpectations();
        const string tenant = "t1"; const string pid = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f"; const string script = "7d3e1c2b-5a4f-4e6d-8c9b-0a1b2c3d4e5f";
        CloudEventData.CloudEventRequest Render() => new() { Data = new System.Text.Json.Nodes.JsonObject { ["CorrelationId"] = Guid.NewGuid().ToString(), ["TenantId"] = tenant, ["ProjectId"] = pid, ["ProductionId"] = Prod } };
        CloudEventData.CloudEventRequest Command(string production) => new() { Data = new System.Text.Json.Nodes.JsonObject { ["CorrelationId"] = production, ["TenantId"] = tenant, ["Captions"] = true } };
        int Revision(CloudEventData.CloudEventRequest ce) => ((System.Text.Json.Nodes.JsonObject)ce.Data!)["Composition"]!["Revision"]!.GetValue<int>();
        var production = new Contracts.Model.Composing.ProductionDto { Id = Prod, TenantId = tenant, ProjectId = pid, Status = "rendered", FootageAssetId = "asset://capture/a1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5d", BriefJson = Tests.Fakes.FakeDataReader.SomeBriefJson, Revision = 4 };
        reader.Productions.Add(production);
        reader.Projects.Add(new Contracts.Model.Composing.ProjectDto { Id = pid, TenantId = tenant, Status = "active" });
        // The newest render is of an EARLIER revision: the settle has nothing to wait for, so a change in flight would be missed.
        reader.Assets.Add(new Contracts.Model.Composing.AssetDto { Id = "asset://render/aaaaaaaa-0000-4000-8000-000000000001", TenantId = tenant, ProjectId = pid, ProductionId = Prod, Kind = "render", Status = "ready", Revision = 3, CreatedAt = DateTime.UtcNow });

        // Two commands forwarded together both count: the render waits for revision 6, not the first change it sees.
        await expectations.ForwardingAsync("set-overlays", Command(Prod), tenant, reader);
        await expectations.ForwardingAsync("choose-preset", Command(Prod), tenant, reader);
        Assert.That(expectations.Expected(tenant, Prod), Is.EqualTo(6));
        var reads = 0;
        reader.OnProductionRead = () => { reads++; if (reads == 2) production.Revision = 5; if (reads == 4) production.Revision = 6; };
        var ce = Render();
        Assert.That(await Services.CompositionEnricher.EnrichAsync("render-production", ce, tenant, reader, settings, expectations), Is.Null);
        Assert.That(Revision(ce), Is.EqualTo(6));
        Assert.That(expectations.Expected(tenant, Prod), Is.Null, "met, so dropped");

        // Nothing outstanding: one read, no wait.
        reads = 0;
        reader.OnProductionRead = () => reads++;
        Assert.That(await Services.CompositionEnricher.EnrichAsync("render-production", Render(), tenant, reader, settings, expectations), Is.Null);
        Assert.That(reads, Is.EqualTo(1));

        // A repeated choice raises nothing downstream: after one bounded wait the render cuts what landed, and the expectation is forgotten.
        await expectations.ForwardingAsync("choose-preset", Command(Prod), tenant, reader);
        Assert.That(expectations.Expected(tenant, Prod), Is.EqualTo(7));
        reads = 0;
        ce = Render();
        var started = DateTime.UtcNow;
        Assert.That(await Services.CompositionEnricher.EnrichAsync("render-production", ce, tenant, reader, settings, expectations), Is.Null);
        Assert.That(Revision(ce), Is.EqualTo(6));
        Assert.That(reads, Is.GreaterThan(3), "it read the production again while it waited");
        Assert.That(DateTime.UtcNow - started, Is.LessThan(TimeSpan.FromMilliseconds(400)), "the wait is bounded by SettleMs, the settle's budget included");
        Assert.That(expectations.Expected(tenant, Prod), Is.Null);

        // A command on a production this tenant does not have raises nothing; neither does one that is not a composition command.
        await expectations.ForwardingAsync("set-overlays", Command("00000000-0000-4000-8000-000000000009"), tenant, reader);
        await expectations.ForwardingAsync("describe-asset", Command(Prod), tenant, reader);
        Assert.That(expectations.Expected(tenant, Prod), Is.Null);

        // revise-scene moves every open production still on the script, and none that left it or was archived.
        var left = new Contracts.Model.Composing.ProductionDto { Id = "1a2b3c4d-5e6f-4a7b-8c9d-0e1f2a3b4c5e", TenantId = tenant, ProjectId = pid, ScriptId = "other", Revision = 2 };
        var archived = new Contracts.Model.Composing.ProductionDto { Id = "1a2b3c4d-5e6f-4a7b-8c9d-0e1f2a3b4c5d", TenantId = tenant, ProjectId = pid, ScriptId = script, Status = "archived", Revision = 2 };
        reader.Productions.AddRange([left, archived]);
        production.ScriptId = script;
        reader.Scripts.Add(new Contracts.Model.Writing.ScriptDto { Id = script, TenantId = tenant, ProjectId = pid, Status = "ready", ChosenBy = [Prod, left.Id, archived.Id] });
        await expectations.ForwardingAsync("revise-scene", new() { Data = new System.Text.Json.Nodes.JsonObject { ["CorrelationId"] = script, ["TenantId"] = tenant, ["SceneIndex"] = 0 } }, tenant, reader);
        Assert.That((expectations.Expected(tenant, Prod), expectations.Expected(tenant, left.Id), expectations.Expected(tenant, archived.Id)), Is.EqualTo((7, (int?)null, (int?)null)));
        expectations.Forget(tenant, Prod);

        // A variant start re-raises its source's composition: as many events as the source's read model says, on the NEW id.
        var source = new Contracts.Model.Composing.ProductionDto { Id = "2b3c4d5e-6f7a-4b8c-9d0e-1f2a3b4c5d6e", TenantId = tenant, ProjectId = pid, FootageAssetId = "asset://capture/a1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5d", Preset = "warm", Voice = "articulate", MusicAssetId = "asset://audio/a1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5d", ScriptId = script, IntroAssetId = "asset://clip/a1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5d", PlacementsJson = "[{\"AssetId\":\"asset://clip/a1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5d\",\"At\":\"end\"}]", Captions = true, AttachmentsJson = "[{\"Role\":\"watermark\",\"AssetId\":\"asset://image/a1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5d\"}]", Revision = 9 };
        reader.Productions.Add(source);
        Assert.That(Services.CompositionExpectations.VariantEvents(source), Is.EqualTo(9), "footage, preset, voice, music, script, intro (no start card), cards, overlays, one attachment");
        source.Placements = [new Contracts.Model.Composing.PlacedCardDto { AssetId = "asset://clip/a1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5d", At = "start" }];
        Assert.That(Services.CompositionExpectations.VariantEvents(source), Is.EqualTo(8), "a start card stands in for the intro");
        Assert.That(Services.CompositionExpectations.VariantEvents(new Contracts.Model.Composing.ProductionDto()), Is.EqualTo(0));
        const string variant = "3c4d5e6f-7a8b-4c9d-8e0f-1a2b3c4d5e6f";
        await expectations.ForwardingAsync("start-production", new() { Data = new System.Text.Json.Nodes.JsonObject { ["CorrelationId"] = variant, ["TenantId"] = tenant, ["ProjectId"] = pid, ["Name"] = "it", ["BasedOn"] = source.Id } }, tenant, reader);
        Assert.That(expectations.Expected(tenant, variant), Is.EqualTo(8));
        await expectations.ForwardingAsync("start-production", new() { Data = new System.Text.Json.Nodes.JsonObject { ["CorrelationId"] = "4d5e6f7a-8b9c-4d0e-8f1a-2b3c4d5e6f7a", ["TenantId"] = tenant, ["ProjectId"] = pid, ["Name"] = "plain" } }, tenant, reader);
        Assert.That(expectations.Expected(tenant, "4d5e6f7a-8b9c-4d0e-8f1a-2b3c4d5e6f7a"), Is.Null, "a plain start raises nothing the projector folds");
    }

    [Test]
    public async Task A_render_that_would_repeat_the_newest_waits_for_the_change_just_sent_and_is_refused_when_none_lands()
    {
        var reader = new Tests.Fakes.FakeDataReader();
        var settings = new Contracts.Model.AppSettings { Rendering = new Contracts.Model.RenderingSettings { SettleMs = 40, SettlePollMs = 10 } };
        const string tenant = "t1"; const string pid = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f";
        const string ready = "asset://render/aaaaaaaa-0000-4000-8000-000000000001", pending = "asset://render/aaaaaaaa-0000-4000-8000-000000000002";
        var t0 = Services.CompositionEnricher.CutRulesChangedAt.AddDays(1);
        CloudEventData.CloudEventRequest Ce() => new() { Data = new System.Text.Json.Nodes.JsonObject { ["CorrelationId"] = "9a1b2c3d-4e5f-4a6b-8c7d-0e1f2a3b4c5d", ["TenantId"] = tenant, ["ProjectId"] = pid, ["ProductionId"] = Prod } };
        System.Text.Json.Nodes.JsonNode Composition(CloudEventData.CloudEventRequest ce) => ((System.Text.Json.Nodes.JsonObject)ce.Data!)["Composition"]!;
        var production = new Contracts.Model.Composing.ProductionDto { Id = Prod, TenantId = tenant, ProjectId = pid, Status = "rendered", FootageAssetId = "asset://capture/a1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5d", BriefJson = Tests.Fakes.FakeDataReader.SomeBriefJson, Revision = 4 };
        reader.Productions.Add(production);
        reader.Projects.Add(new Contracts.Model.Composing.ProjectDto { Id = pid, TenantId = tenant, Status = "active" });
        reader.Assets.Add(new Contracts.Model.Composing.AssetDto { Id = ready, TenantId = tenant, ProjectId = pid, ProductionId = Prod, Kind = "render", Status = "ready", Revision = 4, CreatedAt = t0 });
        var reads = 0;
        reader.OnProductionRead = () => reads++;

        // Nothing changed: after waiting for a change that might be landing, refused, naming the render that already IS this cut.
        var refusal = await Services.CompositionEnricher.EnrichAsync("render-production", Ce(), tenant, reader, settings);
        Assert.That(refusal, Does.StartWith("COMPOSITION_UNCHANGED").And.Contain(ready).And.Contain("revision 4").And.Contain("remove-asset"));
        Assert.That(reads, Is.GreaterThan(2), "it read the production again while it waited");

        // The change lands WHILE it waits (the fold arrives on the second read): the render is cut from what landed, with its revision.
        reads = 0;
        reader.OnProductionRead = () => { if (++reads == 2) { production.Revision = 5; production.Preset = "warm"; } };
        var ce = Ce();
        Assert.That(await Services.CompositionEnricher.EnrichAsync("render-production", ce, tenant, reader, settings), Is.Null);
        Assert.That((Composition(ce)["Revision"]!.GetValue<int>(), Composition(ce)["Preset"]!.GetValue<string>()), Is.EqualTo((5, "warm")));

        // The newest render is of an EARLIER revision: no repeat, no wait.
        reads = 0;
        reader.OnProductionRead = () => reads++;
        Assert.That(await Services.CompositionEnricher.EnrichAsync("render-production", Ce(), tenant, reader, settings), Is.Null);
        Assert.That(reads, Is.EqualTo(1), "one read, nothing to wait for");

        // A render still being cut from exactly this revision: wait for that one.
        reader.Assets.Add(new Contracts.Model.Composing.AssetDto { Id = pending, TenantId = tenant, ProjectId = pid, ProductionId = Prod, Kind = "render", Status = "pending", Revision = 5, CreatedAt = t0.AddMinutes(2) });
        Assert.That(await Services.CompositionEnricher.EnrichAsync("render-production", Ce(), tenant, reader, settings), Does.StartWith("COMPOSITION_UNCHANGED").And.Contain(pending).And.Contain("has not finished"));

        // It finishes WHILE the edge waits: the refusal names it as it is now, a cut that is there to remove.
        reads = 0;
        reader.OnProductionRead = () => { if (++reads == 2) reader.Assets[^1].Status = "ready"; };
        Assert.That(await Services.CompositionEnricher.EnrichAsync("render-production", Ce(), tenant, reader, settings), Does.StartWith("COMPOSITION_UNCHANGED").And.Contain(pending).And.Contain("remove-asset"));

        // It fails WHILE the edge waits: nobody has that cut any more, so it is made after all rather than refused by a dead one's name.
        reads = 0;
        reader.Assets[^1].Status = "pending";
        reader.OnProductionRead = () => { if (++reads == 2) reader.Assets[^1].Status = "failed"; };
        Assert.That(await Services.CompositionEnricher.EnrichAsync("render-production", Ce(), tenant, reader, settings), Is.Null);
        reader.Assets[^1].Status = "pending";
        reader.OnProductionRead = () => reads++;

        // Failed, removed or expired: nobody has that cut, so it is made at once. A render from before revisions compares with nothing.
        foreach (var gone in new Action<Contracts.Model.Composing.AssetDto>[] { a => a.Status = "failed", a => { a.Status = "ready"; a.PurgedAt = t0.AddDays(1); }, a => { a.PurgedAt = null; a.ExpiresAt = DateTime.UtcNow.AddMinutes(-1); }, a => { a.ExpiresAt = null; a.Revision = null; } })
        {
            gone(reader.Assets[^1]);
            reads = 0;
            Assert.That(await Services.CompositionEnricher.EnrichAsync("render-production", Ce(), tenant, reader, settings), Is.Null);
            Assert.That(reads, Is.EqualTo(1));
        }
    }

    /// <summary>
    /// The owner's 29 Sep demo (2026-10-01): its render was cut before a voiceless video's words were burned, so the same revision
    /// asked for again was refused as a repeat, and the only way on the refusal named was removing the video he had. A render cut
    /// before the cut rules last changed is another video: the revision is cut again, and nothing has to go.
    /// </summary>
    [Test]
    public async Task A_render_cut_before_the_cut_rules_last_changed_is_no_repeat_and_the_same_revision_is_cut_again()
    {
        var reader = new Tests.Fakes.FakeDataReader();
        var settings = new Contracts.Model.AppSettings { Rendering = new Contracts.Model.RenderingSettings { SettleMs = 40, SettlePollMs = 10 } };
        const string tenant = "t1"; const string pid = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f";
        CloudEventData.CloudEventRequest Ce() => new() { Data = new System.Text.Json.Nodes.JsonObject { ["CorrelationId"] = "9a1b2c3d-4e5f-4a6b-8c7d-0e1f2a3b4c5d", ["TenantId"] = tenant, ["ProjectId"] = pid, ["ProductionId"] = Prod } };
        reader.Productions.Add(new Contracts.Model.Composing.ProductionDto { Id = Prod, TenantId = tenant, ProjectId = pid, Status = "rendered", FootageAssetId = "asset://capture/a1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5d", BriefJson = Tests.Fakes.FakeDataReader.SomeBriefJson, Revision = 15 });
        reader.Projects.Add(new Contracts.Model.Composing.ProjectDto { Id = pid, TenantId = tenant, Status = "active" });
        var cut = new Contracts.Model.Composing.AssetDto { Id = "asset://render/aaaaaaaa-0000-4000-8000-000000000003", TenantId = tenant, ProjectId = pid, ProductionId = Prod, Kind = "render", Status = "ready", Revision = 15, CreatedAt = Services.CompositionEnricher.CutRulesChangedAt.AddSeconds(-1) };
        reader.Assets.Add(cut);

        var ce = Ce();
        Assert.That(await Services.CompositionEnricher.EnrichAsync("render-production", ce, tenant, reader, settings), Is.Null, "cut by the rules before: another video");
        Assert.That(((System.Text.Json.Nodes.JsonObject)ce.Data!)["Composition"]!["Revision"]!.GetValue<int>(), Is.EqualTo(15), "the same revision, cut again");

        cut.CreatedAt = Services.CompositionEnricher.CutRulesChangedAt;
        Assert.That(await Services.CompositionEnricher.EnrichAsync("render-production", Ce(), tenant, reader, settings),
            Does.StartWith("COMPOSITION_UNCHANGED").And.Contain(cut.Id), "cut by the rules in force: the repeat it was");
    }

    [Test]
    public async Task Render_production_is_enriched_from_the_production_and_refused_without_it_its_project_or_footage()
    {
        var reader = new Tests.Fakes.FakeDataReader();
        const string tenant = "t1"; const string pid = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f";
        CloudEventData.CloudEventRequest Ce() => new() { Data = new System.Text.Json.Nodes.JsonObject { ["CorrelationId"] = "9a1b2c3d-4e5f-4a6b-8c7d-0e1f2a3b4c5d", ["TenantId"] = tenant, ["ProjectId"] = pid, ["ProductionId"] = Prod } };
        Assert.That(await Services.CompositionEnricher.EnrichAsync("start-project", Ce(), tenant, reader), Is.Null, "other schemas pass through");
        Assert.That(await Services.CompositionEnricher.EnrichAsync("render-production", Ce(), tenant, reader), Does.StartWith("No production"));
        var production = new Contracts.Model.Composing.ProductionDto { Id = Prod, TenantId = tenant, ProjectId = pid, Status = "draft" };
        reader.Productions.Add(production);
        Assert.That(await Services.CompositionEnricher.EnrichAsync("render-production", Ce(), tenant, reader), Does.StartWith("No project"), "the production's project must exist");
        reader.Projects.Add(new Contracts.Model.Composing.ProjectDto { Id = pid, TenantId = tenant, Status = "draft" });
        Assert.That(await Services.CompositionEnricher.EnrichAsync("render-production", Ce(), tenant, reader), Does.Contain("choose-footage"));
        var wrongProject = Ce(); ((System.Text.Json.Nodes.JsonObject)wrongProject.Data!)["ProjectId"] = "bbbbbbbb-0000-4000-8000-000000000009";
        Assert.That(await Services.CompositionEnricher.EnrichAsync("render-production", wrongProject, tenant, reader), Does.Contain("does not match"));
        production.FootageAssetId = "asset://capture/a1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5d"; production.Preset = "warm";
        Assert.That(await Services.CompositionEnricher.EnrichAsync("render-production", Ce(), tenant, reader), Does.Contain("record-brief"), "the prompt that made the video is kept, or nothing renders (2026-09-16)");
        production.BriefJson = Tests.Fakes.FakeDataReader.SomeBriefJson;
        var ce = Ce();
        Assert.That(await Services.CompositionEnricher.EnrichAsync("render-production", ce, tenant, reader), Is.Null);
        var comp = ((System.Text.Json.Nodes.JsonObject)ce.Data!)["Composition"]!;
        Assert.That(comp["FootageAssetId"]!.GetValue<string>(), Is.EqualTo("asset://capture/a1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5d"));
        Assert.That(comp["Preset"]!.GetValue<string>(), Is.EqualTo("warm"));
        Assert.That(comp["MusicAssetId"], Is.Null);
        Assert.That(comp["Scenes"], Is.Null, "no script chosen = the whole footage, as before");
        reader.Projects[0].Status = "archived";
        Assert.That(await Services.CompositionEnricher.EnrichAsync("render-production", Ce(), tenant, reader), Does.Contain("archived"));
    }

    [Test]
    public async Task Adopt_render_is_checked_against_the_production_its_project_its_brief_and_a_fresh_render_id()
    {
        var reader = new Tests.Fakes.FakeDataReader();
        const string tenant = "t1"; const string pid = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f"; const string render = "asset://render/c1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5f";
        CloudEventData.CloudEventRequest Ce(string project = pid, string production = Prod, string asset = render, string type = "video/mp4") => new()
        {
            Data = new System.Text.Json.Nodes.JsonObject { ["CorrelationId"] = project, ["TenantId"] = tenant, ["ProductionId"] = production, ["AssetId"] = asset, ["ContentType"] = type, ["Bytes"] = 8192 }
        };
        Assert.That(await Services.CompositionEnricher.EnrichAsync("adopt-render", Ce(asset: "asset://capture/c1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5f"), tenant, reader), Does.Contain("request-upload kind capture"), "footage goes through the other door");
        Assert.That(await Services.CompositionEnricher.EnrichAsync("adopt-render", Ce(type: "video/x-matroska"), tenant, reader), Does.Contain("video/mp4"));
        Assert.That(await Services.CompositionEnricher.EnrichAsync("adopt-render", Ce(), tenant, reader), Does.StartWith("No production"));
        var production = new Contracts.Model.Composing.ProductionDto { Id = Prod, TenantId = tenant, ProjectId = pid, Status = "draft" };
        reader.Productions.Add(production);
        Assert.That(await Services.CompositionEnricher.EnrichAsync("adopt-render", Ce(project: "bbbbbbbb-0000-4000-8000-000000000009"), tenant, reader), Does.Contain("belongs to project"));
        Assert.That(await Services.CompositionEnricher.EnrichAsync("adopt-render", Ce(), tenant, reader), Does.Contain("record-brief"), "nothing renders, made or brought, without a brief");
        production.BriefJson = Tests.Fakes.FakeDataReader.SomeBriefJson;
        reader.Assets.Add(new Contracts.Model.Composing.AssetDto { Id = render, TenantId = tenant, ProjectId = pid, Kind = "render", Source = "upload", Status = "ready", StorageKey = "k" });
        Assert.That(await Services.CompositionEnricher.EnrichAsync("adopt-render", Ce(), tenant, reader), Does.Contain("already a finished render"), "a video is never overwritten");
        reader.Assets[0].Status = "pending";
        var ce = Ce(asset: render.ToUpperInvariant());
        Assert.That(await Services.CompositionEnricher.EnrichAsync("adopt-render", ce, tenant, reader), Is.Null, "the same pending id again is the Composer's redelivery: the first URL stands");
        Assert.That(((System.Text.Json.Nodes.JsonObject)ce.Data!)["AssetId"]!.GetValue<string>(), Is.EqualTo(render), "normalised");
        production.Status = "archived";
        Assert.That(await Services.CompositionEnricher.EnrichAsync("adopt-render", Ce(), tenant, reader), Does.Contain("archived"));
    }

    private static System.Text.Json.Nodes.JsonObject Said(CloudEventData.CloudEventRequest ce) => (System.Text.Json.Nodes.JsonObject)ce.Data!;

    /// <summary>A stored document as a test hands it back: by storage key, or nothing.</summary>
    private sealed class FakeDocuments(Dictionary<string, string> texts) : Services.IStoredDocuments
    {
        public Task<string?> ReadTextAsync(string storageKey, int maxBytes, CancellationToken cancellationToken) => Task.FromResult(texts.GetValueOrDefault(storageKey));
    }

    /// <summary>draft-script from what is SAID (2026-10-16, Sudio.Docs#30): a ready transcript of the recording, read at the edge and handed to the writer.</summary>
    [Test]
    public async Task Draft_script_takes_a_transcript_of_its_recording_and_a_recording_with_no_steps_is_written_from_its_words()
    {
        const string tenant = "t1"; const string pid = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f";
        const string capture = "asset://capture/a1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5d";
        const string other = "asset://capture/b1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5d";
        const string transcript = "asset://transcript/9d1e2f3a-4b5c-4d6e-8f70-0a1b2c3d4e5f";
        var reader = new Tests.Fakes.FakeDataReader();
        reader.Assets.Add(new Contracts.Model.Composing.AssetDto { Id = capture, TenantId = tenant, ProjectId = pid, Kind = "capture", Status = "ready", DurationSeconds = 30, StorageKey = "k/c" });
        reader.Assets.Add(new Contracts.Model.Composing.AssetDto { Id = transcript, TenantId = tenant, ProjectId = pid, Kind = "transcript", Status = "ready", SourceAssetId = capture, StorageKey = "k/t" });
        var long_ = new string('w', 400);
        var docs = new FakeDocuments(new() { ["k/t"] = "{\"language\":\"en\",\"segments\":[{\"startMs\":2000,\"endMs\":6000,\"text\":\" This is our ledger. \"},{\"startMs\":15000,\"endMs\":24000,\"text\":\"" + long_ + "\"},{\"startMs\":30000,\"endMs\":29000,\"text\":\"backwards\"}]}" });
        CloudEventData.CloudEventRequest Ce(string? transcriptId = null, string? pattern = null) => new()
        {
            Data = new System.Text.Json.Nodes.JsonObject { ["CorrelationId"] = "5c1d2e3f-4a5b-4c6d-8e7f-9a0b1c2d3e4f", ["TenantId"] = tenant, ["ProjectId"] = pid, ["CaptureId"] = capture, ["Intent"] = "Turn the demo into a tutorial", ["TranscriptAssetId"] = transcriptId, ["Pattern"] = pattern }
        };
        Task<string?> Enrich(CloudEventData.CloudEventRequest ce) => Services.CompositionEnricher.EnrichAsync("draft-script", ce, tenant, reader, null, null, docs);

        Assert.That(await Enrich(Ce()), Does.Contain("carries no steps").And.Contain("TranscriptAssetId"), "no steps and no words: said how to give it words");
        var said = Ce(transcript);
        Assert.That(await Enrich(said), Is.Null);
        var segments = Said(said)["Transcript"]!["Segments"]!.AsArray();
        Assert.That(segments.Select(s => (s!["StartMs"]!.GetValue<int>(), s["EndMs"]!.GetValue<int>(), s["Text"]!.GetValue<string>().Length)), Is.EqualTo(new[] { (2000, 6000, 19), (15000, 24000, Services.CompositionEnricher.MaxSaidChars) }),
            "trimmed, bounded, and a piece that ends before it starts dropped");
        Assert.That(Said(said)["Capture"]!["Steps"]!.AsArray(), Is.Empty);
        Assert.That(await Enrich(Ce(transcript, "modules")), Does.Contain("Modules are written from recorded steps"));

        reader.Assets.Single(a => a.Id == transcript).SourceAssetId = other;
        Assert.That(await Enrich(Ce(transcript)), Does.Contain("is of another recording"));
        reader.Assets.Single(a => a.Id == transcript).SourceAssetId = capture;
        Assert.That(await Services.CompositionEnricher.EnrichAsync("draft-script", Ce(transcript), tenant, reader, null, null, new FakeDocuments([])), Does.Contain("could not be read"), "words that cannot be read are said so, never written from nothing");
    }

    /// <summary>The commands the director invented on sudio.io on 2026-10-16 (Sudio.Docs#119), answered with the nearest real ones.</summary>
    [Test]
    public void An_invented_command_is_answered_with_the_nearest_real_ones()
    {
        var names = new Tests.Fakes.RealSchemaProvider().GetAvailableSchemas().Where(s => !s.IsPlatformOnly).Select(s => s.Name).ToList();
        Assert.That(Services.NearestCommands.Of("start-render", names)[0], Is.EqualTo("render-production"));
        Assert.That(Services.NearestCommands.Of("compose-and-render", names), Does.Contain("render-production"));
        Assert.That(Services.NearestCommands.Of("choose-music-from-library", names), Does.Contain("change-music"));
        Assert.That(Services.NearestCommands.Refusal("create-composition", names), Does.StartWith("There is no command 'create-composition'.").And.Contain("get-production's actions").And.Contain("do not guess another name"));
        var long_ = string.Concat(Enumerable.Repeat("render-", 2000));
        Assert.That(Services.NearestCommands.Of(long_, names), Has.Count.InRange(1, 3), "a name of any length is compared by its first 64 characters");
        Assert.That(Services.NearestCommands.Refusal(long_, names), Has.Length.LessThan(1000));
    }

    /// <summary>request-uploads (2026-10-16, Sudio.Docs#118): the account's filesAtOnce and maxFileMb, each file checked as request-upload checks one, named by its place and name.</summary>
    [Test]
    public async Task Request_uploads_takes_up_to_the_accounts_limits_and_names_the_file_it_refuses()
    {
        var reader = new Tests.Fakes.FakeDataReader();
        const string tenant = "t1"; const string pid = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f";
        reader.Projects.Add(new Contracts.Model.Composing.ProjectDto { Id = pid, TenantId = tenant, Name = "P", Status = "active" });
        static System.Text.Json.Nodes.JsonObject File(int i, string kind = "capture", string type = "video/mp4", long bytes = 4096, string? name = null, string? id = null) => new()
        {
            ["AssetId"] = id ?? $"asset://{kind}/c1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c{i:00}", ["Kind"] = kind, ["ContentType"] = type, ["Bytes"] = bytes, ["FileName"] = name ?? $"file-{i}.mp4"
        };
        CloudEventData.CloudEventRequest Ce(params System.Text.Json.Nodes.JsonObject[] files) => new()
        {
            Data = new System.Text.Json.Nodes.JsonObject { ["CorrelationId"] = pid, ["TenantId"] = tenant, ["Files"] = new System.Text.Json.Nodes.JsonArray(files.Select(f => (System.Text.Json.Nodes.JsonNode)f).ToArray()) }
        };
        Task<string?> Enrich(CloudEventData.CloudEventRequest ce) => Services.CompositionEnricher.EnrichAsync("request-uploads", ce, tenant, reader);

        Assert.That(await Enrich(Ce(Enumerable.Range(0, 11).Select(i => File(i)).ToArray())), Does.StartWith("TOO_MANY_FILES: 11 files, and this account takes 10").And.Contain("a Value up to 25"));
        Assert.That(await Enrich(Ce(File(0), File(1), File(2, "file", "application/x-msdownload", name: "setup.exe"))), Does.StartWith("Files[2] 'setup.exe': application/x-msdownload is not a type Sudio uses"));
        Assert.That(await Enrich(Ce(File(0), File(1, id: "asset://image/c1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c01"))), Does.StartWith("Files[1] 'file-1.mp4': AssetId must be asset://capture/{fresh uuid}"));
        Assert.That(await Enrich(Ce(File(0), File(0))), Does.Contain("is given twice"));

        reader.Profiles[tenant] = new Contracts.Model.Accounting.UserProfile { Id = tenant, FeatureSettings = new() { ["uploads"] = new() { ["maxFileMb"] = "1" } } };
        Assert.That(await Enrich(Ce(File(0, bytes: 2 * 1024 * 1024))), Is.EqualTo("Files[0] 'file-0.mp4' is 2 MB: the most one file may be is 1 MB (the account's uploads setting maxFileMb; set-feature-setting raises it up to 500)."));

        var described = File(1, "file", "application/pdf", 2048, "brief.pdf");
        described["Description"] = "The client's brief.";
        var ce = Ce(File(0, "capture", "video/quicktime", 4096, "checkout.mov"), described);
        Assert.That(await Enrich(ce), Is.Null);
        var validator = new Services.AltPayloadValidator(new Services.ResourceElements(), new Tests.Fakes.RealSchemaProvider());
        Assert.That(validator.Validate("request-uploads/1.0", ((System.Text.Json.Nodes.JsonObject)ce.Data!).ToJsonString()).IsValid, Is.True, "the schema validated after the edge agrees");

        // An id the library holds ready is no fresh one: the Composer would drop it and leave the asset as it was.
        reader.Assets.Add(new Contracts.Model.Composing.AssetDto { Id = "asset://capture/c1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c00", TenantId = tenant, ProjectId = pid, Kind = "capture", Source = "upload", Status = "ready", StorageKey = "k" });
        Assert.That(await Enrich(Ce(File(0))), Does.StartWith("Files[0] 'file-0.mp4': AssetId asset://capture/c1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c00 is already ready"));
        // A document whose name keeps no letter Sudio saves files under would be dropped: refused by name.
        Assert.That(await Enrich(Ce(File(3, "file", "application/pdf", 2048, "資料"))), Does.Contain("FileName '資料' keeps nothing Sudio can save a file under"));
        Assert.That(Services.UploadTypes.CleanName("資料.pdf"), Is.EqualTo("pdf"), "as the Composer keeps it: the extension stays");
        // A broken character would make the Composer drop the whole description.
        var broken = File(4, "file", "application/pdf", 2048, "brief.pdf");
        broken["Description"] = "brief " + (char)0xD800;
        Assert.That(await Enrich(Ce(broken)), Does.Contain("broken character"));
    }

    /// <summary>request-upload says by name what the Composer would silently drop (2026-10-16, Sudio.Docs#118): a kind, a type, a size, a document without a name.</summary>
    [Test]
    public async Task Request_upload_refuses_a_type_Sudio_does_not_use_a_size_over_the_limit_and_a_nameless_document_by_name()
    {
        var reader = new Tests.Fakes.FakeDataReader();
        const string tenant = "t1"; const string pid = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f";
        reader.Projects.Add(new Contracts.Model.Composing.ProjectDto { Id = pid, TenantId = tenant, Name = "P", Status = "active" });
        CloudEventData.CloudEventRequest Ce(string kind, string type, long bytes, string? name = null) => new()
        {
            Data = new System.Text.Json.Nodes.JsonObject { ["CorrelationId"] = pid, ["TenantId"] = tenant, ["AssetId"] = $"asset://{kind}/c1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5f", ["Kind"] = kind, ["ContentType"] = type, ["Bytes"] = bytes, ["FileName"] = name }
        };
        Task<string?> Enrich(CloudEventData.CloudEventRequest ce) => Services.CompositionEnricher.EnrichAsync("request-upload", ce, tenant, reader);

        Assert.That(await Enrich(Ce("capture", "video/quicktime", 4096, "demo.mov")), Is.Null, "a MOV recording is taken now");
        Assert.That(await Enrich(Ce("file", "application/vnd.openxmlformats-officedocument.presentationml.presentation", 4096, "deck.pptx")), Is.Null, "a deck too");
        Assert.That(await Enrich(Ce("file", "application/x-msdownload", 4096, "setup.exe")), Does.StartWith("The file: application/x-msdownload is not a type Sudio uses. For file: application/pdf"));
        Assert.That(await Enrich(Ce("file", "video/mp4", 4096, "demo.mp4")), Is.EqualTo("The file: video/mp4 is not a file type; it is uploaded as Kind capture (asset://capture/{uuid})."));
        Assert.That(await Enrich(Ce("capture", "video/mp4", 600L * 1024 * 1024)), Is.EqualTo("The file is 600 MB: the most one file may be is 500 MB."));
        Assert.That(await Enrich(Ce("file", "application/pdf", 4096)), Does.Contain("a document needs its FileName"));
    }

    /// <summary>An asset's description in the person's words (describe-asset, 2026-10-16, Sudio.Docs#118) is read back on get-asset and list-assets, beside its name.</summary>
    [Test]
    public void An_assets_description_is_read_back_beside_its_name()
    {
        var asset = new Contracts.Model.Composing.AssetDto { Id = "asset://capture/c1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5f", TenantId = "t1", ProjectId = "p", Kind = "capture", Status = "ready", StorageKey = "k", Name = "Checkout", Description = "The new checkout flow, recorded on staging." };
        var wire = System.Text.Json.JsonSerializer.SerializeToElement(Services.Queries.ProjectQueries.ToWire(asset, DateTime.UtcNow));
        Assert.That((wire.GetProperty("name").GetString(), wire.GetProperty("description").GetString()), Is.EqualTo(("Checkout", "The new checkout flow, recorded on staging.")));
        var listed = System.Text.Json.JsonSerializer.SerializeToElement(Services.Queries.ProjectQueries.ToWire(asset, DateTime.UtcNow, listed: true));
        Assert.That(listed.GetProperty("description").GetString(), Is.EqualTo("The new checkout flow, recorded on staging."));
    }

    /// <summary>choose-poster (2026-10-16, Sudio.Docs#9): a ready render of this tenant, a moment inside it; the edge fills in what the Renderer needs.</summary>
    [Test]
    public async Task Choose_poster_takes_a_moment_inside_a_ready_render_and_fills_in_its_video_and_says_why_not()
    {
        var reader = new Tests.Fakes.FakeDataReader();
        const string tenant = "t1"; const string pid = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f"; const string production = "5c1d9e2a-7b3f-4a8c-9d0e-1f2a3b4c5d6e";
        const string uuid = "c1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5f"; const string render = "asset://render/" + uuid;
        CloudEventData.CloudEventRequest Ce(string id = uuid, double at = 7.25) => new()
        {
            Data = new System.Text.Json.Nodes.JsonObject { ["CorrelationId"] = id, ["TenantId"] = tenant, ["AtSeconds"] = at, ["StorageKey"] = "someone/else/render/x" }
        };
        Task<string?> Enrich(CloudEventData.CloudEventRequest ce) => Services.CompositionEnricher.EnrichAsync("choose-poster", ce, tenant, reader);

        Assert.That(await Enrich(Ce(id: "asset://render/" + uuid)), Does.StartWith("CorrelationId must be the render's uuid"));
        Assert.That(await Enrich(Ce()), Does.StartWith($"No render '{render}'"));
        reader.Assets.Add(new Contracts.Model.Composing.AssetDto { Id = render, TenantId = "someone-else", ProjectId = pid, Kind = "render", Status = "ready", StorageKey = "k", DurationSeconds = 14 });
        Assert.That(await Enrich(Ce()), Does.StartWith($"No render '{render}'"), "another tenant's render is no render of this one");
        reader.Assets.Clear();
        var asset = new Contracts.Model.Composing.AssetDto { Id = render, TenantId = tenant, ProjectId = pid, ProductionId = production, Kind = "render", Source = "renderer", Status = "rendering", StorageKey = $"{tenant}/{pid}/render/{uuid}", DurationSeconds = 14 };
        reader.Assets.Add(asset);
        Assert.That(await Enrich(Ce()), Does.Contain("is rendering").And.Contain("Read get-asset until it is ready"));
        asset.Status = "ready";
        Assert.That(await Enrich(Ce(at: 13.6)), Does.Contain("choose a moment from 0 to 13.5").And.Contain("14 s long"), "the length is rounded to the second: its last half second is kept clear");
        Assert.That(await Enrich(Ce(at: -1)), Does.Contain("is not inside the video"));
        var missing = Ce(); ((System.Text.Json.Nodes.JsonObject)missing.Data!).Remove("AtSeconds");
        Assert.That(await Enrich(missing), Does.StartWith("AtSeconds must be a number"));
        asset.DurationSeconds = null;
        Assert.That(await Enrich(Ce()), Does.Contain("no known length"));
        asset.DurationSeconds = 14;

        var ce = Ce(id: uuid.ToUpperInvariant(), at: 13.5);
        Assert.That(await Enrich(ce), Is.Null);
        var data = (System.Text.Json.Nodes.JsonObject)ce.Data!;
        Assert.That((data["CorrelationId"]!.GetValue<string>(), data["ProjectId"]!.GetValue<string>(), data["ProductionId"]!.GetValue<string>(), data["RenderAssetId"]!.GetValue<string>(), data["StorageKey"]!.GetValue<string>(), data["DurationSeconds"]!.GetValue<int>()),
            Is.EqualTo((uuid, pid, production, render, $"{tenant}/{pid}/render/{uuid}", 14)), "the render's own video, whatever the caller sent");
        var validator = new Services.AltPayloadValidator(new Services.ResourceElements(), new Tests.Fakes.RealSchemaProvider());
        Assert.That(validator.Validate("choose-poster/1.0", data.ToJsonString()).IsValid, Is.True, "the schema validated after the edge filled it in agrees");
        var whole = Ce(at: 7); Assert.That(await Enrich(whole), Is.Null, "a whole second is a moment too");
        Assert.That(validator.Validate("choose-poster/1.0", ((System.Text.Json.Nodes.JsonObject)whole.Data!).ToJsonString()).IsValid, Is.True);
        asset.PurgedAt = DateTime.UtcNow;
        Assert.That(await Enrich(Ce()), Does.Contain("removed from storage"));
    }

    [Test]
    public async Task Attach_captions_takes_one_SubRip_track_for_a_ready_adopted_render_of_the_project_and_says_why_not()
    {
        var reader = new Tests.Fakes.FakeDataReader();
        const string tenant = "t1"; const string pid = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f";
        const string render = "asset://render/c1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5f"; const string track = "asset://captions/f1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c62";
        CloudEventData.CloudEventRequest Ce(string project = pid, string forAsset = render, string asset = track, string type = "application/x-subrip") => new()
        {
            Data = new System.Text.Json.Nodes.JsonObject { ["CorrelationId"] = project, ["TenantId"] = tenant, ["ForAssetId"] = forAsset, ["AssetId"] = asset, ["ContentType"] = type, ["Bytes"] = 154 }
        };
        Task<string?> Enrich(CloudEventData.CloudEventRequest ce) => Services.CompositionEnricher.EnrichAsync("attach-captions", ce, tenant, reader);

        Assert.That(await Enrich(Ce(forAsset: "asset://capture/c1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5f")), Does.Contain("asset://render/"));
        Assert.That(await Enrich(Ce(asset: render)), Does.Contain("asset://captions/"));
        Assert.That(await Enrich(Ce(type: "text/plain")), Does.Contain("application/x-subrip (a .srt) or text/vtt (a .vtt)"));
        Assert.That(await Enrich(Ce(type: "text/vtt")), Does.StartWith("No render"), "a WebVTT track is taken (Sudio.Docs#25): the next check is the render");
        Assert.That(await Enrich(Ce()), Does.StartWith("No render"));

        var adopted = new Contracts.Model.Composing.AssetDto { Id = render, TenantId = tenant, ProjectId = pid, Kind = "render", Source = "upload", Status = "pending", StorageKey = "k/r" };
        reader.Assets.Add(adopted);
        Assert.That(await Enrich(Ce(project: "bbbbbbbb-0000-4000-8000-000000000009")), Does.Contain("belongs to project"));
        Assert.That(await Enrich(Ce()), Does.Contain("not ready yet"), "its words wait for its bytes");
        adopted.Status = "ready";
        adopted.Source = "renderer";
        Assert.That(await Enrich(Ce()), Does.Contain("cut by Sudio"), "a scripted cut has its words already; only an adopted render takes a track");
        adopted.Source = "upload";
        adopted.CaptionsBytes = 90;
        Assert.That(await Enrich(Ce()), Does.Contain("already has a subtitle track"), "one per render");
        adopted.CaptionsBytes = null;
        var earlier = new Contracts.Model.Composing.AssetDto { Id = "asset://captions/a1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c63", TenantId = tenant, ProjectId = pid, Kind = "captions", Source = "upload", Status = "pending", SourceAssetId = render };
        reader.Assets.Add(earlier);
        Assert.That(await Enrich(Ce()), Does.Contain("already has a track declared").And.Contain(earlier.Id), "a pending one is named, not silently ignored");
        earlier.Status = "failed";
        var ce = Ce(forAsset: render.ToUpperInvariant());
        Assert.That(await Enrich(ce), Is.Null, "a failed declaration is out of the way");
        Assert.That(((System.Text.Json.Nodes.JsonObject)ce.Data!)["ForAssetId"]!.GetValue<string>(), Is.EqualTo(render), "normalised");
        adopted.PurgedAt = DateTime.UtcNow;
        Assert.That(await Enrich(Ce()), Does.Contain("removed from storage"));

        // The purge of the render takes the track with it: it is Derived, like a transcript.
        adopted.PurgedAt = null;
        earlier.Status = "ready"; earlier.StorageKey = "k/r.srt"; earlier.Bytes = 154;
        var purge = new CloudEventData.CloudEventRequest { Data = new System.Text.Json.Nodes.JsonObject { ["CorrelationId"] = pid, ["TenantId"] = tenant, ["AssetId"] = render, ["Reason"] = "expired" } };
        Assert.That(await Services.CompositionEnricher.EnrichAsync("purge-asset", purge, "platform", reader), Is.Null);
        var derived = ((System.Text.Json.Nodes.JsonObject)purge.Data!)["Derived"]!.AsArray();
        Assert.That(derived.Select(d => d!["AssetId"]!.GetValue<string>()), Is.EqualTo(new[] { earlier.Id }));
    }

    [Test]
    public async Task A_scene_marks_several_steps_of_the_recording_it_is_cut_from_and_the_render_draws_each()
    {
        var reader = new Tests.Fakes.FakeDataReader();
        const string tenant = "t1"; const string pid = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f";
        const string footage = "asset://capture/a1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5d"; const string dashboard = "asset://capture/b2c3d4e5-f6a7-4b8c-9d0e-1f2a3b4c5d6e";
        const string script = "6dcde0d6-039d-4b7e-8b81-fc284261c80d";
        CloudEventData.CloudEventRequest Ce() => new() { Data = new System.Text.Json.Nodes.JsonObject { ["CorrelationId"] = "9a1b2c3d-4e5f-4a6b-8c7d-0e1f2a3b4c5d", ["TenantId"] = tenant, ["ProjectId"] = pid, ["ProductionId"] = Prod } };
        reader.Productions.Add(new Contracts.Model.Composing.ProductionDto { Id = Prod, TenantId = tenant, ProjectId = pid, Status = "draft", FootageAssetId = footage, ScriptId = script, Emphasis = true, BriefJson = Tests.Fakes.FakeDataReader.SomeBriefJson });
        reader.Projects.Add(new Contracts.Model.Composing.ProjectDto { Id = pid, TenantId = tenant, Status = "active" });
        // The footage is a recording brought in WITHOUT steps; the dashboard recording is the one with the five cards.
        reader.Assets.Add(new Contracts.Model.Composing.AssetDto { Id = footage, TenantId = tenant, ProjectId = pid, Kind = "capture", Status = "ready", Width = 1280, Height = 720, DurationSeconds = 60 });
        var cards = new Contracts.Model.Composing.AssetDto { Id = dashboard, TenantId = tenant, ProjectId = pid, Kind = "capture", Status = "ready", Width = 1920, Height = 1080, DurationSeconds = 20 };
        reader.Assets.Add(cards);
        reader.Scripts.Add(new Contracts.Model.Writing.ScriptDto
        {
            Id = script, TenantId = tenant, ProjectId = pid, CaptureId = footage, Status = "ready",
            Scenes =
            [
                new Contracts.Model.Writing.SceneDto { Index = 0, Title = "The five states", InMs = 0, OutMs = 12000, Narration = "Draft, pending, approved.", CaptureId = dashboard, EmphasisStep = 1, EmphasisSteps = [3, 1, 2, 9] },
                new Contracts.Model.Writing.SceneDto { Index = 1, Title = "Submit", InMs = 0, OutMs = 8000, Narration = "Now submit one." }
            ]
        });

        Assert.That(await Services.CompositionEnricher.EnrichAsync("render-production", Ce(), tenant, reader), Does.Contain("neither does any recording its scenes are cut from"), "no source with steps at all: said, as before");

        static Contracts.Model.Composing.AssetStepDto Click(int index, int atMs, int x) => new() { Index = index, Kind = "click", AtMs = atMs, Box = new Contracts.Model.Composing.AssetBoxDto { X = x, Y = 200, Width = 300, Height = 120 } };
        cards.Steps = [new Contracts.Model.Composing.AssetStepDto { Index = 0, Kind = "navigate", AtMs = 0 }, Click(1, 2000, 100), Click(2, 5000, 500), Click(3, 8000, 900), Click(9, 15000, 1300)];
        var ce = Ce();
        Assert.That(await Services.CompositionEnricher.EnrichAsync("render-production", ce, tenant, reader), Is.Null, "the footage has no steps and need not: the scene that marks is cut from a recording that does");
        var scenes = ((System.Text.Json.Nodes.JsonObject)ce.Data!)["Composition"]!["Scenes"]!.AsArray();
        var marks = scenes[0]!["Emphases"]!.AsArray();
        Assert.That(marks.Select(m => (m!["X"]!.GetValue<int>(), m["AtMs"]!.GetValue<int>())), Is.EqualTo(new[] { (100, 2000), (500, 5000), (900, 8000) }), "each where and when ITS OWN recording made it, in the recording's order; the one past the scene's end is not on screen");
        Assert.That(scenes[0]!["Emphasis"]!["X"]!.GetValue<int>(), Is.EqualTo(100), "the first is also said the old way, for a Renderer that knows one");
        Assert.That((scenes[0]!["SourceWidth"]!.GetValue<int>(), scenes[0]!["SourceHeight"]!.GetValue<int>()), Is.EqualTo((1920, 1080)), "mapped from the frame of the recording the marks were made in");
        Assert.That((scenes[1]!["Emphasis"], scenes[1]!["Emphases"]), Is.EqualTo(((System.Text.Json.Nodes.JsonNode?)null, (System.Text.Json.Nodes.JsonNode?)null)), "a scene that marks nothing draws nothing");
    }

    /// <summary>
    /// A SUPPORTING ASSET IN A NAMED ROLE (2026-09-18): the watermark. The edge says why an asset cannot take the
    /// role (the Composer would raise nothing), resolves a module key the way choose-footage does, copies the watermark onto the
    /// render's composition, holds the image against the sweep, and names the role when someone tries to remove it.
    /// </summary>
    [Test]
    public async Task A_watermark_is_attached_by_id_or_key_checked_copied_onto_the_render_and_held()
    {
        var reader = new Tests.Fakes.FakeDataReader();
        const string tenant = "t1"; const string pid = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f";
        const string footage = "asset://capture/a1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5d"; const string logo = "asset://image/b1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5e";
        CloudEventData.CloudEventRequest Attach(string? assetId = logo, string? key = null, string role = "watermark") => new()
        {
            Data = new System.Text.Json.Nodes.JsonObject { ["CorrelationId"] = Prod, ["TenantId"] = tenant, ["Role"] = role, ["AssetId"] = assetId, ["Key"] = key }
        };
        Task<string?> Enrich(CloudEventData.CloudEventRequest ce) => Services.CompositionEnricher.EnrichAsync("attach-asset", ce, tenant, reader);

        Assert.That(await Enrich(Attach()), Does.StartWith("No production"));
        var production = new Contracts.Model.Composing.ProductionDto { Id = Prod, TenantId = tenant, ProjectId = pid, Status = "draft", FootageAssetId = footage, BriefJson = Tests.Fakes.FakeDataReader.SomeBriefJson };
        reader.Productions.Add(production);
        reader.Projects.Add(new Contracts.Model.Composing.ProjectDto { Id = pid, TenantId = tenant, Status = "active" });
        Assert.That(await Enrich(Attach(role: "lower-third")), Does.Contain("Role must be watermark").And.Contain("describe-asset"), "a role exists only when the render has a behaviour for it; the rest is a tag");
        Assert.That(await Enrich(Attach()), Does.StartWith("No image"));
        var image = new Contracts.Model.Composing.AssetDto { Id = logo, TenantId = tenant, ProjectId = "0c1d2e3f-4a5b-4c6d-8e9f-0a1b2c3d4e5f", Kind = "image", Status = "pending", StorageKey = "k/logo", Bytes = 100 };
        reader.Assets.Add(image);
        Assert.That(await Enrich(Attach()), Does.Contain("belongs to another project"));
        image.ProjectId = pid;
        Assert.That(await Enrich(Attach()), Does.Contain("not ready yet"));
        image.Status = "ready";
        reader.Assets.Add(new Contracts.Model.Composing.AssetDto { Id = footage, TenantId = tenant, ProjectId = pid, Kind = "capture", Status = "ready", DurationSeconds = 20, Width = 1280, Height = 720 });
        Assert.That(await Enrich(Attach(assetId: footage)), Does.Contain("A watermark is an IMAGE").And.Contain("is a capture"));
        Assert.That(await Enrich(Attach()), Is.Null);

        // By its module key, the way choose-footage takes one; the key leaves the wire and the id is stamped.
        image.ModuleKey = "client-logo";
        var keyed = Attach(assetId: null, key: "client-logo");
        Assert.That(await Enrich(keyed), Is.Null);
        var sent = (System.Text.Json.Nodes.JsonObject)keyed.Data!;
        Assert.That((sent["AssetId"]!.GetValue<string>(), sent["Key"]), Is.EqualTo((logo, (System.Text.Json.Nodes.JsonNode?)null)));
        production.Status = "archived";
        Assert.That(await Enrich(Attach()), Does.Contain("archived"));
        production.Status = "draft";

        // The render's composition carries it, checked again: an image removed since is a refusal with the fix, not a render that ignored it.
        production.Attachments = [new Contracts.Model.Composing.AttachmentDto { Role = "watermark", AssetId = logo, Corner = "bottom-left", Scale = 0.2, Opacity = 0.5 }];
        CloudEventData.CloudEventRequest Render() => new() { Data = new System.Text.Json.Nodes.JsonObject { ["CorrelationId"] = "9a1b2c3d-4e5f-4a6b-8c7d-0e1f2a3b4c5d", ["TenantId"] = tenant, ["ProjectId"] = pid, ["ProductionId"] = Prod } };
        var render = Render();
        Assert.That(await Services.CompositionEnricher.EnrichAsync("render-production", render, tenant, reader), Is.Null);
        var mark = ((System.Text.Json.Nodes.JsonObject)render.Data!)["Composition"]!["Watermark"]!;
        Assert.That((mark["AssetId"]!.GetValue<string>(), mark["Corner"]!.GetValue<string>(), mark["Scale"]!.GetValue<double>(), mark["Opacity"]!.GetValue<double>()), Is.EqualTo((logo, "bottom-left", 0.2, 0.5)));
        image.PurgedAt = DateTime.UtcNow;
        Assert.That(await Services.CompositionEnricher.EnrichAsync("render-production", Render(), tenant, reader), Does.Contain("has been removed").And.Contain("detach-asset Role watermark"));
        image.PurgedAt = null;

        // Held like a slot: never swept from under the video that draws it, and removing it names the role.
        Assert.That(Contracts.Model.Composing.Holdings.Of([production], []).Holds(logo), Is.True, "a watermark nobody else uses is not on a clock");
        var remove = new CloudEventData.CloudEventRequest { Data = new System.Text.Json.Nodes.JsonObject { ["CorrelationId"] = pid, ["TenantId"] = tenant, ["AssetId"] = logo } };
        Assert.That(await Services.CompositionEnricher.EnrichAsync("remove-asset", remove, tenant, reader), Does.Contain("is its watermark").And.Contain("detach-asset Role watermark"));
    }

    /// <summary>
    /// THE PROOF SHEET (2026-09-18): a highlight is a box and a moment the recording kept, and nothing ever looked at them. The edge
    /// hands the Renderer the recording's frame and every step that kept a box, refuses what has nothing to prove with the way to
    /// get it, and never lets a caller's own boxes through.
    /// </summary>
    [Test]
    public async Task A_proof_sheet_is_asked_of_a_ready_recording_with_boxes_and_the_edge_hands_over_the_marks()
    {
        var reader = new Tests.Fakes.FakeDataReader();
        const string tenant = "t1"; const string pid = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f"; const string capture = "asset://capture/a1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5d";
        CloudEventData.CloudEventRequest Ce(string? captureId = capture, string? key = null) => new()
        {
            Data = new System.Text.Json.Nodes.JsonObject
            {
                ["CorrelationId"] = "7b1c2d3e-4f5a-4b6c-8d7e-0f1a2b3c4d5e", ["TenantId"] = tenant, ["ProjectId"] = pid, ["CaptureId"] = captureId, ["CaptureKey"] = key,
                ["Capture"] = new System.Text.Json.Nodes.JsonObject { ["Width"] = 10, ["Height"] = 10, ["Marks"] = new System.Text.Json.Nodes.JsonArray() }, ["Accent"] = "#ff0000"
            }
        };
        Task<string?> Enrich(CloudEventData.CloudEventRequest ce) => Services.CompositionEnricher.EnrichAsync("proof-marks", ce, tenant, reader);

        reader.Projects.Add(new Contracts.Model.Composing.ProjectDto { Id = pid, TenantId = tenant, Status = "active", Accent = "#2563eb" });
        Assert.That(await Enrich(Ce()), Does.StartWith("No capture"));
        var recording = new Contracts.Model.Composing.AssetDto { Id = capture, TenantId = tenant, ProjectId = pid, Kind = "capture", Status = "pending", StorageKey = "k", ModuleKey = "checkout" };
        reader.Assets.Add(recording);
        Assert.That(await Enrich(Ce()), Does.Contain("not ready"));
        recording.Status = "ready";
        Assert.That(await Enrich(Ce()), Does.Contain("frame is not known"), "a box cannot be mapped without the frame it was recorded in");
        recording.Width = 1280; recording.Height = 720;
        recording.Steps = [new Contracts.Model.Composing.AssetStepDto { Index = 0, Kind = "navigate", AtMs = 0 }, new Contracts.Model.Composing.AssetStepDto { Index = 2, Kind = "scroll", AtMs = 9000 }];
        Assert.That(await Enrich(Ce()), Does.Contain("No step of this recording kept a box").And.Contain("record-walkthrough").And.Contain("request-upload kind capture"), "nothing to prove, and the two ways to a recording with boxes");
        recording.Steps =
        [
            new Contracts.Model.Composing.AssetStepDto { Index = 0, Kind = "navigate", AtMs = 0 },
            new Contracts.Model.Composing.AssetStepDto { Index = 3, Kind = "click", AtMs = 6200, Box = new Contracts.Model.Composing.AssetBoxDto { X = 320, Y = 180, Width = 240, Height = 48 } },
            new Contracts.Model.Composing.AssetStepDto { Index = 1, Kind = "type", AtMs = 2100, Box = new Contracts.Model.Composing.AssetBoxDto { X = 100, Y = 300, Width = 400, Height = 40 } }
        ];
        var byKey = Ce(captureId: null, key: "checkout");
        Assert.That(await Enrich(byKey), Is.Null);
        var sent = (System.Text.Json.Nodes.JsonObject)byKey.Data!;
        Assert.That((sent["CaptureId"]!.GetValue<string>(), sent["CaptureKey"], sent["Accent"]!.GetValue<string>()), Is.EqualTo((capture, (System.Text.Json.Nodes.JsonNode?)null, "#2563eb")), "the key resolved and gone; the PROJECT's colour, never the caller's");
        var marks = sent["Capture"]!["Marks"]!.AsArray();
        Assert.That((sent["Capture"]!["Width"]!.GetValue<int>(), marks.Count), Is.EqualTo((1280, 2)), "the caller's own Capture is overwritten: the recording's frame, and only the steps that kept a box");
        Assert.That(marks.Select(m => (m!["Index"]!.GetValue<int>(), m["AtMs"]!.GetValue<int>(), m["X"]!.GetValue<int>())), Is.EqualTo(new[] { (1, 2100, 100), (3, 6200, 320) }), "in the order of the recording");

        recording.PurgedAt = DateTime.UtcNow;
        Assert.That(await Enrich(Ce()), Does.Contain("has been removed"));
        recording.PurgedAt = null; recording.Kind = "clip";
        Assert.That(await Enrich(Ce()), Does.Contain("is cut from a RECORDING"));
    }

    [Test]
    public async Task Submit_script_is_checked_scene_by_scene_with_the_reason_and_stamped_with_the_capture_without_needing_steps()
    {
        var reader = new Tests.Fakes.FakeDataReader();
        const string tenant = "t1"; const string pid = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f"; const string capture = "asset://capture/a1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5d";
        CloudEventData.CloudEventRequest Ce(params object[] scenes) => new()
        {
            Data = new System.Text.Json.Nodes.JsonObject
            {
                ["CorrelationId"] = "9a1b2c3d-4e5f-4a6b-8c7d-0e1f2a3b4c5d", ["TenantId"] = tenant, ["ProjectId"] = pid, ["CaptureId"] = capture,
                ["Scenes"] = System.Text.Json.JsonSerializer.SerializeToNode(scenes)
            }
        };
        object Scene(int inMs, int outMs, string narration = "Some words.", int? emphasis = null, string? title = "T", string? captureId = null) => new { Title = title, InMs = inMs, OutMs = outMs, Narration = narration, EmphasisStep = emphasis, CaptureId = captureId };

        Assert.That(await Services.CompositionEnricher.EnrichAsync("submit-script", Ce(Scene(0, 5000)), tenant, reader), Does.StartWith("No capture"));
        // A brought-in recording: ready, no steps, no measured length.
        var uploaded = new Contracts.Model.Composing.AssetDto { Id = capture, TenantId = tenant, ProjectId = pid, Kind = "capture", Source = "upload", Status = "pending", StorageKey = "k" };
        reader.Assets.Add(uploaded);
        Assert.That(await Services.CompositionEnricher.EnrichAsync("submit-script", Ce(Scene(0, 5000)), tenant, reader), Does.Contain("not ready"));
        uploaded.Status = "ready";
        Assert.That(await Services.CompositionEnricher.EnrichAsync("submit-script", Ce(), tenant, reader), Does.Contain("non-empty array"));
        Assert.That(await Services.CompositionEnricher.EnrichAsync("submit-script", Ce(Scene(0, 5000), Scene(4000, 9000)), tenant, reader), Does.Contain("never overlap"));
        Assert.That(await Services.CompositionEnricher.EnrichAsync("submit-script", Ce(Scene(3000, 3000)), tenant, reader), Does.Contain("must be after InMs"));
        Assert.That(await Services.CompositionEnricher.EnrichAsync("submit-script", Ce(Scene(0, 5000, "  ")), tenant, reader), Does.Contain("no Narration"));
        Assert.That(await Services.CompositionEnricher.EnrichAsync("submit-script", Ce(Scene(0, 5000, new string('w', 601))), tenant, reader), Does.Contain("601 characters"));
        Assert.That(await Services.CompositionEnricher.EnrichAsync("submit-script", Ce(Scene(0, 5000, emphasis: 1)), tenant, reader), Does.Contain("has no steps").And.Contain("request-upload Steps"), "an upload brought in without its recorder's steps has nothing to mark, and is told how to bring them");
        var ok = Ce(Scene(0, 5000), Scene(5000, 90000, title: null));
        Assert.That(await Services.CompositionEnricher.EnrichAsync("submit-script", ok, tenant, reader), Is.Null, "no measured length: the scenes define it");
        var stamped = (System.Text.Json.Nodes.JsonObject)ok.Data!;
        Assert.That((stamped["Capture"]!["DurationSeconds"]!.GetValue<int>(), stamped["Capture"]!["Steps"]!.AsArray().Count), Is.EqualTo((0, 0)));
        Assert.That(stamped["ModelProviderKeys"], Is.Null, "no writer is called: no keys travel");

        // A Synion-recorded capture: measured length and steps bound the scenes and the emphasis.
        uploaded.DurationSeconds = 14; uploaded.StepsJson = "[{\"index\":0,\"kind\":\"navigate\",\"atMs\":0},{\"index\":1,\"kind\":\"click\",\"text\":\"Key metrics\",\"atMs\":5200}]";
        Assert.That(await Services.CompositionEnricher.EnrichAsync("submit-script", Ce(Scene(0, 20000)), tenant, reader), Does.Contain("past the 14 seconds of the capture"));
        Assert.That(await Services.CompositionEnricher.EnrichAsync("submit-script", Ce(Scene(0, 5000, emphasis: 0)), tenant, reader), Does.Contain("not a click or type step"));
        Assert.That(await Services.CompositionEnricher.EnrichAsync("submit-script", Ce(Scene(0, 5200), Scene(5200, 14900, emphasis: 1)), tenant, reader), Does.Contain("needs room before the step").And.Contain("InMs 4200"),
            "a scene that BEGINS at its marked click leaves the mark no room (it leads into the click and ends at it): refused with the in-point that would work, never silently unmarked");
        var fits = Ce(Scene(0, 4200), Scene(4200, 14900, emphasis: 1));
        Assert.That(await Services.CompositionEnricher.EnrichAsync("submit-script", fits, tenant, reader), Is.Null, "a whole extra second is forgiven: lengths are whole seconds");
        Assert.That(((System.Text.Json.Nodes.JsonObject)fits.Data!)["Capture"]!["Steps"]!.AsArray().Count, Is.EqualTo(2));

        // A SCRIPT DRAWING ON MORE THAN ONE RECORDING (2026-09-18): the same door draft-script has had since 2026-09-17.
        const string second = "asset://capture/b2c3d4e5-f6a7-4b8c-9d0e-1f2a3b4c5d6e";
        Assert.That(await Services.CompositionEnricher.EnrichAsync("submit-script", Ce(Scene(0, 5000), Scene(0, 6000, captureId: second)), tenant, reader), Does.Contain("not a capture, clip, render or picture of this tenant"));
        var other = new Contracts.Model.Composing.AssetDto { Id = second, TenantId = tenant, ProjectId = "0c1d2e3f-4a5b-4c6d-8e9f-0a1b2c3d4e5f", Kind = "capture", Source = "upload", Status = "pending", StorageKey = "k2", DurationSeconds = 9 };
        reader.Assets.Add(other);
        Assert.That(await Services.CompositionEnricher.EnrichAsync("submit-script", Ce(Scene(0, 5000), Scene(0, 6000, captureId: second)), tenant, reader), Does.Contain("belongs to another project"));
        other.ProjectId = pid;
        Assert.That(await Services.CompositionEnricher.EnrichAsync("submit-script", Ce(Scene(0, 5000), Scene(0, 6000, captureId: second)), tenant, reader), Does.Contain("not ready yet"));
        other.Status = "ready";
        Assert.That(await Services.CompositionEnricher.EnrichAsync("submit-script", Ce(Scene(0, 5000), Scene(0, 12000, captureId: second)), tenant, reader), Does.Contain("past the 9 seconds of the recording"), "measured against the recording THAT scene is cut from, not the script's own");
        Assert.That(await Services.CompositionEnricher.EnrichAsync("submit-script", Ce(Scene(0, 5000, captureId: second), Scene(2000, 6000, captureId: second)), tenant, reader), Does.Contain("of the same one"), "the scenes of one recording still run in order");
        Assert.That(await Services.CompositionEnricher.EnrichAsync("submit-script", Ce(Scene(0, 5000), Scene(0, 6000, captureId: second, emphasis: 1)), tenant, reader), Does.Contain("has no steps").And.Contain(second), "a step is a step of the recording THE SCENE is cut from (2026-09-18): this one has none, and it is named");

        // SEVERAL MARKS, ON ANY SCENE (2026-09-18). The second recording gains steps, and a scene cut from it marks three of them in
        // turn under one narration - what used to take a whole extra production rendered as a module.
        other.Steps =
        [
            new Contracts.Model.Composing.AssetStepDto { Index = 0, Kind = "navigate", AtMs = 0 },
            new Contracts.Model.Composing.AssetStepDto { Index = 1, Kind = "click", AtMs = 1000 }, new Contracts.Model.Composing.AssetStepDto { Index = 2, Kind = "click", AtMs = 2500 },
            new Contracts.Model.Composing.AssetStepDto { Index = 3, Kind = "type", AtMs = 4000 }, new Contracts.Model.Composing.AssetStepDto { Index = 4, Kind = "click", AtMs = 8000 }
        ];
        object Lit(int inMs, int outMs, params int[] marks) => new { Title = "T", InMs = inMs, OutMs = outMs, Narration = "Some words.", CaptureId = second, EmphasisSteps = marks };
        var lit = Ce(Scene(0, 5000), Lit(0, 6000, 1, 2, 3));
        Assert.That(await Services.CompositionEnricher.EnrichAsync("submit-script", lit, tenant, reader), Is.Null, "three steps of ITS OWN recording, each inside the scene");
        var sourcesStamped = ((System.Text.Json.Nodes.JsonObject)lit.Data!)["Sources"]!.AsArray();
        Assert.That((sourcesStamped.Count, sourcesStamped[0]!["CaptureId"]!.GetValue<string>(), sourcesStamped[0]!["Capture"]!["Steps"]!.AsArray().Count), Is.EqualTo((1, second, 5)), "the other recording's steps travel to the ScreenWriter the way the first one's do: the component reads no asset");
        Assert.That(await Services.CompositionEnricher.EnrichAsync("submit-script", Ce(Scene(0, 5000), Lit(0, 6000, 1, 4)), tenant, reader), Does.Contain("outside the scene").And.Contain("8000 ms"), "a mark that would never be on screen is said, not dropped");
        Assert.That(await Services.CompositionEnricher.EnrichAsync("submit-script", Ce(Scene(0, 5000), Lit(900, 6000, 1)), tenant, reader), Does.Contain("needs room before the step").And.Contain("InMs 0"), "the mark leads into the click and ends at it: a step 100 ms into its scene has no room, and the fix is named");
        Assert.That(await Services.CompositionEnricher.EnrichAsync("submit-script", Ce(Scene(0, 5000), Lit(0, 6000, 0)), tenant, reader), Does.Contain("not a click or type step"));
        Assert.That(await Services.CompositionEnricher.EnrichAsync("submit-script", Ce(Scene(0, 5000), Lit(0, 6000, Enumerable.Range(1, 13).ToArray())), tenant, reader), Does.Contain("up to 12"));
        Assert.That(await Services.CompositionEnricher.EnrichAsync("submit-script", Ce(Scene(0, 5000), new { Title = "T", InMs = 0, OutMs = 6000, Narration = "w", CaptureId = second, EmphasisSteps = "1,2" }), tenant, reader), Does.Contain("list of step indexes"), "read by its kind: a 500 is not a reason");
        var forged = Ce(Scene(0, 5000));
        ((System.Text.Json.Nodes.JsonObject)forged.Data!)["Sources"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject { ["CaptureId"] = second });
        Assert.That(await Services.CompositionEnricher.EnrichAsync("submit-script", forged, tenant, reader), Is.Null);
        Assert.That(((System.Text.Json.Nodes.JsonObject)forged.Data!)["Sources"], Is.Null, "always overwritten: a caller never hands the ScreenWriter steps of its own making");

        var across = Ce(Scene(0, 5200, emphasis: 1), Scene(0, 6000, captureId: second), Scene(5200, 9000), Scene(6000, 9500, captureId: second));
        Assert.That(await Services.CompositionEnricher.EnrichAsync("submit-script", across, tenant, reader), Is.Null, "a cut leaves a recording and comes back: each one keeps its own clock");
        var cut = ((System.Text.Json.Nodes.JsonObject)across.Data!)["Scenes"]!.AsArray();
        Assert.That(cut.Select(s => s!["CaptureId"]?.GetValue<string>()), Is.EqualTo(new[] { null, second, null, second }), "the recording travels with the scene, lower-cased");

        // A scene naming the script's OWN capture is not a second timeline: it is folded back, so the aggregate keys them together.
        var folded = Ce(Scene(0, 5000), Scene(5000, 9000, captureId: capture.ToUpperInvariant()));
        Assert.That(await Services.CompositionEnricher.EnrichAsync("submit-script", folded, tenant, reader), Is.Null);
        Assert.That(((System.Text.Json.Nodes.JsonObject)folded.Data!)["Scenes"]![1]!["CaptureId"], Is.Null, "the script's own capture named on a scene is dropped, not counted as another recording");
        Assert.That(await Services.CompositionEnricher.EnrichAsync("submit-script", Ce(Scene(0, 5000), Scene(2000, 9000, captureId: capture)), tenant, reader), Does.Contain("never overlap"), "folded back means it overlaps like any scene of the capture");

        // THE SCENE CEILING (Scripts.MaxScenes): 20 → 60 (2026-09-17) → 120 (2026-09-19) → 240 (2026-09-22, when a walkthrough
        // module became TWO scenes: an Explanation that speaks and an Action that does not).
        uploaded.DurationSeconds = 130;
        object[] Many(int n) => Enumerable.Range(0, n).Select(i => Scene(i * 500, i * 500 + 500)).ToArray();
        Assert.That(await Services.CompositionEnricher.EnrichAsync("submit-script", Ce(Many(240)), tenant, reader), Is.Null, "a real product journey written as modules runs to hundreds of scenes");
        Assert.That(await Services.CompositionEnricher.EnrichAsync("submit-script", Ce(Many(241)), tenant, reader), Does.Contain("241 scenes is too many: a script holds up to 240"));

        // THE SHORTEST SCENE (Timeline.MinSceneMs): the edge said yes to 460 ms scenes and the Renderer dropped the cut without a word.
        Assert.That(await Services.CompositionEnricher.EnrichAsync("submit-script", Ce(Scene(0, 5000), Scene(5000, 5460)), tenant, reader), Does.Contain("Scene 2 is 460 ms long").And.Contain("at least 500 ms"));
        Assert.That(await Services.CompositionEnricher.EnrichAsync("submit-script", Ce(Scene(0, 5000), Scene(5000, 5500)), tenant, reader), Is.Null, "the minimum itself is a scene");
    }

    [Test]
    public async Task Submit_script_names_the_scene_field_that_came_in_as_the_wrong_type_instead_of_throwing()
    {
        var reader = new Tests.Fakes.FakeDataReader();
        const string tenant = "t1"; const string pid = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f"; const string capture = "asset://capture/a1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5d";
        reader.Assets.Add(new Contracts.Model.Composing.AssetDto
        {
            Id = capture, TenantId = tenant, ProjectId = pid, Kind = "capture", Source = "upload", Status = "ready", StorageKey = "k",
            DurationSeconds = 14, StepsJson = "[{\"index\":1,\"kind\":\"click\",\"text\":\"Key metrics\",\"atMs\":5200}]"
        });
        CloudEventData.CloudEventRequest Ce(params object[] scenes) => new()
        {
            Data = new System.Text.Json.Nodes.JsonObject
            {
                ["CorrelationId"] = "9a1b2c3d-4e5f-4a6b-8c7d-0e1f2a3b4c5d", ["TenantId"] = tenant, ["ProjectId"] = pid, ["CaptureId"] = capture,
                ["Scenes"] = System.Text.Json.JsonSerializer.SerializeToNode(scenes)
            }
        };
        Task<string?> Refusal(params object[] scenes) => Services.CompositionEnricher.EnrichAsync("submit-script", Ce(scenes), tenant, reader);
        object Plain() => new { InMs = 0, OutMs = 5000, Narration = "Some words." };

        // The scenes are the CALLER'S objects and this runs BEFORE the schema is checked (BestController: EnrichAsync, then
        // Process), where anything that is not an InvalidPayloadException leaves BestExceptionFilter as a 500 INTERNAL_ERROR.
        // So a field of the wrong type is refused here BY NAME, not thrown out of JsonNode.GetValue<T> with nothing to act on.
        Assert.That(await Refusal(new { InMs = "0", OutMs = 5000, Narration = "Some words." }), Is.EqualTo("Scene 1's InMs must be a whole number of milliseconds."));
        Assert.That(await Refusal(Plain(), new { InMs = 5000, OutMs = 9000.5, Narration = "More words." }), Is.EqualTo("Scene 2's OutMs must be a whole number of milliseconds."), "half a millisecond is no more a whole number than \"0\" is");
        Assert.That(await Refusal(new { InMs = 0, OutMs = 5000, Narration = 7 }), Is.EqualTo("Scene 1's Narration must be text."));
        Assert.That(await Refusal(Plain(), new { Title = true, InMs = 5000, OutMs = 9000, Narration = "More words." }), Is.EqualTo("Scene 2's Title must be text."));
        Assert.That(await Refusal(new { InMs = 0, OutMs = 5000, Narration = "Some words.", CaptureId = 123 }), Is.EqualTo("Scene 1's CaptureId must be text."), "the recording a scene names is read before any store, so it is checked before any store too");
        Assert.That(await Refusal(new { InMs = 0, OutMs = 5000, Narration = "Some words.", EmphasisStep = "1" }), Is.EqualTo("Scene 1's EmphasisStep must be the index of one of the capture's steps."));

        // The command's own fields are read the same way: a wrong one is the refusal that names what is missing, never a 500.
        var wrongCapture = Ce(Plain());
        ((System.Text.Json.Nodes.JsonObject)wrongCapture.Data!)["CaptureId"] = 123;
        Assert.That(await Services.CompositionEnricher.EnrichAsync("submit-script", wrongCapture, tenant, reader), Is.EqualTo("CaptureId must be text."));

        // And a script whose fields are all of the right kind still passes, stamped with the capture as before.
        var ok = Ce(new { Title = "Opening", InMs = 0, OutMs = 5200, Narration = "Some words.", EmphasisStep = 1 });
        Assert.That(await Services.CompositionEnricher.EnrichAsync("submit-script", ok, tenant, reader), Is.Null);
        Assert.That(((System.Text.Json.Nodes.JsonObject)ok.Data!)["Capture"]!["DurationSeconds"]!.GetValue<int>(), Is.EqualTo(14));
    }

    [Test]
    public void The_brief_rides_the_production_wire_whole_and_reads_null_until_recorded()
    {
        var bare = new Contracts.Model.Composing.ProductionDto { Id = Prod, TenantId = "t1", ProjectId = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f", Name = "one", Status = "draft" };
        var wire = System.Text.Json.JsonSerializer.SerializeToNode(Services.Queries.ProductionQueries.ToWire(bare))!;
        Assert.That((wire["brief"], wire["basedOn"]), Is.EqualTo(((System.Text.Json.Nodes.JsonNode?)null, (System.Text.Json.Nodes.JsonNode?)null)), "null, not absent: an agent reads 'not yet' and knows the command");

        var briefed = new Contracts.Model.Composing.ProductionDto { Id = Prod, TenantId = "t1", ProjectId = bare.ProjectId, Name = "two", Status = "draft", BriefJson = Tests.Fakes.FakeDataReader.SomeBriefJson, BasedOn = "9c3a7f4e-5d6b-4e8f-a0b1-2c3d4e5f6a7b" };
        wire = System.Text.Json.JsonSerializer.SerializeToNode(Services.Queries.ProductionQueries.ToWire(briefed))!;
        var brief = wire["brief"]!;
        Assert.That(brief["request"]!.GetValue<string>(), Does.StartWith("Make a short tutorial"));
        Assert.That(brief["summary"]!.GetValue<string>(), Does.Contain("look warm"));
        Assert.That(brief["recordedAt"]!.GetValue<DateTime>(), Is.EqualTo(new DateTime(2026, 9, 16, 10, 0, 0, DateTimeKind.Utc)));
        Assert.That(brief["decisions"]!.AsArray().Select(d => d!["text"]!.GetValue<string>()), Is.EqualTo(new[] { "Warm look instead of clean: clean felt cold for onboarding." }));
        Assert.That(wire["basedOn"]!.GetValue<string>(), Is.EqualTo("9c3a7f4e-5d6b-4e8f-a0b1-2c3d4e5f6a7b"));
    }

    [Test]
    public async Task Start_production_based_on_another_is_checked_at_the_edge_and_copies_only_the_purpose()
    {
        var reader = new Tests.Fakes.FakeDataReader();
        const string tenant = "t1"; const string pid = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f"; const string other = "bbbbbbbb-0000-4000-8000-000000000009";
        CloudEventData.CloudEventRequest Ce(string? basedOn, string project = pid, string? purpose = null) => new()
        {
            Data = new System.Text.Json.Nodes.JsonObject { ["CorrelationId"] = "9a1b2c3d-4e5f-4a6b-8c7d-0e1f2a3b4c5d", ["TenantId"] = tenant, ["ProjectId"] = project, ["Name"] = "Another one", ["Purpose"] = purpose, ["BasedOn"] = basedOn }
        };
        Assert.That(await Services.CompositionEnricher.EnrichAsync("start-production", Ce(null), tenant, reader), Is.Null, "no BasedOn: a plain start passes through untouched");
        Assert.That(await Services.CompositionEnricher.EnrichAsync("start-production", Ce("not-a-uuid"), tenant, reader), Does.Contain("uuid"));
        Assert.That(await Services.CompositionEnricher.EnrichAsync("start-production", Ce(Prod), tenant, reader), Does.Contain("not a production of this tenant").And.Contain("record-brief"), "the refusal names the way to start from a brief read elsewhere");
        reader.Productions.Add(new Contracts.Model.Composing.ProductionDto { Id = Prod, TenantId = tenant, ProjectId = pid, Name = "Getting started", Purpose = "onboarding", Status = "rendered", BriefJson = Tests.Fakes.FakeDataReader.SomeBriefJson });
        Assert.That(await Services.CompositionEnricher.EnrichAsync("start-production", Ce(Prod, other), tenant, reader), Does.Contain("belongs to project"), "varied inside its own project");
        var ce = Ce(Prod.ToUpperInvariant());
        Assert.That(await Services.CompositionEnricher.EnrichAsync("start-production", ce, tenant, reader), Is.Null);
        var data = (System.Text.Json.Nodes.JsonObject)ce.Data!;
        Assert.That((data["BasedOn"]!.GetValue<string>(), data["Purpose"]!.GetValue<string>()), Is.EqualTo((Prod, "onboarding")), "lineage normalised, the purpose copied when omitted");
        Assert.That(data["Request"], Is.Null, "the brief is NOT copied: the agent reads it, confirms the changes and records its own");
        var kept = Ce(Prod, purpose: "demo");
        Assert.That(await Services.CompositionEnricher.EnrichAsync("start-production", kept, tenant, reader), Is.Null);
        Assert.That(((System.Text.Json.Nodes.JsonObject)kept.Data!)["Purpose"]!.GetValue<string>(), Is.EqualTo("demo"), "a purpose given stands");
    }

    [Test]
    public async Task Render_production_carries_the_chosen_intro_card_only_when_it_is_a_ready_clip_of_the_project()
    {
        var reader = new Tests.Fakes.FakeDataReader();
        const string tenant = "t1"; const string pid = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f"; const string card = "asset://clip/8d3e2f1b-4c5d-4e6f-9a0b-1c2d3e4f5a6b";
        CloudEventData.CloudEventRequest Ce() => new() { Data = new System.Text.Json.Nodes.JsonObject { ["CorrelationId"] = "9a1b2c3d-4e5f-4a6b-8c7d-0e1f2a3b4c5d", ["TenantId"] = tenant, ["ProjectId"] = pid, ["ProductionId"] = Prod } };
        reader.Projects.Add(new Contracts.Model.Composing.ProjectDto { Id = pid, TenantId = tenant, Status = "draft" });
        reader.Productions.Add(new Contracts.Model.Composing.ProductionDto { Id = Prod, TenantId = tenant, ProjectId = pid, Status = "draft", FootageAssetId = "asset://capture/a1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5d", IntroAssetId = card, BriefJson = Tests.Fakes.FakeDataReader.SomeBriefJson });
        Assert.That(await Services.CompositionEnricher.EnrichAsync("render-production", Ce(), tenant, reader), Does.Contain("does not exist").And.Contain("drop-intro"));
        var asset = new Contracts.Model.Composing.AssetDto { Id = card, TenantId = tenant, ProjectId = "bbbbbbbb-0000-4000-8000-000000000009", Kind = "clip", Status = "ready" };
        reader.Assets.Add(asset);
        Assert.That(await Services.CompositionEnricher.EnrichAsync("render-production", Ce(), tenant, reader), Does.Contain("not a clip of this project"));
        asset.ProjectId = pid; asset.Status = "pending";
        Assert.That(await Services.CompositionEnricher.EnrichAsync("render-production", Ce(), tenant, reader), Does.Contain("not ready"));
        asset.Status = "ready";
        var ce = Ce();
        Assert.That(await Services.CompositionEnricher.EnrichAsync("render-production", ce, tenant, reader), Is.Null);
        Assert.That(((System.Text.Json.Nodes.JsonObject)ce.Data!)["Composition"]!["IntroAssetId"]!.GetValue<string>(), Is.EqualTo(card));
    }

    [Test]
    public async Task Design_card_takes_the_projects_brand_kit_for_what_the_agent_omits_and_accepts_a_logo_only_when_it_is_a_ready_image_of_the_project()
    {
        var reader = new Tests.Fakes.FakeDataReader();
        const string tenant = "t1"; const string pid = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f"; const string logo = "asset://image/086c1529-14a4-4a59-9989-2dcbbccc7f7e";
        CloudEventData.CloudEventRequest Ce(string? logoId, string? accent = null) { var d = new System.Text.Json.Nodes.JsonObject { ["CorrelationId"] = "8d3e2f1b-4c5d-4e6f-9a0b-1c2d3e4f5a6b", ["TenantId"] = tenant, ["ProjectId"] = pid, ["Title"] = "x" }; if (logoId is not null) d["LogoAssetId"] = logoId; if (accent is not null) d["Accent"] = accent; return new() { Data = d }; }
        System.Text.Json.Nodes.JsonObject Data(CloudEventData.CloudEventRequest ce) => (System.Text.Json.Nodes.JsonObject)ce.Data!;
        Assert.That(await Services.CompositionEnricher.EnrichAsync("design-card", Ce(null), tenant, reader), Does.StartWith("No project"), "a card needs its project");
        var project = new Contracts.Model.Composing.ProjectDto { Id = pid, TenantId = tenant, Status = "draft", Name = "Acme Cloud" };
        reader.Projects.Add(project);
        var bare = Ce(null);
        Assert.That(await Services.CompositionEnricher.EnrichAsync("design-card", bare, tenant, reader), Is.Null, "no logo, no brand kit: nothing to check");
        Assert.That((Data(bare)["Accent"], Data(bare)["LogoAssetId"], Data(bare)["Brand"]!.GetValue<string>()), Is.EqualTo(((System.Text.Json.Nodes.JsonNode?)null, (System.Text.Json.Nodes.JsonNode?)null, "Acme Cloud")), "the project's name stands in for Brand");

        Assert.That(await Services.CompositionEnricher.EnrichAsync("design-card", Ce(logo), tenant, reader), Does.Contain("import-asset"));
        var asset = new Contracts.Model.Composing.AssetDto { Id = logo, TenantId = tenant, ProjectId = "bbbbbbbb-0000-4000-8000-000000000009", Kind = "image", Status = "ready" };
        reader.Assets.Add(asset);
        Assert.That(await Services.CompositionEnricher.EnrichAsync("design-card", Ce(logo), tenant, reader), Does.Contain("of this project"));
        asset.ProjectId = pid; asset.Status = "pending";
        Assert.That(await Services.CompositionEnricher.EnrichAsync("design-card", Ce(logo), tenant, reader), Does.Contain("not ready"));
        asset.Status = "ready";
        Assert.That(await Services.CompositionEnricher.EnrichAsync("design-card", Ce(logo), tenant, reader), Is.Null);

        // The brand kit stands in for what the agent omits; what the agent gives wins.
        project.Accent = "#2563eb"; project.LogoAssetId = logo;
        var kit = Ce(null);
        Assert.That(await Services.CompositionEnricher.EnrichAsync("design-card", kit, tenant, reader), Is.Null);
        Assert.That((Data(kit)["Accent"]!.GetValue<string>(), Data(kit)["LogoAssetId"]!.GetValue<string>(), Data(kit)["Brand"]!.GetValue<string>()), Is.EqualTo(("#2563eb", logo, "Acme Cloud")));
        var own = Ce(null, "#ff8800");
        Assert.That(await Services.CompositionEnricher.EnrichAsync("design-card", own, tenant, reader), Is.Null);
        Assert.That(Data(own)["Accent"]!.GetValue<string>(), Is.EqualTo("#ff8800"));
        asset.Status = "pending";
        Assert.That(await Services.CompositionEnricher.EnrichAsync("design-card", Ce(null), tenant, reader), Does.Contain("not ready"), "the kit's logo is checked like a given one");
        project.Status = "archived";
        Assert.That(await Services.CompositionEnricher.EnrichAsync("design-card", Ce(null), tenant, reader), Does.Contain("archived"));
    }

    [Test]
    public void A_pending_asset_tells_the_agent_how_long_to_wait_by_kind_and_a_ready_one_says_nothing()
    {
        int? Hint(string kind, string status) => Services.Queries.ProjectQueries.RetryAfterSeconds(new Contracts.Model.Composing.AssetDto { Id = $"asset://{kind}/1", Kind = kind, Status = status });
        Assert.That((Hint("capture", "pending"), Hint("render", "pending"), Hint("narration", "pending"), Hint("clip", "pending"), Hint("image", "pending")), Is.EqualTo(((int?)10, (int?)10, (int?)5, (int?)3, (int?)3)));
        Assert.That((Hint("capture", "ready"), Hint("render", "failed")), Is.EqualTo(((int?)null, (int?)null)));
        var wire = System.Text.Json.JsonSerializer.SerializeToNode(Services.Queries.ProjectQueries.ToWire(new Contracts.Model.Composing.AssetDto { Id = "asset://render/1", Kind = "render", Status = "pending", CreatedAt = DateTime.UtcNow }, DateTime.UtcNow))!;
        Assert.That(wire["retryAfterSeconds"]!.GetValue<int>(), Is.EqualTo(10));
    }

    [Test]
    public async Task Archive_production_is_refused_for_an_unknown_or_archived_production_and_routed_to_the_project_for_a_legacy_video()
    {
        const string tenant = "6f2a1c4e-1111-4bbb-9ccc-000000000001";
        const string pid = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f";
        const string legacy = "83a8945e-6507-5456-91f1-0994be428ad2";
        const string prod = "5c1d9e2a-7b3f-4a8c-9d0e-1f2a3b4c5d6e";
        var reader = new Tests.Fakes.FakeDataReader();
        reader.Productions.Add(new Contracts.Model.Composing.ProductionDto { Id = legacy, CorrelationId = pid, TenantId = tenant, ProjectId = pid, Status = "rendered" });
        reader.Productions.Add(new Contracts.Model.Composing.ProductionDto { Id = prod, CorrelationId = prod, TenantId = tenant, ProjectId = pid, Status = "archived" });
        CloudEventData.CloudEventRequest Ce(string id) => new() { Id = Guid.NewGuid().ToString(), Type = "ArchiveProduction", Source = new Uri("composer", UriKind.Relative), DataContentType = "application/json", DataSchema = new Uri("archive-production/1.0", UriKind.Relative), Data = new System.Text.Json.Nodes.JsonObject { ["CorrelationId"] = id, ["TenantId"] = tenant } };

        Assert.That(await Services.CompositionEnricher.EnrichAsync("archive-production", Ce(Guid.NewGuid().ToString()), tenant, reader), Does.StartWith("No production"));
        Assert.That(await Services.CompositionEnricher.EnrichAsync("archive-production", Ce(prod), tenant, reader), Does.Contain("already archived"));
        var ce = Ce(legacy);
        Assert.That(await Services.CompositionEnricher.EnrichAsync("archive-production", ce, tenant, reader), Is.Null);
        var data = (System.Text.Json.Nodes.JsonObject)ce.Data!;
        Assert.That(data["Legacy"]!["ProjectId"]!.GetValue<string>(), Is.EqualTo(pid), "the project closes its own video");
    }

    /// <summary>
    /// draft-script may be given MORE RECORDINGS to write across (2026-09-17). The writer reads no asset and neither does the
    /// aggregate, so the edge checks each one as it checks the first - this project's, a capture, ready, with steps - and
    /// stamps its steps in. A recording named twice is refused: the writer must not see one thing under two letters.
    /// </summary>
    [Test]
    public async Task Draft_script_checks_and_stamps_every_recording_it_is_given()
    {
        const string tenant = "6f2a1c4e-1111-4bbb-9ccc-000000000001";
        const string project = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f";
        const string first = "asset://capture/aaaaaaaa-1111-4222-8333-44444444444a";
        const string second = "asset://capture/aaaaaaaa-1111-4222-8333-44444444444b";
        const string elsewhere = "asset://capture/aaaaaaaa-1111-4222-8333-44444444444c";
        const string notReady = "asset://capture/aaaaaaaa-1111-4222-8333-44444444444d";
        var reader = new Tests.Fakes.FakeDataReader();
        Contracts.Model.Composing.AssetDto Capture(string id, string inProject, string status = "ready") => new()
        {
            Id = id, TenantId = tenant, ProjectId = inProject, Kind = "capture", Status = status, DurationSeconds = 12,
            Steps = [new Contracts.Model.Composing.AssetStepDto { Index = 0, Kind = "click", AtMs = 0, Text = "Go" }]
        };
        reader.Assets.AddRange([Capture(first, project), Capture(second, project), Capture(elsewhere, "9f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f"), Capture(notReady, project, "pending")]);

        async Task<(string? Refusal, System.Text.Json.Nodes.JsonObject Data)> Draft(params string[] also)
        {
            var data = new System.Text.Json.Nodes.JsonObject
            {
                ["CorrelationId"] = Guid.NewGuid().ToString(), ["TenantId"] = tenant, ["ProjectId"] = project,
                ["CaptureId"] = first, ["Intent"] = "show the flow"
            };
            if (also.Length > 0)
                data["AlsoFrom"] = new System.Text.Json.Nodes.JsonArray(also.Select(a => (System.Text.Json.Nodes.JsonNode)new System.Text.Json.Nodes.JsonObject { ["CaptureId"] = a }).ToArray());
            var ce = new CloudEventData.CloudEventRequest
            {
                Id = Guid.NewGuid().ToString(), Type = "DraftScript", Source = new Uri("screenwriter", UriKind.Relative),
                DataContentType = "application/json", DataSchema = new Uri("draft-script/1.0", UriKind.Relative), Data = data
            };
            var refusal = await Services.CompositionEnricher.EnrichAsync("draft-script", ce, tenant, reader);
            return (refusal, (System.Text.Json.Nodes.JsonObject)ce.Data!);
        }

        var (none, one) = await Draft();
        Assert.That(none, Is.Null);
        Assert.That(one["Capture"]!["Steps"]!.AsArray(), Has.Count.EqualTo(1), "the first recording's steps, as always");

        var (okTwo, two) = await Draft(second);
        Assert.That(okTwo, Is.Null);
        Assert.That(two["AlsoFrom"]![0]!["Capture"]!["Steps"]!.AsArray(), Has.Count.EqualTo(1), "and the second's, stamped the same way");

        Assert.That((await Draft(elsewhere)).Refusal, Does.Contain("another project"));
        Assert.That((await Draft(notReady)).Refusal, Does.Contain("not ready"));
        Assert.That((await Draft("asset://capture/aaaaaaaa-1111-4222-8333-44444444444f")).Refusal, Does.StartWith("No capture"));
        Assert.That((await Draft(second, second)).Refusal, Does.Contain("twice"));
        Assert.That((await Draft(first)).Refusal, Does.Contain("twice"), "the script's own recording is already offered");
    }

    /// <summary>
    /// A type step with no way to find its field would be dropped by the aggregate and read as a 202 with no recording, so
    /// the edge refuses it. Either way of naming the field is enough: Label, or Near for a box the site never named.
    /// </summary>
    [Test]
    public async Task A_type_step_with_neither_a_label_nor_a_near_is_refused_at_the_edge()
    {
        const string tenant = "6f2a1c4e-1111-4bbb-9ccc-000000000001";
        const string project = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f";
        var reader = new Tests.Fakes.FakeDataReader();

        Task<string?> Script(params System.Text.Json.Nodes.JsonObject[] steps)
        {
            var ce = new CloudEventData.CloudEventRequest
            {
                Id = Guid.NewGuid().ToString(), Type = "RecordWalkthrough", Source = new Uri("capturer", UriKind.Relative),
                DataContentType = "application/json", DataSchema = new Uri("record-walkthrough/1.0", UriKind.Relative),
                Data = new System.Text.Json.Nodes.JsonObject
                {
                    ["CorrelationId"] = Guid.NewGuid().ToString(), ["TenantId"] = tenant, ["ProjectId"] = project,
                    ["StartUrl"] = "https://dotquant.io/", ["Steps"] = new System.Text.Json.Nodes.JsonArray(steps.Cast<System.Text.Json.Nodes.JsonNode>().ToArray())
                }
            };
            return Services.CompositionEnricher.EnrichAsync("record-walkthrough", ce, tenant, reader);
        }
        System.Text.Json.Nodes.JsonObject Step(string kind, string? label = null, string? near = null) =>
            new() { ["Kind"] = kind, ["Text"] = "34", ["Label"] = label, ["Near"] = near };

        Assert.That(await Script(Step("type", label: "Amount")), Is.Null, "named by its label");
        Assert.That(await Script(Step("type", near: "Mileage")), Is.Null, "named by what it sits beside");
        Assert.That(await Script(Step("click")), Is.Null, "a click is not a type step");
        Assert.That(await Script(Step("type")), Does.Contain("Near"), "neither: refused, and the refusal names both ways out");
        Assert.That(await Script(Step("type", near: "   ")), Does.Contain("Label"), "and whitespace is not an answer");
    }

    /// <summary>
    /// A rename the aggregate would drop on the floor is refused at the edge instead: the Composer is silent on a no-op, so
    /// without these an agent gets a 202 and an unchanged name and has no way to tell which of the two happened.
    /// </summary>
    [Test]
    public async Task Rename_is_refused_for_an_unknown_archived_or_pre_productions_target_and_for_a_name_with_nothing_in_it()
    {
        const string tenant = "6f2a1c4e-1111-4bbb-9ccc-000000000001";
        const string open = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f";
        const string closed = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c40";
        const string legacy = "83a8945e-6507-5456-91f1-0994be428ad2";
        const string prod = "5c1d9e2a-7b3f-4a8c-9d0e-1f2a3b4c5d6e";
        var reader = new Tests.Fakes.FakeDataReader();
        reader.Projects.Add(new Contracts.Model.Composing.ProjectDto { Id = open, TenantId = tenant, Name = "Acme", Status = "active" });
        reader.Projects.Add(new Contracts.Model.Composing.ProjectDto { Id = closed, TenantId = tenant, Name = "Gone", Status = "archived" });
        reader.Productions.Add(new Contracts.Model.Composing.ProductionDto { Id = prod, CorrelationId = prod, TenantId = tenant, ProjectId = open, Status = "rendered" });
        reader.Productions.Add(new Contracts.Model.Composing.ProductionDto { Id = legacy, CorrelationId = open, TenantId = tenant, ProjectId = open, Status = "rendered" });

        CloudEventData.CloudEventRequest Ce(string schema, string id, string? name) => new()
        {
            Id = Guid.NewGuid().ToString(), Type = "Rename", Source = new Uri("composer", UriKind.Relative), DataContentType = "application/json",
            DataSchema = new Uri($"{schema}/1.0", UriKind.Relative),
            Data = new System.Text.Json.Nodes.JsonObject { ["CorrelationId"] = id, ["TenantId"] = tenant, ["Name"] = name }
        };
        Task<string?> Enrich(string schema, string id, string? name = "A better name") =>
            Services.CompositionEnricher.EnrichAsync(schema, Ce(schema, id, name), tenant, reader);

        Assert.That(await Enrich("rename-project", open), Is.Null, "an open project of this tenant is renamed");
        Assert.That(await Enrich("rename-project", Guid.NewGuid().ToString()), Does.StartWith("No project"));
        Assert.That(await Enrich("rename-project", closed), Does.Contain("archived"));
        Assert.That(await Enrich("rename-project", open, "  "), Does.StartWith("Name is required"));
        Assert.That(await Enrich("rename-project", open, "\u0001\u0002"), Does.Contain("only control characters"));

        Assert.That(await Enrich("rename-production", prod), Is.Null);
        Assert.That(await Enrich("rename-production", Guid.NewGuid().ToString()), Does.StartWith("No production"));
        Assert.That(await Enrich("rename-production", legacy), Does.Contain("rename-project"), "the pre-productions video takes the project's name, and the refusal says which id to send");

        reader.Productions.Add(new Contracts.Model.Composing.ProductionDto { Id = closed, CorrelationId = closed, TenantId = tenant, ProjectId = open, Status = "archived" });
        Assert.That(await Enrich("rename-production", closed), Does.Contain("archived"));
    }

    /// <summary>
    /// 2026-10-15 (Sudio.Docs#113): a director on a page with no project invented the CorrelationId of request-upload twice; the
    /// edge said 201, the Composer found no such project and dropped it, and the person's picture went nowhere. A command that
    /// names its project by CorrelationId and proves it by nothing else is refused at the edge when the account has no such project.
    /// </summary>
    [Test]
    public async Task A_project_command_for_a_project_the_account_does_not_have_is_refused_by_name()
    {
        const string tenant = "6f2a1c4e-1111-4bbb-9ccc-000000000001";
        const string project = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f";
        const string capitals = "3F7A2C19-6B0E-4D3A-9C1F-2E8B7A6D5C40";   // started in capitals (an iOS uuidString): the Composer keys it so
        const string archived = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c41";
        var invented = Guid.NewGuid().ToString();
        var reader = new Tests.Fakes.FakeDataReader();
        reader.Projects.Add(new Contracts.Model.Composing.ProjectDto { Id = project, TenantId = tenant, Name = "Acme", Status = "active" });
        reader.Projects.Add(new Contracts.Model.Composing.ProjectDto { Id = capitals, TenantId = tenant, Name = "Caps", Status = "active" });
        reader.Projects.Add(new Contracts.Model.Composing.ProjectDto { Id = archived, TenantId = tenant, Name = "Gone", Status = "archived" });
        reader.Projects.Add(new Contracts.Model.Composing.ProjectDto { Id = invented, TenantId = "another-tenant", Name = "Theirs", Status = "active" });

        CloudEventData.CloudEventRequest Ce(string id) => new()
        {
            Data = new System.Text.Json.Nodes.JsonObject
            {
                ["CorrelationId"] = id, ["TenantId"] = tenant, ["AssetId"] = "asset://image/c1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5f", ["Kind"] = "image",
                ["ContentType"] = "image/jpeg", ["Bytes"] = 179_000
            }
        };
        foreach (var schema in new[] { "request-upload", "import-asset", "complete-upload", "archive-project", "set-brand" })
        {
            Assert.That(await Services.CompositionEnricher.EnrichAsync(schema, Ce(invented), tenant, reader),
                Does.StartWith($"CorrelationId '{invented}' is no project of this account").And.Contain("list-projects"), $"{schema}: another account's project is no project of this one");
            Assert.That(await Services.CompositionEnricher.EnrichAsync(schema, Ce(project), tenant, reader), Is.Null, $"{schema}: the account's own project");
            Assert.That(await Services.CompositionEnricher.EnrichAsync(schema, Ce(capitals), tenant, reader), Is.Null, $"{schema}: a project started in capitals, named as it was started");
            Assert.That(await Services.CompositionEnricher.EnrichAsync(schema, Ce(project.ToUpperInvariant()), tenant, reader), Does.StartWith("CorrelationId"),
                $"{schema}: the same id in another case is no project to the Composer, so it is refused here rather than dropped there");
        }
        foreach (var schema in new[] { "request-upload", "import-asset", "complete-upload" })
            Assert.That(await Services.CompositionEnricher.EnrichAsync(schema, Ce(archived), tenant, reader), Does.StartWith($"Project '{archived}' is archived"), $"{schema}: no file goes into an archived project");
        Assert.That(await Services.CompositionEnricher.EnrichAsync("archive-project", Ce(archived), tenant, reader), Is.Null, "archiving it again asks for what already is");
    }

    /// <summary>
    /// start-project then a command on it, back to back: the project reads a moment behind, so a project this edge forwarded the start
    /// of is waited for (up to the settle budget) and the command goes on once it lands; one that never lands is refused after the wait.
    /// </summary>
    [Test]
    public async Task A_project_this_edge_just_started_is_waited_for_before_a_command_on_it_is_refused()
    {
        const string tenant = "6f2a1c4e-1111-4bbb-9ccc-000000000001";
        var settings = new Contracts.Model.AppSettings { Rendering = new Contracts.Model.RenderingSettings { SettleMs = 2000, SettlePollMs = 20 } };
        var expectations = new Services.CompositionExpectations();
        var reader = new Tests.Fakes.FakeDataReader();
        CloudEventData.CloudEventRequest Ce(string id) => new()
        {
            Data = new System.Text.Json.Nodes.JsonObject
            {
                ["CorrelationId"] = id, ["TenantId"] = tenant, ["AssetId"] = "asset://image/c1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5f", ["Kind"] = "image",
                ["ContentType"] = "image/jpeg", ["Bytes"] = 179_000
            }
        };

        var started = Guid.NewGuid().ToString();
        await expectations.ForwardingAsync("start-project", Ce(started), tenant, reader);
        var lands = Task.Run(async () =>
        {
            await Task.Delay(150);
            reader.Projects = [.. reader.Projects, new Contracts.Model.Composing.ProjectDto { Id = started, TenantId = tenant, Name = "Fresh", Status = "active" }];
        });
        Assert.That(await Services.CompositionEnricher.EnrichAsync("request-upload", Ce(started), tenant, reader, settings, expectations), Is.Null, "the start lands within the wait");
        await lands;

        var lost = Guid.NewGuid().ToString();
        await expectations.ForwardingAsync("start-project", Ce(lost), tenant, reader);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Assert.That(await Services.CompositionEnricher.EnrichAsync("request-upload", Ce(lost), tenant, reader, settings, expectations), Does.StartWith($"CorrelationId '{lost}' is no project"));
        Assert.That(clock.ElapsedMilliseconds, Is.GreaterThanOrEqualTo(1900), "waited the whole budget for the start it forwarded");
        clock.Restart();
        Assert.That(await Services.CompositionEnricher.EnrichAsync("set-brand", Ce(lost), tenant, reader, settings, expectations), Does.StartWith($"CorrelationId '{lost}' is no project"));
        Assert.That(clock.ElapsedMilliseconds, Is.LessThan(500), "a start that never came is waited for once, not by every command after it");

        clock.Restart();
        Assert.That(await Services.CompositionEnricher.EnrichAsync("request-upload", Ce(Guid.NewGuid().ToString()), tenant, reader, settings, expectations), Does.StartWith("CorrelationId"));
        Assert.That(clock.ElapsedMilliseconds, Is.LessThan(500), "an id this edge never started is refused at once");
    }

    [Test]
    public async Task Publish_to_youtube_is_refused_off_not_ready_archived_or_unconnected_and_enriched_with_the_channel_and_the_defaults()
    {
        const string tenant = "6f2a1c4e-1111-4bbb-9ccc-000000000001";
        const string project = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f";
        const string production = "5c1d9e2a-7b3f-4a8c-9d0e-1f2a3b4c5d6e";
        const string archived = "5c1d9e2a-7b3f-4a8c-9d0e-1f2a3b4c5d6f";
        const string render = "asset://render/9a1b2c3d-4e5f-4a6b-8c7d-0e1f2a3b4c5d";
        const string pendingRender = "asset://render/9a1b2c3d-4e5f-4a6b-8c7d-0e1f2a3b4c5e";
        var reader = new FakeDataReader { FakeUserProfile = new UserProfile { Id = tenant, LicenseName = "Beta" } };
        reader.Productions.Add(new Contracts.Model.Composing.ProductionDto { Id = production, CorrelationId = production, TenantId = tenant, ProjectId = project, Status = "rendered" });
        reader.Productions.Add(new Contracts.Model.Composing.ProductionDto { Id = archived, CorrelationId = archived, TenantId = tenant, ProjectId = project, Status = "archived" });
        reader.Assets.Add(new Contracts.Model.Composing.AssetDto { Id = render, TenantId = tenant, ProjectId = project, ProductionId = production, Kind = "render", Status = "ready" });
        reader.Assets.Add(new Contracts.Model.Composing.AssetDto { Id = pendingRender, TenantId = tenant, ProjectId = project, ProductionId = production, Kind = "render", Status = "pending" });
        var off = new AppSettings();
        var on = new AppSettings { SiteUrl = "https://synion.io", YouTube = new YouTubeSettings { ClientId = "id" } };
        CloudEventRequest Ce(string asset, string prod, string? privacy = null) => new() { Id = Guid.NewGuid().ToString(), Type = "PublishToYouTube", Source = new Uri("publisher", UriKind.Relative), DataContentType = "application/json", DataSchema = new Uri("publish-to-youtube/1.0", UriKind.Relative),
            Data = new JsonObject { ["CorrelationId"] = Guid.NewGuid().ToString(), ["TenantId"] = tenant, ["ProductionId"] = prod, ["RenderAssetId"] = asset, ["Title"] = "Synion in three minutes", ["Privacy"] = privacy } };

        Assert.That(await CompositionEnricher.EnrichAsync("publish-to-youtube", Ce(render, production), tenant, reader, off), Does.StartWith("YOUTUBE_DISABLED"));
        Assert.That(await CompositionEnricher.EnrichAsync("publish-to-youtube", Ce(pendingRender, production), tenant, reader, on), Does.Contain("not ready"));
        Assert.That(await CompositionEnricher.EnrichAsync("publish-to-youtube", Ce("asset://render/00000000-0000-4000-8000-000000000000", production), tenant, reader, on), Does.StartWith("No render"));
        Assert.That(await CompositionEnricher.EnrichAsync("publish-to-youtube", Ce(render, archived), tenant, reader, on), Does.Contain("does not match"));
        var unconnected = await CompositionEnricher.EnrichAsync("publish-to-youtube", Ce(render, production), tenant, reader, on);
        Assert.That(unconnected, Does.StartWith("YOUTUBE_NOT_CONNECTED").And.Contain($"https://synion.io/tenants/{tenant}/account#integrations"), "the agent gets the link to hand its human");

        reader.FakeUserProfile.YouTubeChannelId = "UCa1b2c3d4e5f6g7h8i9j0k1"; reader.FakeUserProfile.YouTubeChannelTitle = "Synion Studio"; reader.FakeUserProfile.YouTubeTokenCiphertext = "AAAAcipher"; reader.FakeUserProfile.YouTubePrivacy = "unlisted";
        var ce = Ce(render, production);
        Assert.That(await CompositionEnricher.EnrichAsync("publish-to-youtube", ce, tenant, reader, on), Is.Null);
        var data = (JsonObject)ce.Data!;
        Assert.That((data["ProjectId"]!.GetValue<string>(), data["Privacy"]!.GetValue<string>(), data["CategoryId"]!.GetValue<string>()), Is.EqualTo((project, "unlisted", "28")), "the account's default privacy, the platform's default category");
        Assert.That((data["Connection"]!["ChannelId"]!.GetValue<string>(), data["Connection"]!["TokenCiphertext"]!.GetValue<string>()), Is.EqualTo(("UCa1b2c3d4e5f6g7h8i9j0k1", "AAAAcipher")));
        var said = Ce(render, production, "public");
        Assert.That(await CompositionEnricher.EnrichAsync("publish-to-youtube", said, tenant, reader, on), Is.Null);
        Assert.That(((JsonObject)said.Data!)["Privacy"]!.GetValue<string>(), Is.EqualTo("public"), "what the caller said stands");

        var wire = JsonSerializer.SerializeToNode(Services.Queries.TenantProfileQueries.YouTubeToWire(reader.FakeUserProfile, on, tenant))!;
        Assert.That((wire["connected"]!.GetValue<bool>(), wire["channelTitle"]!.GetValue<string>(), wire["defaults"]!["privacy"]!.GetValue<string>(), wire["defaults"]!["categoryId"]!.GetValue<string>()), Is.EqualTo((true, "Synion Studio", "unlisted", "28")));
        Assert.That(wire.ToJsonString(), Does.Not.Contain("AAAAcipher"), "never the token");
        Assert.That(Services.Queries.TenantProfileQueries.YouTubeToWire(reader.FakeUserProfile, off, tenant), Is.Null, "the lane off: the profile says nothing");
    }

    [Test]
    public async Task The_accounts_model_provider_keys_ride_on_the_model_commands_at_the_edge_and_the_profile_serves_only_the_hint()
    {
        const string tenant = "6f2a1c4e-1111-4bbb-9ccc-000000000001"; const string pid = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f"; const string cap = "asset://capture/a1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5d";
        var reader = new FakeDataReader { FakeUserProfile = new UserProfile { Id = tenant, LicenseName = "Beta" } };
        reader.Assets.Add(new Contracts.Model.Composing.AssetDto { Id = cap, TenantId = tenant, ProjectId = pid, Kind = "capture", Status = "ready", DurationSeconds = 14, Steps = [new Contracts.Model.Composing.AssetStepDto { Index = 0, Kind = "navigate", Url = "https://x.test/", AtMs = 0 }] });
        reader.Projects.Add(new Contracts.Model.Composing.ProjectDto { Id = pid, TenantId = tenant, Name = "X", Status = "active" });
        CloudEventRequest Draft(JsonNode? sent = null) => new() { Data = new JsonObject { ["CorrelationId"] = "5c1d2e3f-4a5b-4c6d-8e7f-9a0b1c2d3e4f", ["TenantId"] = tenant, ["ProjectId"] = pid, ["CaptureId"] = cap, ["Intent"] = "show it", ["ModelProviderKeys"] = sent } };
        CloudEventRequest Look() => new() { Data = new JsonObject { ["CorrelationId"] = "6c1d2e3f-4a5b-4c6d-8e7f-9a0b1c2d3e4f", ["TenantId"] = tenant, ["ProjectId"] = pid, ["Name"] = "paper", ["Brief"] = "warm paper" } };

        // No key of the account's own: no field, the platform's key stands in — and a caller cannot smuggle one in.
        var none = Draft(new JsonObject { ["openai"] = "smuggled" });
        Assert.That(await CompositionEnricher.EnrichAsync("draft-script", none, tenant, reader), Is.Null);
        Assert.That(((JsonObject)none.Data!).ContainsKey("ModelProviderKeys"), Is.False, "what the caller sent is dropped; without a key of the account's own there is no field");

        reader.FakeUserProfile.ModelProviderKeysJson = "{\"openai\":{\"Ciphertext\":\"AAAAkeycipher\",\"Hint\":\"WXYZ\",\"SetAt\":\"2026-09-13T10:00:00Z\"}}";
        var draft = Draft(new JsonObject { ["openai"] = "smuggled" });
        Assert.That(await CompositionEnricher.EnrichAsync("draft-script", draft, tenant, reader), Is.Null);
        Assert.That(((JsonObject)draft.Data!)["ModelProviderKeys"]!["openai"]!.GetValue<string>(), Is.EqualTo("AAAAkeycipher"), "the account's ciphertext replaces whatever was sent");
        var look = Look();
        Assert.That(await CompositionEnricher.EnrichAsync("design-look", look, tenant, reader), Is.Null);
        Assert.That(((JsonObject)look.Data!)["ModelProviderKeys"]!["openai"]!.GetValue<string>(), Is.EqualTo("AAAAkeycipher"), "the look writer gets it too");

        reader.FailProfileRead = true;
        Assert.That(await CompositionEnricher.EnrichAsync("draft-script", Draft(), tenant, reader), Does.Contain("account store"), "the store not answering is a refusal, never a silent fallback to the platform's key");
        reader.FailProfileRead = false;

        var wire = JsonSerializer.SerializeToNode(Services.ModelProviders.ToWire(reader.FakeUserProfile, null))!.AsArray();
        Assert.That(wire.Select(p => p!["id"]!.GetValue<string>()), Is.EqualTo(new[] { "openai", "elevenlabs" }), "ElevenLabs joins the catalogue (2026-09-22)");
        Assert.That((wire[0]!["configured"]!.GetValue<bool>(), wire[0]!["keyHint"]!.GetValue<string>(), wire[0]!["name"]!.GetValue<string>(), wire[0]!["state"]!.GetValue<string>()), Is.EqualTo((true, "WXYZ", "OpenAI", "unknown")), "a key never used yet");
        Assert.That((wire[1]!["configured"]!.GetValue<bool>(), wire[1]!["platformKey"]!.GetValue<bool>(), wire[1]!["state"]!.GetValue<string>()), Is.EqualTo((false, false, "unconfigured")));
        Assert.That(wire[1]!["note"]!.GetValue<string>(), Does.Contain("none of its own").And.Contain("account page"), "no platform key: the note says nothing works there until a person connects one");
        Assert.That(wire.ToJsonString(), Does.Not.Contain("AAAAkeycipher"), "never the key");
        reader.FakeUserProfile.ModelProviderKeysJson = null; reader.FakeUserProfile.ModelProviderKeys = [];
        var bare = JsonSerializer.SerializeToNode(Services.ModelProviders.ToWire(reader.FakeUserProfile, null))!.AsArray();
        Assert.That((bare[0]!["configured"]!.GetValue<bool>(), bare[0]!["keyHint"]?.GetValue<string>(), bare[0]!["platformKey"]!.GetValue<bool>()), Is.EqualTo((false, (string?)null, true)), "the list is the catalogue, configured or not");
    }

    // 2026-09-22: the credential's state, from the last answer the provider gave the account's own key.
    [Test]
    public void The_credentials_state_is_read_from_the_last_key_level_answer_and_never_shows_the_key()
    {
        static Contracts.Model.Accounting.ModelProviderKeyDto Key(string? failure, DateTime? failedAt, DateTime? okAt) => new() { Ciphertext = "AAAAcipher", Hint = "GEOR", SetAt = new DateTime(2026, 9, 22, 9, 0, 0, DateTimeKind.Utc), LastFailure = failure, LastFailureAt = failedAt, LastOkAt = okAt };
        var t = new DateTime(2026, 9, 22, 10, 0, 0, DateTimeKind.Utc);
        Assert.That(Services.ModelProviders.StateOf(null), Is.EqualTo("unconfigured"));
        Assert.That(Services.ModelProviders.StateOf(Key(null, null, null)), Is.EqualTo("unknown"));
        Assert.That(Services.ModelProviders.StateOf(Key(null, null, t)), Is.EqualTo("ok"));
        Assert.That(Services.ModelProviders.StateOf(Key("PROVIDER_QUOTA_EXCEEDED", t, t.AddHours(-1))), Is.EqualTo("quota"), "a later refusal outranks an earlier success");
        Assert.That(Services.ModelProviders.StateOf(Key("PROVIDER_QUOTA_EXCEEDED", t.AddHours(-1), t)), Is.EqualTo("ok"), "and a later success outranks an earlier refusal, whatever the document says");
        Assert.That(Services.ModelProviders.StateOf(Key("PROVIDER_KEY_REVOKED", t, null)), Is.EqualTo("revoked"));
        Assert.That(Services.ModelProviders.StateOf(Key("PROVIDER_KEY_INVALID", t, null)), Is.EqualTo("invalid"));
        Assert.That(Services.ModelProviders.StateOf(Key("PROVIDER_KEY_UNREADABLE", t, null)), Is.EqualTo("unreadable"));

        var profile = new Contracts.Model.Accounting.UserProfile { ModelProviderKeys = new() { ["elevenlabs"] = Key("PROVIDER_QUOTA_EXCEEDED", t, null) } };
        var wire = JsonSerializer.SerializeToNode(Services.ModelProviders.ToWire(profile, null))!.AsArray();
        var eleven = wire.Single(p => p!["id"]!.GetValue<string>() == "elevenlabs")!;
        Assert.That((eleven["state"]!.GetValue<string>(), eleven["lastCheckedAt"]!.GetValue<DateTime>(), eleven["keyHint"]!.GetValue<string>()), Is.EqualTo(("quota", t, "GEOR")));
        profile.ModelProviderKeys["elevenlabs"] = Key("PROVIDER_QUOTA_EXCEEDED", t.AddHours(-2), t.AddHours(-1));
        var later = JsonSerializer.SerializeToNode(Services.ModelProviders.ToWire(profile, null))!.AsArray().Single(p => p!["id"]!.GetValue<string>() == "elevenlabs")!;
        Assert.That((later["state"]!.GetValue<string>(), later["lastCheckedAt"]!.GetValue<DateTime>()), Is.EqualTo(("ok", t.AddHours(-1))), "lastCheckedAt is the later of the two dates");
        Assert.That(eleven["note"]!.GetValue<string>(), Does.Contain("quota used up"));
        Assert.That(wire.ToJsonString(), Does.Not.Contain("cipher"));
    }

    [Test]
    public void The_youtube_consent_state_is_signed_bound_to_one_tenant_and_expires()
    {
        var youtube = new YouTubeConnector(new YouTubeSettings { ClientId = "id", ClientSecret = "secret", StateSecret = "state-secret", RedirectUri = "https://sudio.io/integrations/youtube/callback" });
        var now = new DateTime(2026, 9, 10, 18, 0, 0, DateTimeKind.Utc);
        var url = youtube.BuildConsentUrl("tenant-a", now);
        Assert.That(url, Does.StartWith("https://accounts.google.com/o/oauth2/v2/auth?client_id=id&redirect_uri=https%3A%2F%2Fsudio.io%2Fintegrations%2Fyoutube%2Fcallback&response_type=code&scope=").And.Contain("access_type=offline").And.Contain("prompt=consent").And.Contain("youtube.upload"));
        var state = Uri.UnescapeDataString(url[(url.IndexOf("state=", StringComparison.Ordinal) + 6)..]);
        Assert.That(youtube.TenantOfState(state, now.AddMinutes(14)), Is.EqualTo("tenant-a"));
        Assert.That(youtube.TenantOfState(state, now.AddMinutes(16)), Is.Null, "expired");
        Assert.That(youtube.TenantOfState(state[..^2] + "zz", now), Is.Null, "forged");
        Assert.That(youtube.TenantOfState("garbage", now), Is.Null);
        var other = new YouTubeConnector(new YouTubeSettings { ClientId = "id", ClientSecret = "secret", StateSecret = "another" });
        Assert.That(other.TenantOfState(state, now), Is.Null, "another host's secret does not verify it");
        Assert.That(YouTubeConnector.ErrorOf("{\"error\":\"invalid_grant\",\"error_description\":\"Bad Request\"}"), Is.EqualTo("invalid_grant: Bad Request"));
    }

    [Test]
    public void The_accounts_activity_reads_as_counts_an_agent_can_act_on()
    {
        var a = new Contracts.Model.Accounting.ActivityDto { FootageSeconds = 70, VideoSeconds = 205, CharactersVoiced = 1727 };
        a.ByType["Project"] = new(StringComparer.OrdinalIgnoreCase) { ["active"] = 1, ["draft"] = 1, ["archived"] = 2 };
        a.ByType["Production"] = new(StringComparer.OrdinalIgnoreCase) { ["rendered"] = 1, ["archived"] = 1 };
        a.Assets["capture"] = new(StringComparer.OrdinalIgnoreCase) { ["ready"] = 6, ["failed"] = 1 };
        a.Assets["narration"] = new(StringComparer.OrdinalIgnoreCase) { ["ready"] = 18 };
        var wire = System.Text.Json.JsonSerializer.SerializeToNode(Services.Queries.TenantProfileQueries.ActivityToWire(a))!;
        Assert.That((wire["projects"]!["active"]!.GetValue<long>(), wire["projects"]!["archived"]!.GetValue<long>()), Is.EqualTo((2L, 2L)), "a pre-productions 'draft' project is active");
        Assert.That((wire["productions"]!["rendered"]!.GetValue<long>(), wire["productions"]!["archived"]!.GetValue<long>(), wire["productions"]!["draft"]!.GetValue<long>()), Is.EqualTo((1L, 1L, 0L)));
        Assert.That((wire["captures"]!["ready"]!.GetValue<long>(), wire["captures"]!["footageSeconds"]!.GetValue<long>(), wire["narrations"]!["charactersVoiced"]!.GetValue<long>(), wire["renders"]!["videoSeconds"]!.GetValue<long>()), Is.EqualTo((6L, 70L, 1727L, 205L)));
        Assert.That(wire["sessions"]!["dropped"]!.GetValue<long>(), Is.Zero, "nothing counted reads zero, never null");
    }

    [Test]
    public void An_archived_production_is_listed_on_request_and_reads_archived_on_the_wire()
    {
        var open = new Contracts.Model.Composing.ProductionDto { Id = "5c1d9e2a-7b3f-4a8c-9d0e-1f2a3b4c5d6e", TenantId = "t1", ProjectId = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f", Name = "one", Status = "rendered" };
        var closed = new Contracts.Model.Composing.ProductionDto { Id = "7e2f0a1b-3c4d-4e5f-8a9b-0c1d2e3f4a5b", TenantId = "t1", ProjectId = open.ProjectId, Name = "two", Status = "archived", ArchivedAt = new DateTime(2026, 9, 10, 15, 0, 0, DateTimeKind.Utc) };
        var wire = System.Text.Json.JsonSerializer.SerializeToNode(Services.Queries.ProductionQueries.ToWire(closed))!;
        Assert.That((wire["status"]!.GetValue<string>(), wire["archivedAt"]!.GetValue<DateTime>()), Is.EqualTo(("archived", closed.ArchivedAt!.Value)));
        Assert.That(System.Text.Json.JsonSerializer.SerializeToNode(Services.Queries.ProductionQueries.ToWire(open))!["archivedAt"], Is.Null);
    }

    [Test]
    public void A_project_written_before_productions_reads_active_and_carries_no_composition()
    {
        var old = new Contracts.Model.Composing.ProjectDto { Id = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f", TenantId = "t1", Status = "draft", Name = "dotQuant", Purpose = "tutorial" };
        Assert.That(old.IsActive, Is.True);
        var wire = System.Text.Json.JsonSerializer.SerializeToNode(Services.Queries.ProjectQueries.ToWire(old))!.AsObject();
        Assert.That(wire["status"]!.GetValue<string>(), Is.EqualTo("active"));
        Assert.That(wire.ContainsKey("legacy"), Is.False, "its video before productions is a production the Synchroniser projects, not a shape of its own");
        Assert.That(wire.ContainsKey("footageAssetId"), Is.False);
    }

    [Test]
    public async Task Set_brand_accepts_a_logo_only_when_it_is_a_ready_image_of_the_project_and_an_empty_one_clears()
    {
        var reader = new Tests.Fakes.FakeDataReader();
        const string tenant = "t1"; const string pid = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f"; const string logo = "asset://image/086c1529-14a4-4a59-9989-2dcbbccc7f7e";
        reader.Projects.Add(new Contracts.Model.Composing.ProjectDto { Id = pid, TenantId = tenant, Name = "Acme", Status = "active" });
        CloudEventData.CloudEventRequest Ce(string? logoId) { var d = new System.Text.Json.Nodes.JsonObject { ["CorrelationId"] = pid, ["TenantId"] = tenant, ["Accent"] = "#2563eb" }; if (logoId is not null) d["LogoAssetId"] = logoId; return new() { Data = d }; }
        Assert.That(await Services.CompositionEnricher.EnrichAsync("set-brand", Ce(null), tenant, reader), Is.Null);
        Assert.That(await Services.CompositionEnricher.EnrichAsync("set-brand", Ce(""), tenant, reader), Is.Null, "clearing the logo checks nothing");
        Assert.That(await Services.CompositionEnricher.EnrichAsync("set-brand", Ce(logo), tenant, reader), Does.Contain("import-asset"));
        reader.Assets.Add(new Contracts.Model.Composing.AssetDto { Id = logo, TenantId = tenant, ProjectId = pid, Kind = "image", Status = "pending" });
        Assert.That(await Services.CompositionEnricher.EnrichAsync("set-brand", Ce(logo), tenant, reader), Does.Contain("not ready"));
        reader.Assets[0].Status = "ready";
        Assert.That(await Services.CompositionEnricher.EnrichAsync("set-brand", Ce(logo), tenant, reader), Is.Null);
    }

    [Test]
    public async Task Set_brand_refuses_by_name_a_field_the_Composer_would_not_keep()
    {
        // 2026-10-11: an http BaseUrl sent from the project page was answered 202 and the Composer kept nothing; the schema promises a 400.
        var reader = new Tests.Fakes.FakeDataReader();
        const string tenant = "t1"; const string pid = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f";
        reader.Projects.Add(new Contracts.Model.Composing.ProjectDto { Id = pid, TenantId = tenant, Name = "Acme", Status = "active" });
        CloudEventData.CloudEventRequest Ce(string field, string value) => new() { Data = new System.Text.Json.Nodes.JsonObject { ["CorrelationId"] = pid, ["TenantId"] = tenant, [field] = value } };
        Task<string?> Brand(string field, string value) => Services.CompositionEnricher.EnrichAsync("set-brand", Ce(field, value), tenant, reader);
        Assert.That(await Brand("BaseUrl", "http://acme.example"), Does.StartWith("BaseUrl must be the site's https address").And.Contain("nothing in the brand kit was changed"));
        Assert.That(await Brand("BaseUrl", "https://user:pw@acme.example"), Does.StartWith("BaseUrl"));
        Assert.That(await Brand("BaseUrl", "acme.example"), Does.StartWith("BaseUrl"));
        Assert.That(await Brand("Telephone", "call us"), Does.StartWith("Telephone"));
        Assert.That(await Brand("Email", "hello at acme"), Does.StartWith("Email"));
        Assert.That(await Brand("Tagline", new string('x', 121)), Does.StartWith("Tagline"));
        Assert.That(await Brand("Address", new string('x', 201)), Does.StartWith("Address"));
        Assert.That(await Brand("Accent", "#fff"), Does.StartWith("Accent must be written #rrggbb"), "never the schema validator's own words");
        Assert.That(await Brand("Tagline", "\u0007"), Does.StartWith("Tagline"), "nothing readable is left once cleaned: the Composer would drop the kit");
        Assert.That(await Brand("Telephone", "(555) 123-4567"), Does.StartWith("Telephone must start with a digit"));
        foreach (var (field, value) in new[] { ("BaseUrl", "https://acme.example/"), ("BaseUrl", "\uFEFFhttps://acme.example/"), ("Accent", "#F1AD0E"), ("Telephone", "+44 (0)20 7946-0958"),
                     ("Email", "hello@acme.example"), ("Tagline", "Made for people"), ("Address", "1 High Street\nLondon"), ("BaseUrl", ""), ("Email", "  ") })
            Assert.That(await Brand(field, value), Is.Null, $"{field} '{value}' is kept as the Composer cleans it, or cleared when blank");
        reader.Projects[0].Status = "archived";
        Assert.That(await Brand("Tagline", "Made for people"), Does.Contain("is archived"), "an archived project's kit is never changed in silence");
    }

    [Test]
    public async Task Render_production_carries_the_chosen_scripts_scenes_and_the_takes_narrations_or_says_what_is_missing()
    {
        var reader = new Tests.Fakes.FakeDataReader();
        const string tenant = "t1"; const string pid = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f"; const string cap = "asset://capture/a1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5d";
        const string sid = "7a1e5d2c-3b4f-4c6d-8e9f-0a1b2c3d4e5f"; const string take = "8b2f6e3d-4c5a-4d7e-9f0a-1b2c3d4e5f6a";
        CloudEventData.CloudEventRequest Ce() => new() { Data = new System.Text.Json.Nodes.JsonObject { ["CorrelationId"] = "9a1b2c3d-4e5f-4a6b-8c7d-0e1f2a3b4c5d", ["TenantId"] = tenant, ["ProjectId"] = pid, ["ProductionId"] = Prod } };
        reader.Projects.Add(new Contracts.Model.Composing.ProjectDto { Id = pid, TenantId = tenant, Status = "draft" });
        var production = new Contracts.Model.Composing.ProductionDto { Id = Prod, TenantId = tenant, ProjectId = pid, Status = "draft", FootageAssetId = cap, ScriptId = sid, BriefJson = Tests.Fakes.FakeDataReader.SomeBriefJson };
        reader.Productions.Add(production);
        Assert.That(await Services.CompositionEnricher.EnrichAsync("render-production", Ce(), tenant, reader), Does.Contain("does not exist"));
        var script = new Contracts.Model.Writing.ScriptDto { Id = sid, TenantId = tenant, ProjectId = pid, CaptureId = "asset://capture/ffffffff-e5f6-4a7b-8c9d-0e1f2a3b4c5d", Status = "pending" };
        reader.Scripts.Add(script);
        Assert.That(await Services.CompositionEnricher.EnrichAsync("render-production", Ce(), tenant, reader), Does.Contain("not ready"));
        script.Status = "ready";
        Assert.That(await Services.CompositionEnricher.EnrichAsync("render-production", Ce(), tenant, reader), Does.Contain("another capture"));
        script.CaptureId = cap;
        script.Scenes = [new Contracts.Model.Writing.SceneDto { Index = 1, InMs = 4000, OutMs = 9000, Narration = "two" }, new Contracts.Model.Writing.SceneDto { Index = 0, InMs = 0, OutMs = 4000, Narration = "one" }];

        // A script without a take: the scenes cut, silent.
        var silent = Ce();
        Assert.That(await Services.CompositionEnricher.EnrichAsync("render-production", silent, tenant, reader), Is.Null);
        var comp = ((System.Text.Json.Nodes.JsonObject)silent.Data!)["Composition"]!;
        Assert.That(comp["ScriptId"]!.GetValue<string>(), Is.EqualTo(sid));
        Assert.That(comp["NarrationId"], Is.Null);
        Assert.That(comp["Scenes"]!.AsArray().Select(s => s!["InMs"]!.GetValue<int>()), Is.EqualTo(new[] { 0, 4000 }), "ordered by index");
        Assert.That(comp["Scenes"]![0]!["NarrationAssetId"], Is.Null);

        // A take with a scene still pending is refused, naming it.
        production.NarrationId = take;
        Assert.That(await Services.CompositionEnricher.EnrichAsync("render-production", Ce(), tenant, reader), Does.Contain("no scenes on this project yet"));
        Contracts.Model.Composing.AssetDto Voice(int scene, string status, int? ms) => new() { Id = $"asset://narration/0000000{scene}-1111-4222-8333-444444444444", TenantId = tenant, ProjectId = pid, Kind = "narration", Source = "generator", Status = status, Narration = new() { NarrationId = take, ScriptId = sid, SceneIndex = scene, Voice = "warm", Text = "x", DurationMs = ms }, CreatedAt = DateTime.UtcNow };
        reader.Assets.Add(Voice(0, "ready", 3200));
        reader.Assets.Add(Voice(1, "pending", null));
        var refusal = await Services.CompositionEnricher.EnrichAsync("render-production", Ce(), tenant, reader);
        Assert.That(refusal, Does.Contain("scene(s) 1").And.Contain("drop-narration"));

        // Every scene ready: the snapshot carries asset + measured length per scene.
        reader.Assets[1].Status = "ready"; reader.Assets[1].Narration!.DurationMs = 6100;
        var voiced = Ce();
        Assert.That(await Services.CompositionEnricher.EnrichAsync("render-production", voiced, tenant, reader), Is.Null);
        var scenes = ((System.Text.Json.Nodes.JsonObject)voiced.Data!)["Composition"]!["Scenes"]!.AsArray();
        Assert.That(((System.Text.Json.Nodes.JsonObject)voiced.Data!)["Composition"]!["NarrationId"]!.GetValue<string>(), Is.EqualTo(take));
        Assert.That(scenes[1]!["NarrationAssetId"]!.GetValue<string>(), Does.StartWith("asset://narration/00000001"));
        Assert.That(scenes[1]!["NarrationDurationMs"]!.GetValue<int>(), Is.EqualTo(6100), "the voice is longer than its 5 s of footage: the Renderer holds the frame");

        // A take of another script is refused.
        reader.Assets[0].Narration!.ScriptId = "11111111-2222-4333-8444-555555555555";
        Assert.That(await Services.CompositionEnricher.EnrichAsync("render-production", Ce(), tenant, reader), Does.Contain("another script"));
    }

    [Test]
    public async Task Draft_script_is_enriched_with_the_ready_capture_of_the_project_and_refused_otherwise()
    {
        var reader = new Tests.Fakes.FakeDataReader();
        const string tenant = "t1"; const string pid = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f"; const string cap = "asset://capture/a1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5d";
        CloudEventData.CloudEventRequest Ce() => new() { Data = new System.Text.Json.Nodes.JsonObject { ["CorrelationId"] = "5c1d2e3f-4a5b-4c6d-8e7f-9a0b1c2d3e4f", ["TenantId"] = tenant, ["ProjectId"] = pid, ["CaptureId"] = cap, ["Intent"] = "show it" } };
        Assert.That(await Services.CompositionEnricher.EnrichAsync("draft-script", Ce(), tenant, reader), Does.StartWith("No capture"));
        var asset = new Contracts.Model.Composing.AssetDto { Id = cap, TenantId = tenant, ProjectId = pid, Kind = "capture", Status = "pending" };
        reader.Assets.Add(asset);
        Assert.That(await Services.CompositionEnricher.EnrichAsync("draft-script", Ce(), tenant, reader), Does.Contain("not ready"));
        asset.Status = "ready"; asset.DurationSeconds = 14;
        asset.Steps = [new Contracts.Model.Composing.AssetStepDto { Index = 0, Kind = "navigate", Url = "https://x.test/", AtMs = 0, PageTitle = "X", Headings = ["Welcome"] }, new Contracts.Model.Composing.AssetStepDto { Index = 1, Kind = "click", Text = "Go", AtMs = 4000 }];
        var ce = Ce();
        Assert.That(await Services.CompositionEnricher.EnrichAsync("draft-script", ce, tenant, reader), Is.Null);
        var capture = ((System.Text.Json.Nodes.JsonObject)ce.Data!)["Capture"]!;
        Assert.That(capture["DurationSeconds"]!.GetValue<int>(), Is.EqualTo(14));
        Assert.That(capture["Steps"]!.AsArray().Count, Is.EqualTo(2));
        Assert.That(capture["Steps"]![0]!["Headings"]![0]!.GetValue<string>(), Is.EqualTo("Welcome"));
        asset.ProjectId = "other";
        Assert.That(await Services.CompositionEnricher.EnrichAsync("draft-script", Ce(), tenant, reader), Does.Contain("another project"));
    }

    [Test]
    public async Task Narrate_script_is_enriched_with_the_ready_script_of_the_project_and_refused_otherwise()
    {
        var reader = new Tests.Fakes.FakeDataReader();
        const string tenant = "t1"; const string pid = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f"; const string sid = "5c1d2e3f-4a5b-4c6d-8e7f-9a0b1c2d3e4f";
        CloudEventData.CloudEventRequest Ce() => new() { Data = new System.Text.Json.Nodes.JsonObject { ["CorrelationId"] = "8d2e1f0a-3b4d-4e5f-8a9b-0c1d2e3f4a5c", ["TenantId"] = tenant, ["ProjectId"] = pid, ["ScriptId"] = sid, ["Voice"] = "warm" } };
        Assert.That(await Services.CompositionEnricher.EnrichAsync("narrate-script", Ce(), tenant, reader), Does.StartWith("No script"));
        var script = new Contracts.Model.Writing.ScriptDto { Id = sid, TenantId = tenant, ProjectId = pid, Status = "pending", Language = "en", Tone = "calm" };
        reader.Scripts.Add(script);
        Assert.That(await Services.CompositionEnricher.EnrichAsync("narrate-script", Ce(), tenant, reader), Does.Contain("not ready"));
        script.Status = "ready";
        Assert.That(await Services.CompositionEnricher.EnrichAsync("narrate-script", Ce(), tenant, reader), Does.Contain("no scenes"));
        script.Scenes = [new Contracts.Model.Writing.SceneDto { Index = 1, Narration = "second" }, new Contracts.Model.Writing.SceneDto { Index = 0, Narration = "first" }];
        var ce = Ce();
        Assert.That(await Services.CompositionEnricher.EnrichAsync("narrate-script", ce, tenant, reader), Is.Null);
        var snapshot = ((System.Text.Json.Nodes.JsonObject)ce.Data!)["Script"]!;
        Assert.That(snapshot["Tone"]!.GetValue<string>(), Is.EqualTo("calm"));
        Assert.That(snapshot["Scenes"]!.AsArray().Select(n => n!["Narration"]!.GetValue<string>()), Is.EqualTo(new[] { "first", "second" }), "scenes are copied in footage order");
        script.ProjectId = "other";
        Assert.That(await Services.CompositionEnricher.EnrichAsync("narrate-script", Ce(), tenant, reader), Does.Contain("another project"));
    }

    [Test]
    public void A_narration_asset_carries_its_narration_facts_on_the_wire()
    {
        var a = new Contracts.Model.Composing.AssetDto { Id = "asset://narration/x", Kind = "narration", Status = "ready", Narration = new Contracts.Model.Composing.AssetNarrationDto { NarrationId = "n1", ScriptId = "s1", SceneIndex = 2, Voice = "warm", Text = "Hello", Characters = 5, DurationMs = 2345 } };
        object Narration(object wire) => wire.GetType().GetProperty("narration")!.GetValue(wire)!;
        var n = Narration(Services.Queries.ProjectQueries.ToWire(a, DateTime.UtcNow));
        Assert.That(n.GetType().GetProperty("durationMs")!.GetValue(n), Is.EqualTo(2345));
        Assert.That(n.GetType().GetProperty("sceneIndex")!.GetValue(n), Is.EqualTo(2));
        Assert.That(n.GetType().GetProperty("characters")!.GetValue(n), Is.EqualTo(5), "the spend, recorded");
        var capture = Services.Queries.ProjectQueries.ToWire(new Contracts.Model.Composing.AssetDto { Id = "asset://capture/y" }, DateTime.UtcNow);
        Assert.That(capture.GetType().GetProperty("narration")!.GetValue(capture), Is.Null);
    }

    [Test]
    public void A_session_on_the_wire_derives_expiry_and_serves_the_room_link_only_to_its_human_while_the_room_is_open()
    {
        var t0 = new DateTime(2026, 9, 7, 12, 0, 0, DateTimeKind.Utc);
        var s = new Contracts.Model.Capturing.SessionDto { Id = "9e8d7c6b-5a4f-4e3d-8c2b-1a0f9e8d7c6b", TenantId = "t1", Origin = "https://app.remundo.test", Status = "pending", RoomUrl = "ws://room/x/tok", RequestedAt = t0, RoomExpiresAt = t0.AddMinutes(15) };
        static string? Get(object w, string name) => w.GetType().GetProperty(name)!.GetValue(w)?.ToString();
        var human = Services.Queries.SessionQueries.ToWire(s, t0.AddMinutes(1), "http://localhost:5173", forHuman: true);
        Assert.That((Get(human, "status"), Get(human, "roomUrl"), Get(human, "pageUrl")), Is.EqualTo(("pending", "ws://room/x/tok", "http://localhost:5173/tenants/t1/sessions/9e8d7c6b-5a4f-4e3d-8c2b-1a0f9e8d7c6b")));
        Assert.That(Get(Services.Queries.SessionQueries.ToWire(s, t0.AddMinutes(1), "http://x", forHuman: false), "roomUrl"), Is.Null, "agents never get the room link");
        Assert.That(Get(Services.Queries.SessionQueries.ToWire(s, t0.AddMinutes(16), "http://x", forHuman: true), "status"), Is.EqualTo("expired"));
        Assert.That(Get(Services.Queries.SessionQueries.ToWire(s, t0.AddMinutes(16), "http://x", forHuman: true), "roomUrl"), Is.Null, "a closed room has no link");
        s.Status = "ready"; s.ExpiresAt = t0.AddHours(12); s.RoomUrl = null;
        Assert.That(Get(Services.Queries.SessionQueries.ToWire(s, t0.AddHours(11), "http://x", forHuman: true), "status"), Is.EqualTo("ready"));
        Assert.That(Get(Services.Queries.SessionQueries.ToWire(s, t0.AddHours(13), "http://x", forHuman: true), "status"), Is.EqualTo("expired"));
        // The site ended the login an hour in (Sudio.Docs#123): expired from then on, and the moment says why.
        s.Status = "expired"; s.SignedOutAt = t0.AddHours(1);
        var signedOut = Services.Queries.SessionQueries.ToWire(s, t0.AddHours(2), "http://x", forHuman: false);
        Assert.That((Get(signedOut, "status"), Get(signedOut, "signedOutAt")), Is.EqualTo(("expired", t0.AddHours(1).ToString())));
    }


    [Test]
    public async Task An_upload_step_is_resolved_to_the_librarys_file_and_refused_with_the_reason_otherwise()
    {
        var reader = new Tests.Fakes.FakeDataReader();
        const string tenant = "t1"; const string pid = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f"; const string fileId = "asset://file/e1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c60";
        CloudEventData.CloudEventRequest Ce(params object[] steps) => new()
        {
            Data = new System.Text.Json.Nodes.JsonObject
            {
                ["CorrelationId"] = "9a1b2c3d-4e5f-4a6b-8c7d-0e1f2a3b4c5d", ["TenantId"] = tenant, ["ProjectId"] = pid, ["StartUrl"] = "https://example.test/expenses",
                ["Steps"] = System.Text.Json.JsonSerializer.SerializeToNode(steps),
                ["Files"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject { ["AssetId"] = "asset://file/deadbeef-0000-4000-8000-000000000000", ["StorageKey"] = "someone-else/secret" })
            }
        };
        object Upload(string? file, string? text = "Choose file") => new { Kind = "upload", Text = text, FileAssetId = file };

        // No upload step: the caller's own Files are wiped — a storage key is never something a caller puts on the wire.
        var plain = Ce(new { Kind = "navigate", Url = "https://example.test/" }, new { Kind = "pause" });
        Assert.That(await Services.CompositionEnricher.EnrichAsync("record-walkthrough", plain, tenant, reader), Is.Null);
        Assert.That(((System.Text.Json.Nodes.JsonObject)plain.Data!)["Files"]!.AsArray(), Is.Empty, "ours, always: a caller cannot name a storage key");

        Assert.That(await Services.CompositionEnricher.EnrichAsync("record-walkthrough", Ce(Upload(null)), tenant, reader), Does.Contain("no FileAssetId").And.Contain("Kind file"));
        Assert.That(await Services.CompositionEnricher.EnrichAsync("record-walkthrough", Ce(new { Kind = "click", Text = "Upload", FileAssetId = fileId }), tenant, reader), Does.Contain("only an upload step"));
        Assert.That(await Services.CompositionEnricher.EnrichAsync("record-walkthrough", Ce(Upload(fileId)), tenant, reader), Does.Contain("no asset for"));

        var file = new Contracts.Model.Composing.AssetDto { Id = fileId, TenantId = tenant, ProjectId = pid, Kind = "image", Source = "upload", Status = "ready", StorageKey = $"{tenant}/{pid}/file/e1b2c3d4", ContentType = "text/csv", FileName = "expenses sample.csv" };
        reader.Assets.Add(file);
        Assert.That(await Services.CompositionEnricher.EnrichAsync("record-walkthrough", Ce(Upload(fileId)), tenant, reader), Does.Contain("which is a image"));
        file.Kind = "file"; file.Status = "pending";
        Assert.That(await Services.CompositionEnricher.EnrichAsync("record-walkthrough", Ce(Upload(fileId)), tenant, reader), Does.Contain("not ready yet"));
        file.Status = "ready"; file.ProjectId = "bbbbbbbb-0000-4000-8000-000000000009";
        Assert.That(await Services.CompositionEnricher.EnrichAsync("record-walkthrough", Ce(Upload(fileId)), tenant, reader), Does.Contain("belongs to project"));
        file.ProjectId = pid; file.PurgedAt = DateTime.UtcNow;
        Assert.That(await Services.CompositionEnricher.EnrichAsync("record-walkthrough", Ce(Upload(fileId)), tenant, reader), Does.Contain("has been removed"));
        file.PurgedAt = null;

        // Resolved: the step's id is normalised and the file is stamped once, with the name the site will show.
        var ok = Ce(Upload(fileId.ToUpperInvariant()), Upload(fileId), new { Kind = "pause" });
        Assert.That(await Services.CompositionEnricher.EnrichAsync("record-walkthrough", ok, tenant, reader), Is.Null);
        var data = (System.Text.Json.Nodes.JsonObject)ok.Data!;
        Assert.That(data["Steps"]![0]!["FileAssetId"]!.GetValue<string>(), Is.EqualTo(fileId), "normalised to the library's own id");
        var files = data["Files"]!.AsArray();
        Assert.That(files.Count, Is.EqualTo(1), "two steps, one file: fetched once");
        Assert.That((files[0]!["StorageKey"]!.GetValue<string>(), files[0]!["FileName"]!.GetValue<string>(), files[0]!["ContentType"]!.GetValue<string>()),
            Is.EqualTo(($"{tenant}/{pid}/file/e1b2c3d4", "expenses-sample.csv", "text/csv")), "one sanitiser everywhere: a space becomes a dash, so the name is safe in a Content-Disposition header too");
    }

    [Test]
    public void A_file_of_the_library_is_downloaded_under_the_name_the_person_gave_it()
    {
        Assert.That(Services.AssetFileName.Declared("expenses sample.csv", "file", "asset://file/e1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c60", "text/csv"), Is.EqualTo("expenses-sample.csv"), "the person's own name, cleaned the one way the studio cleans names");
        Assert.That(Services.AssetFileName.Declared("../../etc/\"passwd\"", "file", "asset://file/e1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c60", "text/csv"), Is.EqualTo("etc-passwd"), "never a path, never a quote in the header");
        Assert.That(Services.AssetFileName.Declared(null, "file", "asset://file/e1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c60", "text/csv"), Is.EqualTo("file-e1b2c3d4.csv"), "none declared: the studio's own name");
        Assert.That(Services.AssetFileName.Extension("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"), Is.EqualTo("xlsx"));
    }

    [Test]
    public void A_walkthrough_without_a_still_moment_is_refused_at_the_edge_with_the_reason()
    {
        static CloudEventData.CloudEventRequest Ce(params string[] kinds) => new() { Data = new System.Text.Json.Nodes.JsonObject { ["Steps"] = new System.Text.Json.Nodes.JsonArray(kinds.Select(k => (System.Text.Json.Nodes.JsonNode)new System.Text.Json.Nodes.JsonObject { ["Kind"] = k }).ToArray()) } };
        Assert.That(Services.WalkthroughGuard.Check("record-walkthrough", Ce("navigate", "click", "scroll")), Does.Contain("never holds still"));
        Assert.That(Services.WalkthroughGuard.Check("record-walkthrough", Ce("navigate", "click", "pause")), Is.Null);
        Assert.That(Services.WalkthroughGuard.Check("record-walkthrough", Ce("navigate", "Wait", "scroll")), Is.Null, "a wait is a still moment too");
        Assert.That(Services.WalkthroughGuard.Check("rehearse-walkthrough", Ce("navigate", "click", "scroll")), Does.Contain("never holds still"), "a rehearsal walks the recording's steps: the same gate (2026-10-04)");
        Assert.That(Services.WalkthroughGuard.Check("rehearse-walkthrough", Ce("navigate", "pause")), Is.Null, "a look at a page: two steps, one of them still (the count is the schema's)");
        Assert.That(Services.WalkthroughGuard.Check("rehearse-walkthrough", Ce("navigate", "click")), Does.Contain("never holds still"), "a short rehearsal keeps the still moment");
        Assert.That(Services.WalkthroughGuard.Check("rehearse-walkthrough", Ce("navigate", "click")), Does.Contain("add the pause yourself").And.Not.Contain("the person"), "a rehearsal is the agent's own to mend");
        Assert.That(Services.WalkthroughGuard.Check("record-walkthrough", Ce("navigate", "click", "scroll")), Does.Contain("agree the flow with the person"), "a recording is spent, so its flow is agreed first");
        var misshapen = new CloudEventData.CloudEventRequest { Data = new System.Text.Json.Nodes.JsonObject { ["Steps"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject { ["Action"] = "navigate", ["Target"] = "https://example.com/" }, new System.Text.Json.Nodes.JsonObject { ["Action"] = "pause" }) } };
        Assert.That(Services.WalkthroughGuard.Check("rehearse-walkthrough", misshapen), Is.Null, "a step with no Kind is the schema's to refuse, by name: the gate would only mislead (2026-10-04)");
        Assert.That(Services.WalkthroughGuard.Check("start-project", Ce("click")), Is.Null, "other schemas pass through");
    }

    [Test]
    public void A_lane_hidden_by_the_allow_list_takes_its_recipes_with_it()
    {
        // Hide the voice: every recipe naming narrate-script (its own, and the whole-chain tutorial) goes with it.
        bool Allowed(string cmd) => cmd != "narrate-script";
        var ids = BestWorkflowCatalogue.BuildIndex(WorkflowSurface.Tenant, Allowed).Select(w => (string)w.GetType().GetProperty("id")!.GetValue(w)!).ToArray();
        Assert.That(ids, Does.Not.Contain("io.synion.workflows.narrate-a-script").And.Not.Contain("io.synion.workflows.produce-a-tutorial"));
        Assert.That(ids, Does.Contain("io.synion.workflows.start-a-project").And.Contain("io.synion.workflows.record-a-walkthrough"));
        Assert.That(BestWorkflowCatalogue.BuildRecipe("io.synion.workflows.narrate-a-script", "http://x", WorkflowSurface.Tenant, Allowed), Is.Null);
        Assert.That(BestWorkflowCatalogue.BuildRecipe("io.synion.workflows.narrate-a-script", "http://x", WorkflowSurface.Tenant, _ => true), Is.Not.Null);
        Assert.That(BestWorkflowCatalogue.BuildIndex(WorkflowSurface.Tenant).Length, Is.GreaterThan(ids.Length), "the unfiltered index still lists them");
    }
}

[TestFixture]
public class LibraryPagingTests
{
    private const string Tenant = "t1";
    private const string Project = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f";

    [Test]
    public void The_cursor_round_trips_and_unreadable_input_starts_from_the_top()
    {
        var at = new DateTime(2026, 9, 9, 14, 37, 12, 938, DateTimeKind.Utc);
        var read = Contracts.Model.Composing.AssetCursor.Read(Contracts.Model.Composing.AssetCursor.Write(at, "asset://image/abc"));
        Assert.That(read, Is.Not.Null);
        Assert.That(read!.Value.CreatedAtMs, Is.EqualTo(new DateTimeOffset(at).ToUnixTimeMilliseconds()),
            "epoch milliseconds, because that is what the store sorts a date on");
        Assert.That(read.Value.Id, Is.EqualTo("asset://image/abc"));
        foreach (var junk in new[] { null, "", "   ", "not-base64!!", "YWJj" })
            Assert.That(Contracts.Model.Composing.AssetCursor.Read(junk), Is.Null, $"'{junk}' reads as the newest page, never an error");
    }

    [Test]
    public async Task A_narration_take_older_than_the_first_page_is_still_found()
    {
        // The take the production chose is the OLDEST thing in a big library: one page would say "no scenes" about a
        // voice that is sitting right there, and refuse to render a video that is ready.
        var reader = new Tests.Fakes.FakeDataReader();
        const string script = "6dcde0d6-039d-4b7e-8b81-fc284261c80d";
        const string capture = "asset://capture/a1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5d";
        const string chosen = "11111111-2222-4333-8444-555555555555";
        var t0 = new DateTime(2026, 9, 1, 9, 0, 0, DateTimeKind.Utc);

        reader.Projects.Add(new Contracts.Model.Composing.ProjectDto { Id = Project, TenantId = Tenant, Status = "active", Accent = "#2563eb" });
        reader.Scripts.Add(new Contracts.Model.Writing.ScriptDto
        {
            Id = script, TenantId = Tenant, ProjectId = Project, CaptureId = capture, Status = "ready",
            Scenes = [new Contracts.Model.Writing.SceneDto { Index = 0, Title = "One", Narration = "Hello.", InMs = 0, OutMs = 2000 }]
        });
        // The chosen take first (oldest), then 250 narration assets of OTHER takes on top of it.
        reader.Assets.Add(new Contracts.Model.Composing.AssetDto
        {
            Id = "asset://narration/chosen-0", TenantId = Tenant, ProjectId = Project, Kind = "narration", Status = "ready", CreatedAt = t0,
            Narration = new() { NarrationId = chosen, ScriptId = script, SceneIndex = 0, Voice = "warm", DurationMs = 2000, Text = "Hello." }
        });
        for (var i = 0; i < 250; i++)
            reader.Assets.Add(new Contracts.Model.Composing.AssetDto
            {
                Id = $"asset://narration/other-{i:D3}", TenantId = Tenant, ProjectId = Project, Kind = "narration", Status = "ready", CreatedAt = t0.AddMinutes(i + 1),
                Narration = new() { NarrationId = "99999999-2222-4333-8444-555555555555", ScriptId = script, SceneIndex = 0, Voice = "warm", DurationMs = 1000, Text = "Other." }
            });
        reader.Productions.Add(new Contracts.Model.Composing.ProductionDto
        {
            Id = "5c1d9e2a-7b3f-4a8c-9d0e-1f2a3b4c5d6e", TenantId = Tenant, ProjectId = Project, Status = "draft",
            FootageAssetId = capture, ScriptId = script, NarrationId = chosen, BriefJson = Tests.Fakes.FakeDataReader.SomeBriefJson
        });
        reader.Assets.Add(new Contracts.Model.Composing.AssetDto { Id = capture, TenantId = Tenant, ProjectId = Project, Kind = "capture", Status = "ready", CreatedAt = t0, DurationSeconds = 10 });

        var ce = new CloudEventData.CloudEventRequest
        {
            Data = new System.Text.Json.Nodes.JsonObject
            {
                ["CorrelationId"] = "9a1b2c3d-4e5f-4a6b-8c7d-0e1f2a3b4c5d", ["TenantId"] = Tenant,
                ["ProjectId"] = Project, ["ProductionId"] = "5c1d9e2a-7b3f-4a8c-9d0e-1f2a3b4c5d6e"
            }
        };
        var refusal = await Services.CompositionEnricher.EnrichAsync("render-production", ce, Tenant, reader);
        Assert.That(refusal ?? "", Does.Not.Contain("has no scenes on this project yet"),
            "the take is 251 assets down; reading one page and refusing would block a render that is ready");
        Assert.That(refusal, Is.Null, "nothing else is missing either: the composition is complete and renders");
    }

    /// <summary>
    /// A VIDEO WITHOUT A VOICE DRAWS ITS WORDS (2026-10-01, the owner's decision): the 29 September demo's video had no voice and
    /// no captions, and explained nothing. With no take chosen the words are burned whatever set-overlays Captions says; with a
    /// voice, Captions alone decides, as it always has.
    /// </summary>
    [Test]
    public async Task A_video_without_a_voice_draws_its_words_and_one_with_a_voice_keeps_the_choice()
    {
        var reader = new Tests.Fakes.FakeDataReader();
        const string script = "6dcde0d6-039d-4b7e-8b81-fc284261c80d";
        const string capture = "asset://capture/a1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5d";
        const string take = "11111111-2222-4333-8444-555555555555";
        const string production = "5c1d9e2a-7b3f-4a8c-9d0e-1f2a3b4c5d6e";
        reader.Projects.Add(new Contracts.Model.Composing.ProjectDto { Id = Project, TenantId = Tenant, Status = "active" });
        reader.Scripts.Add(new Contracts.Model.Writing.ScriptDto
        {
            Id = script, TenantId = Tenant, ProjectId = Project, CaptureId = capture, Status = "ready",
            Scenes = [new Contracts.Model.Writing.SceneDto { Index = 0, Title = "One", Narration = "Open Filters, then choose Upload date.", InMs = 0, OutMs = 2000 }]
        });
        reader.Assets.Add(new Contracts.Model.Composing.AssetDto { Id = capture, TenantId = Tenant, ProjectId = Project, Kind = "capture", Status = "ready", DurationSeconds = 10 });
        reader.Assets.Add(new Contracts.Model.Composing.AssetDto
        {
            Id = "asset://narration/take-0", TenantId = Tenant, ProjectId = Project, Kind = "narration", Status = "ready",
            Narration = new() { NarrationId = take, ScriptId = script, SceneIndex = 0, Voice = "warm", DurationMs = 2000, Text = "Open Filters, then choose Upload date." }
        });
        var made = new Contracts.Model.Composing.ProductionDto
        {
            Id = production, TenantId = Tenant, ProjectId = Project, Status = "draft", FootageAssetId = capture, ScriptId = script, Captions = false,
            BriefJson = Tests.Fakes.FakeDataReader.SomeBriefJson
        };
        reader.Productions.Add(made);
        async Task<bool> Burns()
        {
            var ce = new CloudEventData.CloudEventRequest
            {
                Data = new System.Text.Json.Nodes.JsonObject { ["CorrelationId"] = "9a1b2c3d-4e5f-4a6b-8c7d-0e1f2a3b4c5d", ["TenantId"] = Tenant, ["ProjectId"] = Project, ["ProductionId"] = production }
            };
            Assert.That(await Services.CompositionEnricher.EnrichAsync("render-production", ce, Tenant, reader), Is.Null);
            return ((System.Text.Json.Nodes.JsonObject)((System.Text.Json.Nodes.JsonObject)ce.Data!)["Composition"]!)["BurnCaptions"]!.GetValue<bool>();
        }

        Assert.That(await Burns(), Is.True, "no voice: the words are drawn, Captions off or not");
        made.NarrationId = take;
        Assert.That(await Burns(), Is.False, "a voice, and Captions off: nothing drawn");
        made.Captions = true;
        Assert.That(await Burns(), Is.True, "a voice, and Captions on: drawn");
    }
}

public class SupportViewTests
{
    [Test]
    public async Task A_closed_accounts_feedback_leaves_the_studios_view_and_an_open_ones_stays()
    {
        var reader = new Tests.Fakes.FakeDataReader();
        reader.Accounts.Add(new Contracts.Model.Accounting.UserProfile { Id = "open-1", Email = "someone@example.com" });
        reader.Accounts.Add(new Contracts.Model.Accounting.UserProfile { Id = "e2e-1", Email = "e2e@example.com", ClosedAt = DateTime.UtcNow });
        reader.SupportMessages.Add(new Contracts.Model.Accounting.SupportMessageDto { DocType = "Feedback", Id = "f1", TenantId = "open-1", Message = "a real person wrote this" });
        reader.SupportMessages.Add(new Contracts.Model.Accounting.SupportMessageDto { DocType = "Feedback", Id = "f2", TenantId = "e2e-1", Message = "a test run wrote this" });

        var endpoint = new Services.PlatformQueryEndpoint();
        Services.Queries.SupportQueries.RegisterPlatform(endpoint, reader);   // list-feedbacks is the ADMIN inbox, on the platform catalogue: the platform credential and the admin lane
        var result = await endpoint.ExecuteAsync("platform-001", "list-feedbacks", new Dictionary<string, string?>());
        var json = JsonSerializer.Serialize(result.Data);

        Assert.That(json, Does.Contain("a real person wrote this"), "an open account's words stay");
        Assert.That(json, Does.Not.Contain("a test run wrote this"),
            "a closed account's do not: asked of the ACCOUNT, so it is true of messages written before closing existed");
    }
}

public class RetentionTests
{
    private const string Project = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f";
    private static readonly DateTime T0 = new(2026, 9, 1, 9, 0, 0, DateTimeKind.Utc);
    private static readonly Contracts.Model.Composing.RetentionPolicy On = new() { SweepUnused = true, UnusedAfterDays = 7 };

    private static Contracts.Model.Composing.AssetDto Asset(string id, string kind, string? source = null, DateTime? expires = null, DateTime? purged = null) => new()
    { Id = id, ProjectId = Project, Kind = kind, Source = source ?? "", Status = "ready", CreatedAt = T0, ExpiresAt = expires, PurgedAt = purged, StorageKey = "k" };

    [Test]
    public void What_a_live_video_holds_has_no_date_and_what_nothing_holds_gets_one()
    {
        const string footage = "asset://capture/22222222-2222-4222-8222-222222222222";
        const string spare = "asset://capture/33333333-3333-4333-8333-333333333333";
        const string take = "11111111-2222-4333-8444-555555555555";
        var held = Contracts.Model.Composing.Holdings.Of(
            [new Contracts.Model.Composing.ProductionDto { Status = "draft", FootageAssetId = footage, NarrationId = take }],
            ["asset://image/99999999-9999-4999-8999-999999999999"]);

        Assert.That(Contracts.Model.Composing.Assets.ExpiryOf(Asset(footage, "capture"), On, held), Is.Null,
            "a video's own footage is never on a clock");
        Assert.That(Contracts.Model.Composing.Assets.ExpiryOf(Asset(spare, "capture"), On, held), Is.EqualTo(T0.AddDays(7)),
            "created + the ONE configured window, which is the number the janitor uses");
        Assert.That(Contracts.Model.Composing.Assets.ExpiryOf(Asset("asset://image/99999999-9999-4999-8999-999999999999", "image"), On, held), Is.Null,
            "the brand kit's logo");

        var voiced = Asset("asset://narration/44444444-4444-4444-8444-444444444444", "narration");
        voiced.Narration = new() { NarrationId = take, ScriptId = "s", SceneIndex = 0, Voice = "warm", Text = "x" };
        Assert.That(Contracts.Model.Composing.Assets.ExpiryOf(voiced, On, held), Is.Null, "the take the video is voiced with");
        voiced.Narration = new() { NarrationId = "99999999-2222-4333-8444-555555555555", ScriptId = "s", SceneIndex = 0, Voice = "warm", Text = "x" };
        Assert.That(Contracts.Model.Composing.Assets.ExpiryOf(voiced, On, held), Is.EqualTo(T0.AddDays(7)), "a take it is not");
    }

    [Test]
    public void Every_card_of_the_cut_every_source_of_its_script_and_every_keyed_module_is_held()
    {
        // synion.io, 2026-09-19: the closing card of a rendered video carried an expiry a week out - only the card that
        // OPENS a cut was held - and 46 clips a person had named, tagged and keyed as a reusable library were all dated
        // because no script pointed at them that week.
        const string opening = "asset://clip/7114fb73-2773-4aed-adf6-5834206338bf", closing = "asset://clip/813476ee-dcbc-4e0d-ae31-003d5e00e73d";
        const string between = "asset://clip/aaaaaaaa-0000-4000-8000-000000000001", spare = "asset://clip/aaaaaaaa-0000-4000-8000-000000000002";
        const string footage = "asset://capture/22222222-2222-4222-8222-222222222222", second = "asset://capture/33333333-3333-4333-8333-333333333333";
        const string bumper = "asset://clip/aaaaaaaa-0000-4000-8000-000000000003", idle = "asset://capture/44444444-4444-4444-8444-444444444444";
        var production = new Contracts.Model.Composing.ProductionDto
        {
            Status = "rendered", FootageAssetId = footage, IntroAssetId = opening, ScriptId = "script-1",
            Placements = [new() { AssetId = opening, At = "start" }, new() { AssetId = between, At = "after-scene", SceneIndex = 2 }, new() { AssetId = closing, At = "end" }]
        };
        var script = new Contracts.Model.Writing.ScriptDto
        {
            Id = "script-1", CaptureId = footage,
            Scenes = [new() { Index = 0 }, new() { Index = 1, CaptureId = second }, new() { Index = 2, CaptureId = bumper }]
        };
        var held = Contracts.Model.Composing.Holdings.Of([production], [], [script]);

        foreach (var (id, kind, why) in new[] {
            (closing, "clip", "the card that closes the cut"), (between, "clip", "a card between two scenes"),
            (second, "capture", "another recording a scene is cut from"), (bumper, "clip", "a clip of the person's own a scene is cut from") })
            Assert.That(Contracts.Model.Composing.Assets.ExpiryOf(Asset(id, kind), On, held), Is.Null, why);
        Assert.That(Contracts.Model.Composing.Assets.ExpiryOf(Asset(spare, "clip"), On, held), Is.EqualTo(T0.AddDays(7)), "a card nothing plays is still dated");
        Assert.That(Contracts.Model.Composing.Assets.ExpiryOf(Asset(idle, "capture"), On, held), Is.EqualTo(T0.AddDays(7)), "and a recording nothing is cut from");

        // A script nobody chose holds nothing: drafts pile up, and what they were cut from is not thereby a video's.
        var unchosen = Contracts.Model.Composing.Holdings.Of([new Contracts.Model.Composing.ProductionDto { Status = "draft", FootageAssetId = footage }], [], [script]);
        Assert.That(Contracts.Model.Composing.Assets.ExpiryOf(Asset(second, "capture"), On, unchosen), Is.EqualTo(T0.AddDays(7)));
        // And an archived production holds nothing, script and cards included.
        production.Status = "archived";
        Assert.That(Contracts.Model.Composing.Assets.ExpiryOf(Asset(closing, "clip"), On, Contracts.Model.Composing.Holdings.Of([production], [], [script])), Is.EqualTo(T0.AddDays(7)));

        // A module key is a promise that something will follow it: the library is kept until the person lets it go.
        var module = Asset(spare, "clip"); module.ModuleKey = "expense-outro-support-employee";
        var recording = Asset(idle, "capture"); recording.ModuleKey = "checkout-step-2";
        var none = Contracts.Model.Composing.Holdings.Of([], []);
        Assert.That(Contracts.Model.Composing.Assets.ExpiryOf(module, On, none), Is.Null, "a keyed clip no script points at this week");
        Assert.That(Contracts.Model.Composing.Assets.ExpiryOf(recording, On, none), Is.Null, "and a keyed recording");
        Assert.That(Contracts.Model.Composing.Assets.ReasonUnused(module, none), Is.Null, "the janitor asks the same question and gets the same answer");
        module.ExpiresAt = T0.AddDays(30);
        Assert.That(Contracts.Model.Composing.Assets.ExpiryOf(module, On, none), Is.EqualTo(T0.AddDays(30)), "an expiry already WRITTEN (the project was archived) still wins: a key does not outlive its project");
    }

    [Test]
    public void The_switch_the_written_expiry_and_a_store_that_would_not_answer()
    {
        var none = Contracts.Model.Composing.Holdings.Of([], []);
        var spare = Asset("asset://capture/33333333-3333-4333-8333-333333333333", "capture");

        Assert.That(Contracts.Model.Composing.Assets.ExpiryOf(spare, new Contracts.Model.Composing.RetentionPolicy { SweepUnused = false, UnusedAfterDays = 7 }, none), Is.Null,
            "with the sweep off the edge promises nothing, because nothing will happen");

        var archived = Asset("asset://capture/44444444-4444-4444-8444-444444444444", "capture", expires: T0.AddDays(30));
        Assert.That(Contracts.Model.Composing.Assets.ExpiryOf(archived, On, none), Is.EqualTo(T0.AddDays(30)),
            "an expiry already written wins: the janitor acts on it and the sweep skips anything that has one");

        var gone = Asset("asset://render/55555555-5555-4555-8555-555555555555", "render", purged: T0.AddDays(2));
        Assert.That(Contracts.Model.Composing.Assets.ExpiryOf(gone, On, none), Is.Null, "already gone: purgedAt is the date that matters");

        Assert.That(Contracts.Model.Composing.Assets.ExpiryOf(Asset("asset://render/66666666-6666-4666-8666-666666666666", "render"), On, none), Is.Null,
            "a render is what the person came for: the sweep never takes one");
        Assert.That(Contracts.Model.Composing.Assets.ExpiryOf(Asset("asset://audio/77777777-7777-4777-8777-777777777777", "audio"), On, none), Is.Null,
            "and a file the person brought is theirs");

        Assert.That(Contracts.Model.Composing.Assets.ExpiryOf(spare, On, Contracts.Model.Composing.Holdings.Everything), Is.Null,
            "a store that would not answer holds EVERYTHING: better no date than one on a video's own footage");
    }

    [Test]
    public void The_shipped_policy_is_one_document_and_the_edge_reads_the_same_one_the_janitor_does()
    {
        var path = Path.Combine(Path.GetDirectoryName(RealSchemaProvider.SchemasDir())!, "retention.json");
        Assert.That(File.Exists(path), Is.True, $"the policy ships with the edge: {path}");
        var doc = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(path)).GetProperty("Retention");
        Assert.That(doc.GetProperty("UnusedAfterDays").GetInt32(), Is.GreaterThan(0));
        Assert.That(doc.TryGetProperty("SweepUnused", out _), Is.True);

        // The number must not be written anywhere else in this repo: a second copy is a countdown the sweep ignores.
        var strays = typeof(AppSettings).GetProperties().Select(pr => pr.Name)
            .Where(n => n.Contains("Unused", StringComparison.OrdinalIgnoreCase) || n.Contains("Sweep", StringComparison.OrdinalIgnoreCase)).ToArray();
        Assert.That(strays, Is.Empty, "retention lives in AppSettings.Retention and nowhere else");
    }
}

/// <summary>A module named by its KEY on the composition commands (2026-09-18): resolved at the edge to the holder, checked for kind, the key gone from the wire.</summary>
public class KeyedCommandsTests
{
    private const string Tenant = "t1";
    private const string Project = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f";
    private const string Prod = "5c1d9e2a-7b3f-4a8c-9d0e-1f2a3b4c5d6e";
    private const string Capture = "asset://capture/22222222-2222-4222-8222-222222222222";
    private const string Other = "asset://capture/33333333-3333-4333-8333-333333333333";
    private const string Card = "asset://clip/cccccccc-0000-4000-8000-000000000001";

    private static Tests.Fakes.FakeDataReader Reader()
    {
        var r = new Tests.Fakes.FakeDataReader();
        r.Productions.Add(new Contracts.Model.Composing.ProductionDto { Id = Prod, TenantId = Tenant, ProjectId = Project, Status = "draft" });
        r.Assets.Add(new Contracts.Model.Composing.AssetDto { Id = Capture, TenantId = Tenant, ProjectId = Project, Kind = "capture", Status = "ready", StorageKey = "k/c", DurationSeconds = 30, ModuleKey = "checkout-step-2", Name = "The checkout, step two" });
        r.Assets.Add(new Contracts.Model.Composing.AssetDto { Id = Other, TenantId = Tenant, ProjectId = Project, Kind = "capture", Status = "ready", StorageKey = "k/o", DurationSeconds = 30, ModuleKey = "pricing" });
        r.Assets.Add(new Contracts.Model.Composing.AssetDto { Id = Card, TenantId = Tenant, ProjectId = Project, Kind = "clip", Source = "upload", Status = "ready", StorageKey = "k/b", ModuleKey = "bumper" });
        return r;
    }

    private static System.Text.Json.Nodes.JsonObject Data(CloudEventData.CloudEventRequest ce) => (System.Text.Json.Nodes.JsonObject)ce.Data!;

    [Test]
    public async Task Choose_footage_and_place_card_take_a_key_resolve_it_to_the_holder_and_say_what_is_wrong_with_one()
    {
        var reader = Reader();
        var ce = new CloudEventData.CloudEventRequest { Data = new System.Text.Json.Nodes.JsonObject { ["CorrelationId"] = Prod, ["TenantId"] = Tenant, ["CaptureKey"] = "Checkout-Step-2" } };
        Assert.That(await Services.CompositionEnricher.EnrichAsync("choose-footage", ce, Tenant, reader), Is.Null);
        Assert.That((Data(ce)["CaptureId"]!.GetValue<string>(), Data(ce).ContainsKey("CaptureKey")), Is.EqualTo((Capture, false)), "the id the Composer knows, the key gone from the wire");

        var plain = new CloudEventData.CloudEventRequest { Data = new System.Text.Json.Nodes.JsonObject { ["CorrelationId"] = Prod, ["TenantId"] = Tenant, ["CaptureId"] = Capture } };
        Assert.That(await Services.CompositionEnricher.EnrichAsync("choose-footage", plain, Tenant, new Tests.Fakes.FakeDataReader()), Is.Null, "no key: untouched, no store read");

        CloudEventData.CloudEventRequest Footage(string key, string? id = null) => new() { Data = new System.Text.Json.Nodes.JsonObject { ["CorrelationId"] = Prod, ["TenantId"] = Tenant, ["CaptureKey"] = key, ["CaptureId"] = id } };
        Assert.That(await Services.CompositionEnricher.EnrichAsync("choose-footage", Footage("nobody"), Tenant, reader), Does.Contain("No asset of this project holds the key 'nobody'"));
        Assert.That(await Services.CompositionEnricher.EnrichAsync("choose-footage", Footage("bumper"), Tenant, reader), Does.Contain("a clip, not a capture"), "the holder is named with its kind");
        Assert.That(await Services.CompositionEnricher.EnrichAsync("choose-footage", Footage("checkout-step-2", Other), Tenant, reader), Does.Contain("name different assets"));
        Assert.That(await Services.CompositionEnricher.EnrichAsync("choose-footage", Footage("checkout-step-2", Capture), Tenant, reader), Is.Null, "the same asset named both ways is fine");
        Assert.That(await Services.CompositionEnricher.EnrichAsync("choose-footage", Footage(""), Tenant, reader), Does.Contain("CaptureKey must be a module key"));
        var elsewhere = new CloudEventData.CloudEventRequest { Data = new System.Text.Json.Nodes.JsonObject { ["CorrelationId"] = "9c3a7f4e-5d6b-4e8f-a0b1-2c3d4e5f6a7b", ["TenantId"] = Tenant, ["CaptureKey"] = "checkout-step-2" } };
        Assert.That(await Services.CompositionEnricher.EnrichAsync("choose-footage", elsewhere, Tenant, reader), Does.StartWith("No production"));

        var card = new CloudEventData.CloudEventRequest { Data = new System.Text.Json.Nodes.JsonObject { ["CorrelationId"] = Prod, ["TenantId"] = Tenant, ["Key"] = "bumper", ["At"] = "start" } };
        Assert.That(await Services.CompositionEnricher.EnrichAsync("place-card", card, Tenant, reader), Is.Null);
        Assert.That((Data(card)["AssetId"]!.GetValue<string>(), Data(card).ContainsKey("Key"), Data(card)["At"]!.GetValue<string>()), Is.EqualTo((Card, false, "start")));
        var wrong = new CloudEventData.CloudEventRequest { Data = new System.Text.Json.Nodes.JsonObject { ["CorrelationId"] = Prod, ["TenantId"] = Tenant, ["Key"] = "checkout-step-2", ["At"] = "end" } };
        Assert.That(await Services.CompositionEnricher.EnrichAsync("place-card", wrong, Tenant, reader), Does.Contain("('The checkout, step two'), a capture, not a clip"));
    }

    /// <summary>
    /// The three commands that named their module only by id (2026-10-16, Sudio.Docs#26): choose-intro takes IntroKey,
    /// change-music MusicKey and set-brand LogoKey, resolved as the others are, the key gone from the wire.
    /// </summary>
    [Test]
    public async Task Choose_intro_change_music_and_set_brand_take_a_key_and_send_the_id_the_composer_knows()
    {
        const string Music = "asset://audio/aaaaaaaa-0000-4000-8000-000000000002";
        const string Logo = "asset://image/bbbbbbbb-0000-4000-8000-000000000003";
        var reader = Reader();
        reader.Projects.Add(new Contracts.Model.Composing.ProjectDto { Id = Project, TenantId = Tenant, Name = "Acme", Status = "active" });
        reader.Assets.Add(new Contracts.Model.Composing.AssetDto { Id = Music, TenantId = Tenant, ProjectId = Project, Kind = "audio", Status = "ready", StorageKey = "k/m", ModuleKey = "theme" });
        reader.Assets.Add(new Contracts.Model.Composing.AssetDto { Id = Logo, TenantId = Tenant, ProjectId = Project, Kind = "image", Status = "ready", StorageKey = "k/l", ModuleKey = "logo" });
        CloudEventData.CloudEventRequest Ce(params (string Name, string Value)[] fields)
        {
            var data = new System.Text.Json.Nodes.JsonObject { ["TenantId"] = Tenant };
            foreach (var (name, value) in fields) data[name] = value;
            return new() { Data = data };
        }

        var intro = Ce(("CorrelationId", Prod), ("IntroKey", "bumper"));
        Assert.That(await Services.CompositionEnricher.EnrichAsync("choose-intro", intro, Tenant, reader), Is.Null);
        Assert.That((Data(intro)["IntroAssetId"]!.GetValue<string>(), Data(intro).ContainsKey("IntroKey")), Is.EqualTo((Card, false)));
        Assert.That(await Services.CompositionEnricher.EnrichAsync("choose-intro", Ce(("CorrelationId", Prod), ("IntroKey", "theme")), Tenant, reader), Does.Contain("a audio, not a clip"), "the holder is named with its kind");

        var music = Ce(("CorrelationId", Prod), ("MusicKey", "theme"));
        Assert.That(await Services.CompositionEnricher.EnrichAsync("change-music", music, Tenant, reader), Is.Null);
        Assert.That((Data(music)["MusicAssetId"]!.GetValue<string>(), Data(music).ContainsKey("MusicKey")), Is.EqualTo((Music, false)));
        Assert.That(await Services.CompositionEnricher.EnrichAsync("change-music", Ce(("CorrelationId", Prod), ("MusicKey", "nobody")), Tenant, reader),
            Does.Contain("No asset of this project holds the key 'nobody'. The project's audio assets: " + Music + " (key theme)").And.Contain("do not guess another key"),
            "a guessed key (Sudio.Docs#119) is answered with what the project has");
        reader.Assets.RemoveAll(a => a.Id == Music);
        Assert.That(await Services.CompositionEnricher.EnrichAsync("change-music", Ce(("CorrelationId", Prod), ("MusicKey", "piano-leggero")), Tenant, reader),
            Does.Contain("the project has no audio at all").And.Contain("the list-music QUERY (GET /queries/list-music), not a command").And.Contain("request-uploads with Kind audio"),
            "no music at all: Sudio's library, or the person's own (Sudio.Docs#120)");
        reader.Assets.Add(new Contracts.Model.Composing.AssetDto { Id = Music, TenantId = Tenant, ProjectId = Project, Kind = "audio", Status = "ready", StorageKey = "k/m", ModuleKey = "theme" });

        var brand = Ce(("CorrelationId", Project), ("LogoKey", "logo"));
        Assert.That(await Services.CompositionEnricher.EnrichAsync("set-brand", brand, Tenant, reader), Is.Null);
        Assert.That((Data(brand)["LogoAssetId"]!.GetValue<string>(), Data(brand).ContainsKey("LogoKey")), Is.EqualTo((Logo, false)), "the image of the project holding the key, the key gone");
        Assert.That(await Services.CompositionEnricher.EnrichAsync("set-brand", Ce(("CorrelationId", Project), ("LogoKey", "bumper")), Tenant, reader), Does.Contain("a clip, not a image"), "a clip is not a logo");
        Assert.That(await Services.CompositionEnricher.EnrichAsync("set-brand", Ce(("CorrelationId", Project), ("LogoKey", "logo"), ("LogoAssetId", "asset://image/cccccccc-0000-4000-8000-000000000004")), Tenant, reader), Does.Contain("name different assets"));
        Assert.That(await Services.CompositionEnricher.EnrichAsync("set-brand", Ce(("CorrelationId", Project), ("LogoKey", "")), Tenant, reader), Does.Contain("LogoKey must be a module key"));
    }

    /// <summary>
    /// A VARIANT substitutes its own modules by the same key (2026-09-18, #10): the asset keyed '{key}-{audience}' or
    /// '{key}-{language}' is preferred when the project has one; every other production gets '{key}' itself.
    /// </summary>
    [Test]
    public async Task A_variant_finds_its_own_recording_by_the_same_key_when_one_is_keyed_for_its_audience_or_language()
    {
        var reader = Reader();
        const string Enterprise = "asset://capture/66666666-6666-4666-8666-666666666666";
        const string Italian = "asset://capture/77777777-7777-4777-8777-777777777777";
        reader.Assets.Add(new Contracts.Model.Composing.AssetDto { Id = Enterprise, TenantId = Tenant, ProjectId = Project, Kind = "capture", Status = "ready", StorageKey = "k/e", ModuleKey = "checkout-step-2-enterprise" });
        reader.Assets.Add(new Contracts.Model.Composing.AssetDto { Id = Italian, TenantId = Tenant, ProjectId = Project, Kind = "capture", Status = "ready", StorageKey = "k/i", ModuleKey = "checkout-step-2-it" });
        var production = reader.Productions[0];
        CloudEventData.CloudEventRequest Footage() => new() { Data = new System.Text.Json.Nodes.JsonObject { ["CorrelationId"] = Prod, ["TenantId"] = Tenant, ["CaptureKey"] = "checkout-step-2" } };
        async Task<string> Resolved() { var ce = Footage(); Assert.That(await Services.CompositionEnricher.EnrichAsync("choose-footage", ce, Tenant, reader), Is.Null); return Data(ce)["CaptureId"]!.GetValue<string>(); }

        Assert.That(await Resolved(), Is.EqualTo(Capture), "no variant: the key itself");
        production.Language = "it";
        Assert.That(await Resolved(), Is.EqualTo(Italian), "an Italian variant: the recording keyed for Italian");
        production.Audience = "Enterprise";
        Assert.That(await Resolved(), Is.EqualTo(Enterprise), "the audience comes before the language, and is slugged");
        production.Audience = "developers";
        Assert.That(await Resolved(), Is.EqualTo(Italian), "no recording keyed for developers: the language's");
        production.Language = "de";
        Assert.That(await Resolved(), Is.EqualTo(Capture), "none keyed for either: the key itself");
    }

    [Test]
    public async Task Submit_script_takes_a_key_for_its_capture_and_for_a_scenes_recording()
    {
        var reader = Reader();
        System.Text.Json.Nodes.JsonObject Scene(int inMs, int outMs, string? key = null, string? id = null) => new() { ["Title"] = "T", ["InMs"] = inMs, ["OutMs"] = outMs, ["Narration"] = "Words.", ["CaptureKey"] = key, ["CaptureId"] = id };
        CloudEventData.CloudEventRequest Ce(string? key, string? id, params System.Text.Json.Nodes.JsonObject[] scenes) => new()
        {
            Data = new System.Text.Json.Nodes.JsonObject { ["CorrelationId"] = "7a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d", ["TenantId"] = Tenant, ["ProjectId"] = Project, ["CaptureKey"] = key, ["CaptureId"] = id, ["Language"] = "en", ["Scenes"] = new System.Text.Json.Nodes.JsonArray(scenes) }
        };
        var ce = Ce("checkout-step-2", null, Scene(0, 4000), Scene(0, 3000, key: "pricing"));
        Assert.That(await Services.CompositionEnricher.EnrichAsync("submit-script", ce, Tenant, reader), Is.Null);
        var data = Data(ce);
        Assert.That((data["CaptureId"]!.GetValue<string>(), data.ContainsKey("CaptureKey")), Is.EqualTo((Capture, false)));
        var second = (System.Text.Json.Nodes.JsonObject)data["Scenes"]![1]!;
        Assert.That((second["CaptureId"]!.GetValue<string>(), second.ContainsKey("CaptureKey")), Is.EqualTo((Other, false)), "the scene's recording, resolved from its key");

        Assert.That(await Services.CompositionEnricher.EnrichAsync("submit-script", Ce("nobody", null, Scene(0, 4000)), Tenant, reader), Does.Contain("holds the key 'nobody'"));
        Assert.That(await Services.CompositionEnricher.EnrichAsync("submit-script", Ce(null, null, Scene(0, 4000)), Tenant, reader), Does.StartWith("Scene 1 names nothing to show"), "no recording: every scene names what it shows (Sudio.Docs#120)");
        Assert.That(await Services.CompositionEnricher.EnrichAsync("submit-script", Ce("bumper", null, Scene(0, 4000)), Tenant, reader), Does.StartWith("The key 'bumper' is held by").And.Contain("a clip, not a capture"), "the script's OWN capture is a capture");
        Assert.That(await Services.CompositionEnricher.EnrichAsync("submit-script", Ce("checkout-step-2", Other, Scene(0, 4000)), Tenant, reader), Does.Contain("name different recordings"));
    }

    /// <summary>
    /// A scene may be cut from a CLIP or a RENDER of the project, not only a recording (2026-09-18):
    /// SourceAssetId / SourceKey on the wire, CaptureId / CaptureKey the older way of saying a recording; whatever was said
    /// lands in the one field the ScreenWriter knows. An image is not a stretch of anything.
    /// </summary>
    [Test]
    public async Task A_scene_may_be_cut_from_a_clip_or_a_render_named_by_id_or_by_key()
    {
        var reader = Reader();
        const string Render = "asset://render/44444444-4444-4444-8444-444444444444";
        const string Image = "asset://image/55555555-5555-4555-8555-555555555555";
        reader.Assets.Add(new Contracts.Model.Composing.AssetDto { Id = Render, TenantId = Tenant, ProjectId = Project, Kind = "render", Source = "renderer", Status = "ready", StorageKey = "k/r", DurationSeconds = 20 });
        reader.Assets.Add(new Contracts.Model.Composing.AssetDto { Id = Image, TenantId = Tenant, ProjectId = Project, Kind = "image", Status = "ready", StorageKey = "k/i" });
        System.Text.Json.Nodes.JsonObject Scene(int inMs, int outMs, string? source = null, string? sourceKey = null, string? captureId = null) => new() { ["Title"] = "T", ["InMs"] = inMs, ["OutMs"] = outMs, ["Narration"] = "Words.", ["SourceAssetId"] = source, ["SourceKey"] = sourceKey, ["CaptureId"] = captureId };
        CloudEventData.CloudEventRequest Ce(params System.Text.Json.Nodes.JsonObject[] scenes) => new()
        {
            Data = new System.Text.Json.Nodes.JsonObject { ["CorrelationId"] = "7a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d", ["TenantId"] = Tenant, ["ProjectId"] = Project, ["CaptureId"] = Capture, ["Language"] = "en", ["Scenes"] = new System.Text.Json.Nodes.JsonArray(scenes) }
        };

        var ce = Ce(Scene(0, 4000), Scene(0, 2000, source: Card), Scene(0, 5000, sourceKey: "pricing"), Scene(5000, 9000, source: Render), Scene(4000, 8000, captureId: Capture));
        Assert.That(await Services.CompositionEnricher.EnrichAsync("submit-script", ce, Tenant, reader), Is.Null);
        var scenes = Data(ce)["Scenes"]!.AsArray().Select(s => (System.Text.Json.Nodes.JsonObject)s!).ToList();
        Assert.That(scenes.Select(s => s["CaptureId"]?.GetValue<string>()), Is.EqualTo(new[] { null, Card, Other, Render, null }), "a clip by id, a recording by key, a render by id, the script's own capture said the older way: all land in CaptureId, or in nothing");
        Assert.That(scenes.SelectMany(s => s.Select(kv => kv.Key)), Has.None.EqualTo("SourceAssetId").And.None.EqualTo("SourceKey").And.None.EqualTo("CaptureKey"), "the wire's names leave; the ScreenWriter sees one field");

        // A picture is held for its scene (2026-10-16, Sudio.Docs#120): HoldMs becomes 0..HoldMs of it, and it may go without words.
        var picture = Ce(Scene(0, 4000), new System.Text.Json.Nodes.JsonObject { ["Title"] = "P", ["SourceAssetId"] = Image, ["HoldMs"] = 3000 });
        Assert.That(await Services.CompositionEnricher.EnrichAsync("submit-script", picture, Tenant, reader), Is.Null);
        var held = Data(picture)["Scenes"]![1]!.AsObject();
        Assert.That((held["InMs"]!.GetValue<int>(), held["OutMs"]!.GetValue<int>(), held["CaptureId"]!.GetValue<string>(), held.ContainsKey("HoldMs")), Is.EqualTo((0, 3000, Image, false)));
        Assert.That(await Services.CompositionEnricher.EnrichAsync("submit-script", Ce(Scene(0, 4000), new System.Text.Json.Nodes.JsonObject { ["SourceAssetId"] = Image, ["HoldMs"] = 3000, ["InMs"] = 500 }), Tenant, reader), Does.Contain("held for HoldMs alone"));
        Assert.That(await Services.CompositionEnricher.EnrichAsync("submit-script", Ce(Scene(0, 4000), new System.Text.Json.Nodes.JsonObject { ["SourceAssetId"] = Image, ["InMs"] = 0 }), Tenant, reader), Does.Contain("say how long it stays with HoldMs"));
        Assert.That(await Services.CompositionEnricher.EnrichAsync("submit-script", Ce(Scene(0, 4000), new System.Text.Json.Nodes.JsonObject { ["SourceAssetId"] = Card, ["HoldMs"] = 3000 }), Tenant, reader), Does.Contain("HoldMs, which is for a picture"));
        var noRecording = Ce(new System.Text.Json.Nodes.JsonObject { ["SourceAssetId"] = Image, ["HoldMs"] = 3000 }, new System.Text.Json.Nodes.JsonObject { ["SourceAssetId"] = Image, ["HoldMs"] = 2000 }, Scene(0, 2000, source: Card));
        Data(noRecording).Remove("CaptureId");
        Assert.That(await Services.CompositionEnricher.EnrichAsync("submit-script", noRecording, Tenant, reader), Is.Null, "no recording, the same picture twice, a clip with words");
        Assert.That(Data(noRecording).ContainsKey("Capture"), Is.False, "nothing to stamp");
        Assert.That(await Services.CompositionEnricher.EnrichAsync("submit-script", Ce(Scene(0, 4000), Scene(0, 2000, source: Card, sourceKey: "pricing")), Tenant, reader), Does.Contain("name different assets"));
        Assert.That(await Services.CompositionEnricher.EnrichAsync("submit-script", Ce(Scene(0, 4000), Scene(0, 2000, sourceKey: "nobody")), Tenant, reader), Does.StartWith("Scene 2: No asset of this project holds the key 'nobody'"));
    }
}

/// <summary>describe-asset (2026-09-18): the edge is the one gate — it sees every asset of the project, whichever component made it — and a key is one asset's.</summary>
public class DescribeAssetTests
{
    private const string Tenant = "t1";
    private const string Project = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f";
    private const string Capture = "asset://capture/22222222-2222-4222-8222-222222222222";
    private const string Render = "asset://render/44444444-4444-4444-8444-444444444444";

    private static CloudEventData.CloudEventRequest Ce(string assetId = Capture, string project = Project, string? key = "checkout-step-2") => new()
    {
        Data = new System.Text.Json.Nodes.JsonObject { ["CorrelationId"] = project, ["TenantId"] = Tenant, ["AssetId"] = assetId, ["Name"] = "The checkout, step two", ["Key"] = key }
    };

    [Test]
    public async Task Any_asset_of_the_project_may_be_described_and_a_key_is_one_assets()
    {
        var reader = new Tests.Fakes.FakeDataReader();
        Task<string?> Run(CloudEventData.CloudEventRequest ce) => Services.CompositionEnricher.EnrichAsync("describe-asset", ce, Tenant, reader);
        Assert.That(await Run(Ce(project: "nope")), Does.Contain("CorrelationId must be the project id"));
        Assert.That(await Run(Ce(assetId: "22222222-2222-4222-8222-222222222222")), Does.Contain("asset://{kind}/{uuid}"));
        Assert.That(await Run(Ce()), Does.StartWith("No asset"));

        var capture = new Contracts.Model.Composing.AssetDto { Id = Capture, TenantId = Tenant, ProjectId = Project, Kind = "capture", Status = "ready", StorageKey = "k/c" };
        var render = new Contracts.Model.Composing.AssetDto { Id = Render, TenantId = Tenant, ProjectId = Project, Kind = "render", Source = "renderer", Status = "ready", StorageKey = "k/r" };
        reader.Assets.Add(capture); reader.Assets.Add(render);
        Assert.That(await Run(Ce(project: "aaaaaaaa-0000-4000-8000-000000000001")), Does.Contain("belongs to project"));
        var ce = Ce(key: "Checkout-Step-2");
        Assert.That(await Run(ce), Is.Null, "a free key on a capture");
        Assert.That(((System.Text.Json.Nodes.JsonObject)ce.Data!)["Key"]!.GetValue<string>(), Is.EqualTo("checkout-step-2"), "normalised");
        Assert.That(await Run(Ce(assetId: Render)), Is.Null, "a render this tenant's Composer never minted is described all the same: the edge sees every kind");

        capture.ModuleKey = "checkout-step-2"; capture.Name = "The checkout, step two";
        Assert.That(await Run(Ce(assetId: Render)), Does.Contain("held by " + Capture).And.Contain("'The checkout, step two'"), "one asset per key: the holder is named, with its name when it has one");
        Assert.That(await Run(Ce()), Is.Null, "the holder describing itself again with its own key is fine");
        Assert.That(await Run(Ce(assetId: Render, key: null)), Is.Null, "no key asked: nothing to contest");
        Assert.That(await Run(Ce(assetId: Render, key: "")), Is.Null, "releasing a key never contests one");
        capture.PurgedAt = DateTime.UtcNow;
        Assert.That(await Run(Ce(assetId: Render)), Is.Null, "a purged holder holds nothing");
        Assert.That(await Run(Ce()), Does.Contain("removed from storage"));
    }
}

public class RemoveAssetTests
{
    private const string Tenant = "t1";
    private const string Project = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f";
    private const string Prod = "5c1d9e2a-7b3f-4a8c-9d0e-1f2a3b4c5d6e";

    private static CloudEventData.CloudEventRequest Ce(string assetId, string project = Project) => new()
    {
        Data = new System.Text.Json.Nodes.JsonObject { ["CorrelationId"] = project, ["TenantId"] = Tenant, ["AssetId"] = assetId }
    };

    private static Tests.Fakes.FakeDataReader Reader(out string spare)
    {
        var r = new Tests.Fakes.FakeDataReader();
        r.Projects.Add(new Contracts.Model.Composing.ProjectDto { Id = Project, TenantId = Tenant, Status = "active", LogoAssetId = "asset://image/11111111-1111-4111-8111-111111111111" });
        r.Assets.Add(new Contracts.Model.Composing.AssetDto { Id = "asset://image/11111111-1111-4111-8111-111111111111", TenantId = Tenant, ProjectId = Project, Kind = "image", Status = "ready", StorageKey = "k/logo", Bytes = 100 });
        r.Assets.Add(new Contracts.Model.Composing.AssetDto { Id = "asset://capture/22222222-2222-4222-8222-222222222222", TenantId = Tenant, ProjectId = Project, Kind = "capture", Status = "ready", StorageKey = "k/footage", Bytes = 2000 });
        spare = "asset://capture/33333333-3333-4333-8333-333333333333";
        r.Assets.Add(new Contracts.Model.Composing.AssetDto { Id = spare, TenantId = Tenant, ProjectId = Project, Kind = "capture", Status = "ready", StorageKey = "k/spare", Bytes = 3000 });
        r.Productions.Add(new Contracts.Model.Composing.ProductionDto { Id = Prod, TenantId = Tenant, ProjectId = Project, Name = "Getting started", Status = "draft", FootageAssetId = "asset://capture/22222222-2222-4222-8222-222222222222", BriefJson = Tests.Fakes.FakeDataReader.SomeBriefJson });
        return r;
    }

    [Test]
    public async Task What_something_still_uses_is_refused_by_name_and_the_rest_is_filled_in_for_the_component()
    {
        var reader = Reader(out var spare);

        Assert.That(await Services.CompositionEnricher.EnrichAsync("remove-asset", Ce("asset://image/11111111-1111-4111-8111-111111111111"), Tenant, reader),
            Does.Contain("LOGO").And.Contain("set-brand"), "the brand kit's logo is drawn by every card of every video");

        var footage = await Services.CompositionEnricher.EnrichAsync("remove-asset", Ce("asset://capture/22222222-2222-4222-8222-222222222222"), Tenant, reader);
        Assert.That(footage, Does.Contain("Getting started").And.Contain("choose-footage"),
            "the refusal names the video that holds it and what to do about it, not just 'in use'");

        // The one nothing points at: accepted, and the storage key and size are supplied here because the component
        // may not read the read model for itself.
        // Read it back off the REQUEST, not off a JsonObject the test kept: an enricher that fills a copy and forgets
        // to assign it back sends the component a payload with nothing in it, and the component quietly does nothing.
        var ce = Ce(spare);
        Assert.That(await Services.CompositionEnricher.EnrichAsync("remove-asset", ce, Tenant, reader), Is.Null);
        var data = (System.Text.Json.Nodes.JsonObject)System.Text.Json.Nodes.JsonNode.Parse(
            ce.Data is string str ? str : System.Text.Json.JsonSerializer.Serialize(ce.Data))!;
        Assert.That(data["StorageKey"]!.GetValue<string>(), Is.EqualTo("k/spare"));
        Assert.That(data["Bytes"]!.GetValue<long>(), Is.EqualTo(3000));
        Assert.That(data["Reason"]!.GetValue<string>(), Is.EqualTo("removed"));
    }

    [Test]
    public async Task An_archived_production_holds_nothing_and_an_already_purged_asset_says_so()
    {
        var reader = Reader(out _);
        reader.Productions[0].Status = "archived";
        Assert.That(await Services.CompositionEnricher.EnrichAsync("remove-asset", Ce("asset://capture/22222222-2222-4222-8222-222222222222"), Tenant, reader), Is.Null,
            "a closed video takes no more changes: its footage is free to go");

        reader.Assets.First(a => a.Id.Contains("33333333")).PurgedAt = DateTime.UtcNow;
        Assert.That(await Services.CompositionEnricher.EnrichAsync("remove-asset", Ce("asset://capture/33333333-3333-4333-8333-333333333333"), Tenant, reader),
            Does.Contain("already gone"));

        Assert.That(await Services.CompositionEnricher.EnrichAsync("remove-asset", Ce("asset://capture/44444444-4444-4444-8444-444444444444"), Tenant, reader),
            Does.Contain("No asset"));
    }

    [Test]
    public async Task What_was_made_from_the_asset_rides_on_the_purge_as_Derived_through_both_doors()
    {
        // A transcript of the spare capture (2026-09-16): remove-asset AND the janitor's purge-asset carry it, so the Composer purges the set.
        var reader = Reader(out var spare);
        const string ready = "asset://transcript/7a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d";
        reader.Assets.Add(new Contracts.Model.Composing.AssetDto { Id = ready, TenantId = Tenant, ProjectId = Project, Kind = "transcript", Status = "ready", SourceAssetId = spare, StorageKey = "k/t1", Bytes = 4321, CreatedAt = DateTime.UtcNow });
        reader.Assets.Add(new Contracts.Model.Composing.AssetDto { Id = "asset://transcript/8a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d", TenantId = Tenant, ProjectId = Project, Kind = "transcript", Status = "pending", SourceAssetId = spare, StorageKey = "k/t2", CreatedAt = DateTime.UtcNow });
        reader.Assets.Add(new Contracts.Model.Composing.AssetDto { Id = "asset://transcript/9a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d", TenantId = Tenant, ProjectId = Project, Kind = "transcript", Status = "ready", SourceAssetId = spare, StorageKey = "k/t3", Bytes = 1, PurgedAt = DateTime.UtcNow, CreatedAt = DateTime.UtcNow });
        reader.Assets.Add(new Contracts.Model.Composing.AssetDto { Id = "asset://transcript/aa1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d", TenantId = Tenant, ProjectId = Project, Kind = "transcript", Status = "ready", SourceAssetId = "asset://capture/22222222-2222-4222-8222-222222222222", StorageKey = "k/other", Bytes = 2, CreatedAt = DateTime.UtcNow });

        var remove = Ce(spare);
        Assert.That(await Services.CompositionEnricher.EnrichAsync("remove-asset", remove, Tenant, reader), Is.Null);
        var derived = Data(remove)["Derived"]!.AsArray();
        Assert.That(derived.Select(d => d!["AssetId"]!.GetValue<string>()), Is.EqualTo(new[] { ready }),
            "only a READY, unpurged transcript OF THIS asset has bytes to take; a pending one is the projector's backstop, a purged one is gone, another asset's stays");
        Assert.That((derived[0]!["StorageKey"]!.GetValue<string>(), derived[0]!["Bytes"]!.GetValue<long>()), Is.EqualTo(("k/t1", 4321L)));

        var purge = new CloudEventData.CloudEventRequest { Data = new System.Text.Json.Nodes.JsonObject { ["CorrelationId"] = Project, ["TenantId"] = Tenant, ["AssetId"] = spare, ["StorageKey"] = "k/spare", ["Bytes"] = 3000, ["Reason"] = "recording-unused" } };
        Assert.That(await Services.CompositionEnricher.EnrichAsync("purge-asset", purge, "platform-001", reader), Is.Null, "the janitor sends on the platform route: the tenant is the command's");
        Assert.That(Data(purge)["Derived"]!.AsArray().Single()!["AssetId"]!.GetValue<string>(), Is.EqualTo(ready));

        var none = Ce("asset://capture/22222222-2222-4222-8222-222222222222");
        reader.Productions[0].Status = "archived";
        Assert.That(await Services.CompositionEnricher.EnrichAsync("remove-asset", none, Tenant, reader), Is.Null);
        Assert.That(Data(none)["Derived"]!.AsArray(), Has.Count.EqualTo(1), "the footage's own transcript rides along");

        reader.FailTranscriptRead = true;
        Assert.That(await Services.CompositionEnricher.EnrichAsync("remove-asset", Ce(spare), Tenant, reader), Does.Contain("try again"),
            "a store that cannot say what was made from the asset is a refusal, never a purge that forgets the transcript");
    }

    private static System.Text.Json.Nodes.JsonObject Data(CloudEventData.CloudEventRequest ce) =>
        (System.Text.Json.Nodes.JsonObject)System.Text.Json.Nodes.JsonNode.Parse(ce.Data is string str ? str : System.Text.Json.JsonSerializer.Serialize(ce.Data))!;
}

/// <summary>
/// transcribe-asset at the edge (2026-09-16): the bill is per audio minute, so every refusal here is
/// money not spent — the wrong kind, a file not ready, one already transcribed, one too long, the day's cap — and what
/// passes carries the source the component may not read for itself.
/// </summary>
public class TranscribeAssetTests
{
    private const string Tenant = "t1";
    private const string Project = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f";
    private const string Capture = "asset://capture/22222222-2222-4222-8222-222222222222";
    private const string TranscriptId = "7a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d";

    private static CloudEventData.CloudEventRequest Ce(string assetId = Capture, string project = Project, string id = TranscriptId, string? language = "en") => new()
    {
        Data = new System.Text.Json.Nodes.JsonObject { ["CorrelationId"] = id, ["TenantId"] = Tenant, ["ProjectId"] = project, ["AssetId"] = assetId, ["Language"] = language }
    };

    private static Tests.Fakes.FakeDataReader Reader()
    {
        var r = new Tests.Fakes.FakeDataReader();
        r.Projects.Add(new Contracts.Model.Composing.ProjectDto { Id = Project, TenantId = Tenant, Status = "active" });
        r.Assets.Add(new Contracts.Model.Composing.AssetDto { Id = Capture, TenantId = Tenant, ProjectId = Project, Kind = "capture", Status = "ready", StorageKey = "k/footage", ContentType = "video/webm", Bytes = 2000, DurationSeconds = 734 });
        r.Assets.Add(new Contracts.Model.Composing.AssetDto { Id = "asset://image/11111111-1111-4111-8111-111111111111", TenantId = Tenant, ProjectId = Project, Kind = "image", Status = "ready", StorageKey = "k/logo", Bytes = 100 });
        r.Assets.Add(new Contracts.Model.Composing.AssetDto { Id = "asset://capture/33333333-3333-4333-8333-333333333333", TenantId = Tenant, ProjectId = Project, Kind = "capture", Status = "pending", StorageKey = "k/pending" });
        r.Assets.Add(new Contracts.Model.Composing.AssetDto { Id = "asset://render/44444444-4444-4444-8444-444444444444", TenantId = Tenant, ProjectId = Project, Kind = "render", Status = "ready", StorageKey = "k/long", Bytes = 9, DurationSeconds = 121 * 60 });
        // Measured silent when its bytes landed (2026-09-18): the Composer's prober found no audio stream.
        r.Assets.Add(new Contracts.Model.Composing.AssetDto { Id = "asset://capture/55555555-5555-4555-8555-555555555555", TenantId = Tenant, ProjectId = Project, Kind = "capture", Status = "ready", StorageKey = "k/silent", ContentType = "video/mp4", Bytes = 3687, DurationSeconds = 3, Width = 320, Height = 180, HasAudio = false });
        return r;
    }

    private static System.Text.Json.Nodes.JsonObject Data(CloudEventData.CloudEventRequest ce) =>
        (System.Text.Json.Nodes.JsonObject)System.Text.Json.Nodes.JsonNode.Parse(ce.Data is string str ? str : System.Text.Json.JsonSerializer.Serialize(ce.Data))!;

    [Test]
    public async Task A_ready_asset_with_sound_passes_with_its_source_and_the_accounts_key_stamped()
    {
        var reader = Reader();
        reader.FakeUserProfile = new UserProfile { Id = Tenant, ModelProviderKeys = new() { ["openai"] = new Contracts.Model.Accounting.ModelProviderKeyDto { Ciphertext = "c1phertext" } } };
        var ce = Ce(language: "EN");
        Assert.That(await Services.CompositionEnricher.EnrichAsync("transcribe-asset", ce, Tenant, reader, new AppSettings()), Is.Null);
        var data = Data(ce);
        Assert.That((data["Source"]!["StorageKey"]!.GetValue<string>(), data["Source"]!["ContentType"]!.GetValue<string>(), data["Source"]!["DurationSeconds"]!.GetValue<int>()), Is.EqualTo(("k/footage", "video/webm", 734)),
            "what the component may not read for itself, copied from the asset's document");
        Assert.That(data["Language"]!.GetValue<string>(), Is.EqualTo("en"), "lowercased");
        Assert.That(data["ModelProviderKeys"]!["openai"]!.GetValue<string>(), Is.EqualTo("c1phertext"), "the account's own key pays, as for the voice");
        Assert.That(data["Model"]!.GetValue<string>(), Is.EqualTo("whisper-1"), "the model the account runs transcripts on (2026-10-07, Synion.Docs#1)");

        var detect = Ce(language: null);
        Assert.That(await Services.CompositionEnricher.EnrichAsync("transcribe-asset", detect, Tenant, reader, new AppSettings()), Is.Null);
        Assert.That(Data(detect).ContainsKey("Language"), Is.False, "no language = the provider detects it");
    }

    /// <summary>
    /// A render whose words are already written beside it (2026-09-18) — a scripted cut's .srt, or a
    /// track the person attached — is transcribed by READING them: the source is the track, and none of the checks that
    /// keep a provider's bill sane apply, because there is no bill. "Already transcribed" still does.
    /// </summary>
    [Test]
    public async Task A_captioned_render_is_transcribed_from_its_track_free_past_every_check_that_guards_the_bill()
    {
        var reader = Reader();
        const string captioned = "asset://render/66666666-6666-4666-8666-666666666666";
        // Silent, over the ceiling, under a day already at its cap, no provider key on the account: none of it matters when nothing is heard.
        reader.Assets.Add(new Contracts.Model.Composing.AssetDto { Id = captioned, TenantId = Tenant, ProjectId = Project, Kind = "render", Source = "upload", Status = "ready", StorageKey = "k/adopted", ContentType = "video/mp4", Bytes = 9, DurationSeconds = 121 * 60, HasAudio = false, CaptionsBytes = 154 });
        for (var i = 0; i < 2; i++)
            reader.Assets.Add(new Contracts.Model.Composing.AssetDto { Id = $"asset://transcript/9a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4{i}", TenantId = Tenant, ProjectId = Project, Kind = "transcript", Status = "ready", SourceAssetId = "asset://audio/77777777-7777-4777-8777-777777777777", CreatedAt = DateTime.UtcNow.AddHours(-1) });
        var settings = new AppSettings { Transcribing = new TranscribingSettings { MaxMinutes = 120, MaxPerDay = 2 } };

        Assert.That(await Services.CompositionEnricher.EnrichAsync("transcribe-asset", Ce(), Tenant, reader, settings), Does.Contain("24 hours"), "the cap still holds for a render that would be HEARD");
        var ce = Ce(captioned);
        Assert.That(await Services.CompositionEnricher.EnrichAsync("transcribe-asset", ce, Tenant, reader, settings), Is.Null);
        var data = Data(ce);
        Assert.That((data["Source"]!["StorageKey"]!.GetValue<string>(), data["Source"]!["ContentType"]!.GetValue<string>()), Is.EqualTo(("k/adopted.srt", "application/x-subrip")), "the source is the track beside the render");
        Assert.That(data.ContainsKey("ModelProviderKeys"), Is.False, "no provider is called, so no key is stamped");
        Assert.That(data.ContainsKey("Model"), Is.False, "and no model");

        reader.Assets.Add(new Contracts.Model.Composing.AssetDto { Id = "asset://transcript/8a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c40", TenantId = Tenant, ProjectId = Project, Kind = "transcript", Status = "ready", SourceAssetId = captioned, CreatedAt = DateTime.UtcNow });
        Assert.That(await Services.CompositionEnricher.EnrichAsync("transcribe-asset", Ce(captioned, id: "7a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4e"), Tenant, reader, settings), Does.Contain("already has a transcript"), "once is once, heard or read");
    }

    [Test]
    public async Task Every_refusal_is_a_minute_not_paid_for()
    {
        var reader = Reader();
        var settings = new AppSettings { Transcribing = new TranscribingSettings { MaxMinutes = 120, MaxPerDay = 2 } };
        Task<string?> Run(CloudEventData.CloudEventRequest ce) => Services.CompositionEnricher.EnrichAsync("transcribe-asset", ce, Tenant, reader, settings);

        Assert.That(await Run(Ce(id: "not-a-uuid")), Does.Contain("CorrelationId must be a fresh UUID"));
        Assert.That(await Run(Ce(project: "not-a-uuid")), Does.Contain("ProjectId must be"));
        Assert.That(await Run(Ce("asset://image/11111111-1111-4111-8111-111111111111")), Does.Contain("nothing to hear"), "an image has no sound");
        Assert.That(await Run(Ce("asset://narration/11111111-1111-4111-8111-111111111111")), Does.Contain("narration.text"), "the studio's own words are already served");
        Assert.That(await Run(Ce(language: "not a tag!")), Does.Contain("Language must be"));
        Assert.That(await Run(Ce("asset://capture/99999999-9999-4999-8999-999999999999")), Does.Contain("No asset"));
        Assert.That(await Run(Ce(project: "aaaaaaaa-0000-4000-8000-000000000001")), Does.Contain("belongs to project"));
        Assert.That(await Run(Ce("asset://capture/33333333-3333-4333-8333-333333333333")), Does.Contain("is pending"), "not ready: no file to hear yet");
        Assert.That(await Run(Ce("asset://render/44444444-4444-4444-8444-444444444444")), Does.Contain("121 minutes").And.Contain("up to 120"), "the ceiling, from the length the read model knows");
        Assert.That(await Run(Ce("asset://capture/55555555-5555-4555-8555-555555555555")), Does.Contain("no audio stream"), "measured silent when it landed: refused here, free, before the Generator downloads it to find the same");

        reader.Assets[0].PurgedAt = DateTime.UtcNow;
        Assert.That(await Run(Ce()), Does.Contain("gone"));
        reader.Assets[0].PurgedAt = null;

        // Already transcribed: pending or ready and unpurged = refused by name; purged = a new one may be made.
        var existing = new Contracts.Model.Composing.AssetDto { Id = "asset://transcript/8a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d", TenantId = Tenant, ProjectId = Project, Kind = "transcript", Status = "pending", SourceAssetId = Capture, CreatedAt = DateTime.UtcNow.AddHours(-2) };
        reader.Assets.Add(existing);
        Assert.That(await Run(Ce()), Does.Contain("already has a transcript").And.Contain(existing.Id).And.Contain("never paid twice"));
        existing.Status = "ready";
        Assert.That(await Run(Ce()), Does.Contain("already has a transcript"));
        existing.PurgedAt = DateTime.UtcNow;
        Assert.That(await Run(Ce()), Is.Null, "a purged transcript is gone: the asset may be transcribed again");

        // The same transcript id twice.
        reader.Assets.Add(new Contracts.Model.Composing.AssetDto { Id = $"asset://transcript/{TranscriptId}", TenantId = Tenant, ProjectId = Project, Kind = "transcript", Status = "ready", SourceAssetId = "asset://render/44444444-4444-4444-8444-444444444444", CreatedAt = DateTime.UtcNow.AddHours(-3) });
        Assert.That(await Run(Ce()), Does.Contain($"A transcript '{TranscriptId}' already exists"));

        // The day's cap: two in the last 24 h (the purged one counts — its minutes were bought), a third is refused; an old one does not count.
        reader.Assets.Add(new Contracts.Model.Composing.AssetDto { Id = "asset://transcript/9a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d", TenantId = Tenant, ProjectId = Project, Kind = "transcript", Status = "ready", SourceAssetId = "asset://audio/55555555-5555-4555-8555-555555555555", CreatedAt = DateTime.UtcNow.AddDays(-3) });
        Assert.That(await Run(Ce(id: "0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d")), Does.Contain("2 transcripts in the last 24 hours"));

        reader.FailTranscriptRead = true;
        Assert.That(await Run(Ce(id: "0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d")), Does.Contain("try again"), "a store that cannot answer is a refusal, never a silent second bill");
    }

    [Test]
    public void The_wire_carries_the_transcripts_facts_and_its_parent_and_the_schema_documents_what_the_wire_sends()
    {
        var a = new Contracts.Model.Composing.AssetDto
        {
            Id = $"asset://transcript/{TranscriptId}", TenantId = Tenant, ProjectId = Project, Kind = "transcript", Source = "generator", Status = "ready", SourceAssetId = Capture,
            StorageKey = "k/t", ContentType = "application/json", Bytes = 4321, TranscriptJson = "{\"Language\":\"en\",\"DurationMs\":734000,\"Segments\":12,\"Characters\":980}", CreatedAt = DateTime.UtcNow
        };
        var wire = System.Text.Json.JsonSerializer.SerializeToElement(Services.Queries.ProjectQueries.ToWire(a, DateTime.UtcNow));
        Assert.That(wire.GetProperty("sourceAssetId").GetString(), Is.EqualTo(Capture));
        var t = wire.GetProperty("transcript");
        Assert.That((t.GetProperty("language").GetString(), t.GetProperty("durationMs").GetInt32(), t.GetProperty("segments").GetInt32(), t.GetProperty("characters").GetInt32()), Is.EqualTo(("en", 734000, 12, 980)));
        Assert.That(wire.TryGetProperty("text", out _), Is.False, "the words are the download, never the wire");

        // The schema documents what the wire sends, and nothing it does not (Synion.Docs#32): `retention` left the wire on 2026-09-12
        // ("One field: expiresAt") and stayed in the schema, which told agents to read it instead of expiresAt.
        var properties = System.Text.Json.JsonDocument.Parse(Services.Queries.ProjectQueries.AssetResponseSchema).RootElement.GetProperty("properties");
        Assert.That(properties.TryGetProperty("retention", out _), Is.False, "no field the wire never sends");
        Assert.That(properties.GetProperty("expiresAt").GetProperty("description").GetString(), Does.Contain("WHEN THIS FILE'S BYTES GO").And.Not.Contain("retention"));
        var documented = properties.EnumerateObject().Select(p => p.Name).ToHashSet();
        Assert.That(properties.EnumerateObject().Count(), Is.EqualTo(documented.Count), "each field documented once: a second copy of half the fields once kept the stale words last");
        Assert.That(wire.EnumerateObject().Select(p => p.Name).ToHashSet(), Is.EquivalentTo(documented), "the schema's fields are the wire's, both ways: none undocumented, none stale");

        // The kinds the wire PROMISES and the kinds list-assets ACCEPTS are one list: on 2026-09-16 the schema said
        // transcript while the parameter check refused it, and the lane script found out.
        var promised = System.Text.Json.JsonDocument.Parse(Services.Queries.ProjectQueries.AssetResponseSchema).RootElement.GetProperty("properties").GetProperty("kind").GetProperty("enum").EnumerateArray().Select(k => k.GetString()).ToArray();
        Assert.That(promised, Is.EquivalentTo(Contracts.Model.Composing.AssetKind.All));
        Assert.That(Services.AssetFileName.For("transcript", a.Id, a.ContentType), Does.EndWith(".json"), "a transcript downloads as a .json file");
    }

    /// <summary>
    /// A recording brought in WITH its own recorder's steps (2026-09-18): both doors take them in the words a
    /// Synion recording uses, on a capture only, in the order of the video — and the edge says so in words, because the aggregate
    /// raises nothing for a list it will not take.
    /// </summary>
    [Test]
    public async Task An_uploaded_recording_brings_its_own_steps_through_both_doors_on_a_capture_only_and_in_order()
    {
        var schemas = new RealSchemaProvider();
        static System.Text.Json.JsonElement Prop(string json, string name) => System.Text.Json.JsonDocument.Parse(json).RootElement.GetProperty("properties").GetProperty(name);
        static string[] Enum(System.Text.Json.JsonElement e) => e.GetProperty("enum").EnumerateArray().Select(v => v.GetString()!).ToArray();
        var walkthroughKinds = Enum(Prop(schemas.GetSchema("record-walkthrough", "1.0"), "Steps").GetProperty("items").GetProperty("properties").GetProperty("Kind"));
        foreach (var door in new[] { "request-upload", "import-asset" })
        {
            var steps = Prop(schemas.GetSchema(door, "1.0"), "Steps");
            Assert.That(steps.GetProperty("maxItems").GetInt32(), Is.EqualTo(60), $"{door}: as many as record-walkthrough takes");
            var item = steps.GetProperty("items");
            Assert.That(Enum(item.GetProperty("properties").GetProperty("Kind")), Is.EquivalentTo(walkthroughKinds), $"{door}: the words of a Sudio recording, no others");
            Assert.That(item.GetProperty("required").EnumerateArray().Select(v => v.GetString()), Is.EquivalentTo(new[] { "Kind", "AtMs" }), $"{door}: a step is a kind at a moment");
            Assert.That(item.GetProperty("properties").TryGetProperty("FrameAssetId", out _), Is.False, $"{door}: no frames — Sudio keeps none for an upload");
        }

        var reader = new Tests.Fakes.FakeDataReader();
        const string pid = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f";
        reader.Projects.Add(new Contracts.Model.Composing.ProjectDto { Id = pid, TenantId = "t1", Name = "Acme", Status = "active" });
        static CloudEventData.CloudEventRequest Ce(string kind, params object[] steps) => new()
        {
            Data = new System.Text.Json.Nodes.JsonObject
            {
                ["CorrelationId"] = pid, ["TenantId"] = "t1", ["AssetId"] = $"asset://{kind}/c1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5f", ["Kind"] = kind, ["ContentType"] = "video/mp4", ["Bytes"] = 4096,
                ["Steps"] = new System.Text.Json.Nodes.JsonArray(steps.Select(s => System.Text.Json.JsonSerializer.SerializeToNode(s)).ToArray())
            }
        };
        var export = new { Kind = "click", AtMs = 3200, Text = "Export" };
        Assert.That(await Services.CompositionEnricher.EnrichAsync("request-upload", Ce("clip", export), "t1", reader), Does.Contain("Kind capture only"), "a clip has no steps");
        Assert.That(await Services.CompositionEnricher.EnrichAsync("request-upload", Ce("capture", export, new { Kind = "click", AtMs = 1000, Text = "Save" }), "t1", reader), Does.Contain("order of the video"));
        Assert.That(await Services.CompositionEnricher.EnrichAsync("request-upload", Ce("capture", new { Kind = "click", Text = "no moment" }), "t1", reader), Does.Contain("AtMs"));
        Assert.That(await Services.CompositionEnricher.EnrichAsync("request-upload", Ce("capture", new { Kind = "click", AtMs = "soon", Text = "Save" }), "t1", reader), Does.Contain("whole number"), "read by its kind: a 500 is not a reason");
        Assert.That(await Services.CompositionEnricher.EnrichAsync("import-asset", Ce("capture", export, new { Kind = "click", AtMs = 3200, Text = "Save" }), "t1", reader), Is.Null, "the same moment twice is in order; import-asset is the other door");
        Assert.That(await Services.CompositionEnricher.EnrichAsync("request-upload", Ce("clip"), "t1", reader), Is.Null, "no steps: nothing to say, as before");
    }

    /// <summary>
    /// A clip of the person's own (2026-09-18) goes through the same three doors footage does, and the
    /// three schemas must agree: a kind request-upload declares, complete-upload's pattern must admit, or the upload can
    /// never finish; import-asset is the one-step way in. The Composer's own list is the authority — these are its mirror.
    /// </summary>
    [Test]
    public void A_clip_is_declared_completed_and_imported_by_schemas_that_agree()
    {
        var schemas = new RealSchemaProvider();
        static System.Text.Json.JsonElement Prop(string json, string name) => System.Text.Json.JsonDocument.Parse(json).RootElement.GetProperty("properties").GetProperty(name);
        static string[] Enum(System.Text.Json.JsonElement e) => e.GetProperty("enum").EnumerateArray().Select(v => v.GetString()!).ToArray();

        var request = schemas.GetSchema("request-upload", "1.0");
        Assert.That(Enum(Prop(request, "Kind")), Is.EquivalentTo(new[] { "capture", "image", "audio", "clip", "file" }));
        var clip = "asset://clip/8d3e2f1b-4c5d-4e6f-9a0b-1c2d3e4f5a6b";
        Assert.That(System.Text.RegularExpressions.Regex.IsMatch(clip, Prop(request, "AssetId").GetProperty("pattern").GetString()!), "request-upload declares one");
        Assert.That(System.Text.RegularExpressions.Regex.IsMatch(clip, Prop(schemas.GetSchema("complete-upload", "1.0"), "AssetId").GetProperty("pattern").GetString()!), "complete-upload finishes one");
        var import = schemas.GetSchema("import-asset", "1.0");
        Assert.That(Enum(Prop(import, "Kind")), Does.Contain("clip"));
        Assert.That(System.Text.RegularExpressions.Regex.IsMatch(clip, Prop(import, "AssetId").GetProperty("pattern").GetString()!), "import-asset fetches one");
        Assert.That(System.Text.RegularExpressions.Regex.IsMatch("asset://render/8d3e2f1b-4c5d-4e6f-9a0b-1c2d3e4f5a6b", Prop(request, "AssetId").GetProperty("pattern").GetString()!), Is.False, "a render still comes only through adopt-render");

        // A subtitle track (attach-captions, 2026-09-18) likewise: declared by its own command, finished by complete-upload, never request-upload.
        var captions = "asset://captions/8d3e2f1b-4c5d-4e6f-9a0b-1c2d3e4f5a6b";
        Assert.That(System.Text.RegularExpressions.Regex.IsMatch(captions, Prop(request, "AssetId").GetProperty("pattern").GetString()!), Is.False);
        Assert.That(System.Text.RegularExpressions.Regex.IsMatch(captions, Prop(schemas.GetSchema("attach-captions", "1.0"), "AssetId").GetProperty("pattern").GetString()!));
        Assert.That(System.Text.RegularExpressions.Regex.IsMatch(captions, Prop(schemas.GetSchema("complete-upload", "1.0"), "AssetId").GetProperty("pattern").GetString()!), "complete-upload finishes one");
        Assert.That(Contracts.Model.Composing.AssetKind.All, Does.Contain("captions"), "list-assets kind=captions and the wire's enum know it");

        // A scene's source (2026-09-18, #4b): the edge writes the resolved SourceAssetId into the scene's CaptureId BEFORE the
        // schema runs, so the scene's CaptureId pattern must admit what SourceAssetId admits — a clip or a render, not only a
        // recording — or a valid submit-script is refused after enrichment (found by the lane).
        var scene = Prop(schemas.GetSchema("submit-script", "1.0"), "Scenes").GetProperty("items").GetProperty("properties");
        foreach (var field in new[] { "SourceAssetId", "CaptureId" })
        {
            var pattern = scene.GetProperty(field).GetProperty("pattern").GetString()!;
            Assert.That(System.Text.RegularExpressions.Regex.IsMatch(clip, pattern), $"{field} admits a clip");
            Assert.That(System.Text.RegularExpressions.Regex.IsMatch("asset://render/8d3e2f1b-4c5d-4e6f-9a0b-1c2d3e4f5a6b", pattern), $"{field} admits a render");
            Assert.That(System.Text.RegularExpressions.Regex.IsMatch("asset://image/8d3e2f1b-4c5d-4e6f-9a0b-1c2d3e4f5a6b", pattern), $"{field} admits a picture, held for its scene (Sudio.Docs#120)");
            Assert.That(System.Text.RegularExpressions.Regex.IsMatch("asset://audio/8d3e2f1b-4c5d-4e6f-9a0b-1c2d3e4f5a6b", pattern), Is.False, $"{field} refuses a sound: a scene shows something");
        }
    }
}

public class BestEnvelopeNormalizerTests
{
    private static CloudEventRequest Envelope(string dataschema, string source) => new()
    {
        Id = Guid.NewGuid().ToString(),
        Type = "StartProject",
        Source = new Uri(source, UriKind.RelativeOrAbsolute),
        DataContentType = "application/json",
        DataSchema = new Uri(dataschema, UriKind.RelativeOrAbsolute),
        Data = "{}"
    };

    [Test]
    public void Absolute_catalogue_uri_and_caller_source_are_rewritten_to_the_internal_dialect()
    {
        var n = new BestEnvelopeNormalizer(new RealSchemaProvider(), NullLogger<BestEnvelopeNormalizer>.Instance);
        var ce = Envelope("https://synion.io/api/best/tenants/t/commands/start-project/1.0", "urn:agent:claude");

        var result = n.Normalize(ce);

        Assert.That(result.SchemaName, Is.EqualTo("start-project"));
        Assert.That(ce.DataSchema!.ToString(), Is.EqualTo("start-project/1.0"));
        Assert.That(ce.Source!.ToString(), Is.EqualTo("composer"));
    }

    [Test]
    public void A_missing_envelope_time_is_stamped_with_server_time()
    {
        var n = new BestEnvelopeNormalizer(new RealSchemaProvider(), NullLogger<BestEnvelopeNormalizer>.Instance);
        var ce = Envelope("start-project/1.0", "composer");
        Assert.That(ce.Time, Is.EqualTo(default(DateTime)));
        var before = DateTime.UtcNow;

        n.Normalize(ce);

        Assert.That(ce.Time, Is.InRange(before, DateTime.UtcNow));
    }

    [Test]
    public void A_tenant_command_keeps_the_caller_time_it_carries()
    {
        var n = new BestEnvelopeNormalizer(new RealSchemaProvider(), NullLogger<BestEnvelopeNormalizer>.Instance);
        var ce = Envelope("start-project/1.0", "composer");
        ce.Time = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);

        n.Normalize(ce);

        Assert.That(ce.Time, Is.EqualTo(new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc)));
    }

    [Test]
    public void A_public_command_never_keeps_the_caller_time()
    {
        // The registration TTL is measured from `time`; an anonymous agent must not be able to stamp itself a window in 2099.
        var n = new BestEnvelopeNormalizer(new RealSchemaProvider(), NullLogger<BestEnvelopeNormalizer>.Instance);
        var ce = Envelope("request-registration/1.0", "accounting");
        ce.Time = DateTime.UtcNow.AddYears(50);
        var before = DateTime.UtcNow;

        n.Normalize(ce);

        Assert.That(ce.Time, Is.InRange(before, DateTime.UtcNow));
    }

    [Test]
    public void Unknown_schema_passes_through_untouched()
    {
        var n = new BestEnvelopeNormalizer(new RealSchemaProvider(), NullLogger<BestEnvelopeNormalizer>.Instance);
        var ce = Envelope("mystery/1.0", "somewhere");
        n.Normalize(ce);
        Assert.That(ce.Source!.ToString(), Is.EqualTo("somewhere"));
    }
}

[TestFixture]
public class BestAccessTokenTests
{
    [Test]
    public void Round_trip_and_tamper_and_expiry()
    {
        var now = DateTimeOffset.UtcNow;
        var token = BestAccessToken.Issue("tenant-a", TimeSpan.FromMinutes(10), "secret", now);

        Assert.That(BestAccessToken.TryValidate(token, "secret", now, out var t), Is.True);
        Assert.That(t, Is.EqualTo("tenant-a"));
        Assert.That(BestAccessToken.TryValidate(token, "other", now, out _), Is.False, "wrong secret");
        Assert.That(BestAccessToken.TryValidate(token, "secret", now.AddMinutes(11), out _), Is.False, "expired");
        // The signature's FIRST character, changed: all six of its bits count. The last ones may carry only padding bits, so a change
        // there can decode to the same bytes (CI 2026-10-15 drew such a token: "zz" over its last two characters still validated).
        var at = token.LastIndexOf('.') + 1;
        var tampered = token[..at] + (token[at] == 'A' ? 'B' : 'A') + token[(at + 1)..];
        Assert.That(BestAccessToken.TryValidate(tampered, "secret", now, out _), Is.False, "tampered signature");
        Assert.That(BestAccessToken.TryValidate("bearer-of-another-kind", "secret", now, out _), Is.False);
    }
}

[TestFixture]
public class CloudEventTenantTests
{
    [Test] public void From_json_object() => Assert.That(CloudEventTenant.Extract(new JsonObject { ["TenantId"] = "a" }), Is.EqualTo("a"));
    [Test] public void From_json_string() => Assert.That(CloudEventTenant.Extract("{\"TenantId\":\"a\"}"), Is.EqualTo("a"));
    [Test] public void Falls_back_to_user_id() => Assert.That(CloudEventTenant.Extract(new JsonObject { ["UserId"] = "b" }), Is.EqualTo("b"));
    [Test] public void Prefers_tenant_id() => Assert.That(CloudEventTenant.Extract(new JsonObject { ["TenantId"] = "a", ["UserId"] = "b" }), Is.EqualTo("a"));
    [Test] public void Null_when_absent() => Assert.That(CloudEventTenant.Extract(new JsonObject { ["CorrelationId"] = "x" }), Is.Null);
    [Test] public void Null_for_garbage() => Assert.That(CloudEventTenant.Extract("not json"), Is.Null);
    [Test] public void Ignores_blank_tenant_id() => Assert.That(CloudEventTenant.Extract(new JsonObject { ["TenantId"] = "", ["UserId"] = "b" }), Is.EqualTo("b"));
}

[TestFixture]
public class TenantAuthorizationFilterTests
{
    private static AuthorizationFilterContext Build(ClaimsPrincipal user, string? routeTenantId, bool allowAnonymous = false)
    {
        var http = new DefaultHttpContext { User = user };
        var routeData = new RouteData();
        if (routeTenantId is not null) routeData.Values["tenantId"] = routeTenantId;
        var metadata = new List<object>();
        if (allowAnonymous) metadata.Add(new AllowAnonymousAttribute());
        return new AuthorizationFilterContext(new ActionContext(http, routeData, new ActionDescriptor { EndpointMetadata = metadata }), new List<IFilterMetadata>());
    }

    private static ClaimsPrincipal ApiKey(string tenant) => new(new ClaimsIdentity([new Claim("AuthType", "ApiKey"), new Claim("TenantId", tenant)], "ApiKey"));
    private static ClaimsPrincipal Platform() => new(new ClaimsIdentity([new Claim("AuthType", "PlatformApiKey")], "PlatformApiKey"));

    private static async Task<IActionResult?> Run(AuthorizationFilterContext ctx, Tests.Fakes.FakeDataReader? reader = null)
    {
        await new TenantAuthorizationFilter(new AppSettings(), reader ?? new Tests.Fakes.FakeDataReader()).OnAuthorizationAsync(ctx);
        return ctx.Result;
    }

    private static ClaimsPrincipal Session(string person) => new(new ClaimsIdentity([new Claim("AuthType", "Session"), new Claim("TenantId", person)], "Session"));
    private static ClaimsPrincipal Token(string tenant) => new(new ClaimsIdentity([new Claim("AuthType", "BestToken"), new Claim("TenantId", tenant)], "BestToken"));
    private static Tests.Fakes.FakeDataReader Workspace(string workspace, string person, string role) =>
        new() { Members = [new Contracts.Model.Accounting.MemberDto { DocType = "Member", WorkspaceId = workspace, MemberId = person, Role = role }] };

    [Test]
    public async Task A_member_s_session_opens_the_workspace_with_their_role_and_stays_their_own_identity()
    {
        var ctx = Build(Session("maria"), "ws1");
        Assert.That(await Run(ctx, Workspace("ws1", "maria", "member")), Is.Null);
        var user = ctx.HttpContext.User;
        Assert.That(Services.WorkspaceAccess.Standing(user, "ws1"), Is.EqualTo("member"));
        Assert.That(Services.WorkspaceAccess.PersonOf(user), Is.EqualTo("maria"), "the identity is still the person's");
        Assert.That(Services.WorkspaceAccess.Standing(user, "ws2"), Is.Null, "granted for that workspace only");
    }

    [Test] public async Task A_stranger_s_session_on_a_workspace_is_forbidden() =>
        Assert.That(await Run(Build(Session("luca"), "ws1"), Workspace("ws1", "maria", "member")), Is.InstanceOf<ForbidResult>());

    [Test] public async Task A_read_only_token_never_opens_a_workspace_even_for_a_member() =>
        Assert.That(await Run(Build(Token("maria"), "ws1"), Workspace("ws1", "maria", "owner")), Is.InstanceOf<ForbidResult>());

    [Test] public async Task The_platform_tenant_is_nobody_s_workspace() =>
        Assert.That(await Run(Build(Session("maria"), "platform-001"), Workspace("platform-001", "maria", "owner")), Is.InstanceOf<ForbidResult>());

    [Test]
    public async Task A_member_store_that_cannot_answer_is_a_503_never_a_way_in()
    {
        var reader = Workspace("ws1", "maria", "member");
        reader.FailMemberRead = true;
        Assert.That(await Run(Build(Session("maria"), "ws1"), reader), Is.InstanceOf<ObjectResult>().With.Property("StatusCode").EqualTo(503));
    }

    [Test] public async Task Own_tenant_allowed() => Assert.That(await Run(Build(ApiKey("a"), "a")), Is.Null);
    [Test] public async Task Other_tenant_forbidden() => Assert.That(await Run(Build(ApiKey("a"), "b")), Is.InstanceOf<ForbidResult>());
    [Test] public async Task Case_differs_forbidden() => Assert.That(await Run(Build(ApiKey("A"), "a")), Is.InstanceOf<ForbidResult>());
    [Test] public async Task Platform_bypasses() => Assert.That(await Run(Build(Platform(), "anyone")), Is.Null);
    [Test] public async Task Anonymous_endpoint_skipped() => Assert.That(await Run(Build(ApiKey("a"), "b", allowAnonymous: true)), Is.Null);
    [Test] public async Task Unauthenticated_passes_to_auth_pipeline() => Assert.That(await Run(Build(new ClaimsPrincipal(new ClaimsIdentity()), "a")), Is.Null);

    // ── a look of the platform's own (design-look, 2026-09-12) ───────────────

    [Test]
    public async Task Design_look_takes_the_platforms_colour_refuses_a_second_look_under_the_same_id_and_reshapes_only_a_ready_look_of_the_project()
    {
        var reader = new Tests.Fakes.FakeDataReader();
        const string tenant = "t1"; const string pid = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f";
        const string lookId = "b7c1d2e3-4f50-4a6b-8c9d-0e1f2a3b4c5d"; const string source = "aaaaaaaa-1111-4222-8333-444444444444";
        CloudEventData.CloudEventRequest Ce(string? basedOn = null, string? accent = null, string id = lookId)
        {
            var d = new System.Text.Json.Nodes.JsonObject { ["CorrelationId"] = id, ["TenantId"] = tenant, ["ProjectId"] = pid, ["Name"] = "paper", ["Brief"] = "Cream paper, a thin rule, quiet." };
            if (basedOn is not null) d["BasedOn"] = basedOn;
            if (accent is not null) d["Accent"] = accent;
            return new() { Data = d };
        }
        System.Text.Json.Nodes.JsonObject Data(CloudEventData.CloudEventRequest ce) => (System.Text.Json.Nodes.JsonObject)ce.Data!;

        Assert.That(await Services.CompositionEnricher.EnrichAsync("design-look", Ce(), tenant, reader), Does.StartWith("No project"), "a look belongs to a platform");
        var project = new Contracts.Model.Composing.ProjectDto { Id = pid, TenantId = tenant, Status = "active", Name = "Acme Cloud", Accent = "#2563eb" };
        reader.Projects.Add(project);

        var kit = Ce();
        Assert.That(await Services.CompositionEnricher.EnrichAsync("design-look", kit, tenant, reader), Is.Null);
        Assert.That(Data(kit)["Accent"]!.GetValue<string>(), Is.EqualTo("#2563eb"), "the brand kit stands in, so the look comes out in the product's colour");
        var own = Ce(accent: "#ff8800");
        Assert.That(await Services.CompositionEnricher.EnrichAsync("design-look", own, tenant, reader), Is.Null);
        Assert.That(Data(own)["Accent"]!.GetValue<string>(), Is.EqualTo("#ff8800"), "what the agent gives wins");

        // Reshaping: only a READY look of the same project can be reshaped.
        Assert.That(await Services.CompositionEnricher.EnrichAsync("design-look", Ce(basedOn: source), tenant, reader), Does.Contain("not a look of this tenant"));
        var earlier = new Contracts.Model.Composing.LookDto { Id = source, TenantId = tenant, ProjectId = "bbbbbbbb-0000-4000-8000-000000000009", Status = "ready" };
        reader.Looks.Add(earlier);
        Assert.That(await Services.CompositionEnricher.EnrichAsync("design-look", Ce(basedOn: source), tenant, reader), Does.Contain("its own project"));
        earlier.ProjectId = pid; earlier.Status = "pending";
        Assert.That(await Services.CompositionEnricher.EnrichAsync("design-look", Ce(basedOn: source), tenant, reader), Does.Contain("nothing to reshape"));
        earlier.Status = "ready";
        Assert.That(await Services.CompositionEnricher.EnrichAsync("design-look", Ce(basedOn: source), tenant, reader), Is.Null);

        // A look id is minted once: a second design-look on it is refused with the door to take.
        reader.Looks.Add(new Contracts.Model.Composing.LookDto { Id = lookId, TenantId = tenant, ProjectId = pid, Status = "ready" });
        Assert.That(await Services.CompositionEnricher.EnrichAsync("design-look", Ce(), tenant, reader), Does.Contain("already exists").And.Contain("BasedOn"));

        project.Status = "archived";
        Assert.That(await Services.CompositionEnricher.EnrichAsync("design-look", Ce(id: "cccccccc-1111-4222-8333-444444444444"), tenant, reader), Does.Contain("archived"));
    }

    [Test]
    public async Task Design_card_in_a_look_of_the_platforms_own_is_refused_unless_that_look_is_ready_and_this_projects()
    {
        var reader = new Tests.Fakes.FakeDataReader();
        const string tenant = "t1"; const string pid = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f"; const string lookId = "b7c1d2e3-4f50-4a6b-8c9d-0e1f2a3b4c5d";
        CloudEventData.CloudEventRequest Ce(string look) => new() { Data = new System.Text.Json.Nodes.JsonObject { ["CorrelationId"] = "8d3e2f1b-4c5d-4e6f-9a0b-1c2d3e4f5a6b", ["TenantId"] = tenant, ["ProjectId"] = pid, ["Title"] = "x", ["Look"] = look } };
        reader.Projects.Add(new Contracts.Model.Composing.ProjectDto { Id = pid, TenantId = tenant, Status = "active", Name = "Acme Cloud" });

        Assert.That(await Services.CompositionEnricher.EnrichAsync("design-card", Ce("broadside"), tenant, reader), Is.Null, "a studio look is a name and needs no lookup");
        Assert.That(await Services.CompositionEnricher.EnrichAsync("design-card", Ce(lookId), tenant, reader), Does.Contain("No look").And.Contain("design-look"));

        var look = new Contracts.Model.Composing.LookDto { Id = lookId, TenantId = tenant, ProjectId = "bbbbbbbb-0000-4000-8000-000000000009", Status = "ready" };
        reader.Looks.Add(look);
        Assert.That(await Services.CompositionEnricher.EnrichAsync("design-card", Ce(lookId), tenant, reader), Does.Contain("design system of one platform"));
        look.ProjectId = pid; look.Status = "pending";
        Assert.That(await Services.CompositionEnricher.EnrichAsync("design-card", Ce(lookId), tenant, reader), Does.Contain("still being written").And.Contain("get-look"));
        look.Status = "failed"; look.LastError = "COMPOSITION_REFUSED: the engine rendered it and found 1 contrast error(s).";
        Assert.That(await Services.CompositionEnricher.EnrichAsync("design-card", Ce(lookId), tenant, reader), Does.Contain("contrast error"), "the reason the look failed is what the agent has to answer");
        look.Status = "ready"; look.LastError = null;
        var ok = Ce(lookId.ToUpperInvariant());
        Assert.That(await Services.CompositionEnricher.EnrichAsync("design-card", ok, tenant, reader), Is.Null);
        Assert.That(((System.Text.Json.Nodes.JsonObject)ok.Data!)["Look"]!.GetValue<string>(), Is.EqualTo(lookId), "the look id reaches the component normalised");
    }
}
