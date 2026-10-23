using System.Text.Json;
using System.Text.Json.Nodes;
using CloudEventData;
using Contracts.Model;
using Contracts.Model.Accounting;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Services;
using Services.Assistant;
using Tests.Fakes;

namespace Tests;

/// <summary>
/// Choosing a model per feature (2026-10-06, Synion.Docs#1; the owner's rules of 2026-10-01): a feature's "model" setting, through
/// the same set/clear-feature-setting as its limits. Without the account's own key for the provider, a feature runs its first model
/// on the platform's key and nothing else can be chosen; with a usable own key, any of its models, billed to that key. The edge
/// stamps the effective model on the commands of writing and look design; the director resolves it every turn.
/// </summary>
[TestFixture]
public class ModelChoiceTests
{
    private const string Tenant = "6f2a1c4e-1111-4bbb-9ccc-000000000001";
    private const string EncryptionKey = "c3luaW9uLWRldi1lbmNyeXB0aW9uLWtleS0zMmJ5dGU=";

    private static ModelProviderKeyDto Key(string? failure = null) => new()
    {
        Ciphertext = Encrypt("sk-account-own"), Hint = "lEwA", SetAt = new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc),
        LastOkAt = failure is null ? new DateTime(2026, 10, 5, 0, 0, 0, DateTimeKind.Utc) : null,
        LastFailure = failure, LastFailureAt = failure is null ? null : new DateTime(2026, 10, 5, 0, 0, 0, DateTimeKind.Utc)
    };

    private static UserProfile Account(ModelProviderKeyDto? openai = null, string? featureSettingsJson = null)
    {
        var p = new UserProfile { Id = Tenant, LicenseName = "Beta", Email = "a@example.com", FeatureSettingsJson = featureSettingsJson };
        if (openai is not null) p.ModelProviderKeys = new() { ["openai"] = openai };
        return p;
    }

    private static CloudEventRequest Setting(string schema, string feature, string name, string? value = null)
    {
        var data = new JsonObject { ["TenantId"] = Tenant, ["Feature"] = feature, ["Name"] = name };
        if (value is not null) data["Value"] = value;
        return new CloudEventRequest
        {
            Id = Guid.NewGuid().ToString(), Type = schema == "set-feature-setting" ? "SetFeatureSetting" : "ClearFeatureSetting", Source = new Uri("accounting", UriKind.Relative),
            DataContentType = "application/json", DataSchema = new Uri($"{schema}/1.0", UriKind.Relative), Data = data
        };
    }

    private static JsonObject Data(CloudEventRequest ce) => (JsonObject)JsonNode.Parse(ce.Data is string s ? s : JsonSerializer.Serialize(ce.Data))!;

    private static string Encrypt(string text)
    {
        // The components' cipher, the account's format: base64 of nonce|tag|ciphertext under AES-256-GCM.
        var key = Convert.FromBase64String(EncryptionKey);
        var plain = System.Text.Encoding.UTF8.GetBytes(text);
        var nonce = new byte[12]; System.Security.Cryptography.RandomNumberGenerator.Fill(nonce);
        var cipher = new byte[plain.Length]; var tag = new byte[16];
        using var aes = new System.Security.Cryptography.AesGcm(key, 16);
        aes.Encrypt(nonce, plain, cipher, tag);
        return Convert.ToBase64String([.. nonce, .. tag, .. cipher]);
    }

    // 2026-10-21 (Sudio.Docs#135): on Chat Completions gpt-5.6-luna refused function tools with a reasoning effort, and every director turn
    // on sudio.io answered 400. The director's client, the platform's and an account's own alike, is on the Responses API.
    [Test]
    public void The_directors_client_is_on_the_responses_api()
    {
#pragma warning disable OPENAI001
        var client = Api.Program.DirectorClient("sk-test", "gpt-5.6-luna");
        Assert.That(client.GetService(typeof(OpenAI.Responses.ResponsesClient)), Is.Not.Null, "the Responses API, never Chat Completions");
        Assert.That(client.GetService(typeof(OpenAI.Chat.ChatClient)), Is.Null);
#pragma warning restore OPENAI001
        Assert.That(client.GetService<ChatClientMetadata>()?.DefaultModelId, Is.EqualTo("gpt-5.6-luna"));
    }

    // sudio-review, 2026-10-21: the Responses API keeps a response at OpenAI unless told not to, and a turn carries the account's page, its
    // reads and the person's words. Every request the director sends says store false, streamed or not, whatever options the turn passes.
    [Test]
    public async Task The_directors_requests_are_never_stored_at_openai()
    {
        var seen = new Requests();
#pragma warning disable OPENAI001
        var client = Api.Program.DirectorClient("sk-test", "gpt-5.6-luna", new OpenAI.Responses.ResponsesClientOptions
        {
            Transport = new System.ClientModel.Primitives.HttpClientPipelineTransport(new HttpClient(seen)),
            RetryPolicy = new System.ClientModel.Primitives.ClientRetryPolicy(0)
        });
#pragma warning restore OPENAI001
        var options = new ChatOptions { Instructions = "Direct.", Tools = AssistantTools.All, Reasoning = new ReasoningOptions { Effort = ReasoningEffort.Low } };
        Assert.CatchAsync(async () => { await foreach (var _ in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "Rename it")], options)) { } });
        Assert.CatchAsync(() => client.GetResponseAsync([new ChatMessage(ChatRole.User, "Rename it")]));
        Assert.That(seen.Bodies.Select(b => JsonNode.Parse(b)!["store"]?.GetValue<bool>()), Is.EqualTo(new bool?[] { false, false }), "streamed and not");
        Assert.That(JsonNode.Parse(seen.Bodies[0])!["tools"]!.AsArray(), Is.Not.Empty, "the turn's own options still go out");
        Assert.That(options.RawRepresentationFactory, Is.Null, "the turn's options are not changed");
    }

    /// <summary>Keeps what the client sends and answers 400, so no call reaches OpenAI.</summary>
    private sealed class Requests : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(ct));
            return new HttpResponseMessage(System.Net.HttpStatusCode.BadRequest) { Content = new StringContent("""{"error":{"message":"test","type":"invalid_request_error"}}""", System.Text.Encoding.UTF8, "application/json") };
        }
    }

    // The owner, 2026-10-21: the director's stronger models are for an account with its own key. Without one, or with one that needs
    // attention, the edge refuses them, the profile shows them unavailable (the Integrations menu greys them out), and the turn runs the
    // platform's model whatever was stored.
    [Test]
    public async Task The_directors_stronger_models_are_offered_only_on_the_accounts_own_usable_key()
    {
        var director = FeatureCatalogue.Find(null, FeatureModels.Director)!;
        Assert.That(director.Ranked.Select(m => m.Id), Is.EqualTo(new[] { "gpt-5.6-luna", "gpt-5.4-mini", "gpt-5.6-terra" }), "the platform's first, the cheapest");
        var stronger = director.Ranked.Skip(1).Select(m => m.Id).ToArray();
        Assert.That(director.Ranked.Skip(1).Any(m => m.RunsOnPlatform), Is.False, "none of them runs on the platform's key");

        async Task<string?> Set(UserProfile account, string value) =>
            await CompositionEnricher.EnrichAsync("set-feature-setting", Setting("set-feature-setting", "director", "Model", value), Tenant, new FakeDataReader { FakeUserProfile = account }, new AppSettings());
        Dictionary<string, bool> Offered(UserProfile account) =>
            JsonSerializer.SerializeToElement(FeatureModels.ToWire(account, null)).EnumerateArray().Single(f => f.GetProperty("id").GetString() == FeatureModels.Director)
                .GetProperty("models").EnumerateArray().ToDictionary(m => m.GetProperty("id").GetString()!, m => m.GetProperty("available").GetBoolean());

        foreach (var (account, why) in new[] { (Account(), "no key of its own"), (Account(Key("PROVIDER_KEY_INVALID")), "a key that needs attention") })
        {
            foreach (var model in stronger)
                Assert.That(await Set(account, model), Does.StartWith("MODEL_NEEDS_OWN_KEY"), $"{model}, {why}: refused on BEST and on the person's door");
            Assert.That(await Set(account, "gpt-5.6-luna"), Is.Null, $"{why}: the platform's model can always be named");
            Assert.That(Offered(account), Is.EqualTo(new Dictionary<string, bool> { ["gpt-5.6-luna"] = true, ["gpt-5.4-mini"] = false, ["gpt-5.6-terra"] = false }), $"{why}: the menu greys them out");
        }
        foreach (var model in stronger)
            Assert.That(await Set(Account(Key()), model), Is.Null, $"{model} on the account's own usable key");
        Assert.That(Offered(Account(Key())).Values, Is.All.True);
        Assert.That(FeatureModels.Effective(director, Account(null, "{\"director\":{\"model\":\"gpt-5.6-terra\"}}")), Is.EqualTo(("gpt-5.6-luna", "platform")), "a choice stored before the key went runs the platform's model");
    }

    [Test]
    public async Task A_choice_is_one_of_the_features_models_and_any_but_the_first_needs_the_accounts_own_usable_key()
    {
        async Task<(string? Refusal, JsonObject Data)> Set(UserProfile account, string feature, string value)
        {
            var ce = Setting("set-feature-setting", feature, "Model", value);
            var refusal = await CompositionEnricher.EnrichAsync("set-feature-setting", ce, Tenant, new FakeDataReader { FakeUserProfile = account }, new AppSettings());
            return (refusal, Data(ce));
        }

        var (ok, data) = await Set(Account(Key()), "WRITING", " GPT-5 ");
        Assert.That(ok, Is.Null);
        Assert.That((data["Feature"]!.GetValue<string>(), data["Name"]!.GetValue<string>(), data["Value"]!.GetValue<string>()), Is.EqualTo(("writing", "model", "gpt-5")), "in the document's spelling");

        Assert.That((await Set(Account(Key()), "writing", "gpt-9")).Refusal, Does.Contain("gpt-4o-mini, gpt-5-mini, gpt-5").And.Contain("the first is the platform's"), "off the list: the list");
        Assert.That((await Set(Account(Key()), "voice", "gpt-4o-mini-tts")).Refusal, Does.Contain("Feature 'voice' is not one the account has settings for"), "one model: nothing to choose");

        var noKey = (await Set(Account(), "director", "gpt-5.6-terra")).Refusal;
        Assert.That(noKey, Does.StartWith("MODEL_NEEDS_OWN_KEY").And.Contain("own OpenAI key").And.Contain("under Integrations").And.Contain("gpt-5.6-luna, the platform's").And.Not.Contain("workspace"));
        Assert.That((await Set(Account(Key("PROVIDER_KEY_REVOKED")), "design", "gpt-5")).Refusal, Does.StartWith("MODEL_NEEDS_OWN_KEY").And.Contain("needs attention (revoked)"));
        Assert.That((await Set(Account(), "writing", "gpt-4o-mini")).Refusal, Is.Null, "the platform's model can always be named");

        var impact = JsonDocument.Parse(new RealSchemaProvider().GetSchema("set-feature-setting", "1.0")).RootElement.GetProperty("impact");
        Assert.That((impact.GetProperty("categories")[0].GetString(), impact.GetProperty("confirmation").GetString()), Is.EqualTo(("financial", "recommended")), "a choice bills the person's key: the agent confirms first (Synion.Docs#1)");
        Assert.That(impact.GetProperty("warning").GetString(), Does.Contain("own key").And.Not.Contain("Confirm"), "the person reads what it changes (Synion.Docs#102)");
        Assert.That(JsonDocument.Parse(new RealSchemaProvider().GetSchema("set-feature-setting", "1.0")).RootElement.GetProperty("description").GetString(), Does.Contain("Before sending: confirm the feature and the value"));

        var clear = Setting("clear-feature-setting", "writing", "model");
        Assert.That(await CompositionEnricher.EnrichAsync("clear-feature-setting", clear, Tenant, new FakeDataReader { FakeUserProfile = Account() }, new AppSettings()), Is.Null, "back to the platform's first, always allowed");
    }

    [Test]
    public async Task A_storyboard_is_drawn_only_on_the_accounts_own_OpenAI_key_and_the_studios_drawer_is_no_choice()
    {
        // The owner, 2026-10-11: the studio's GPU draws keyframes and shoots films, never a storyboard; synion-pencil is offered to no account.
        var storyboards = FeatureCatalogue.Find(null, "storyboards")!;
        const string chose = "{\"storyboards\":{\"model\":\"synion-pencil\"}}";
        Assert.That((FeatureModels.Effective(storyboards, Account(null, chose)), FeatureModels.EffectiveProvider(storyboards, Account(null, chose))), Is.EqualTo((("gpt-image-2.5-flare", "missing"), "openai")),
            "a choice of the drawer stored before is no choice: OpenAI on the account's own key, which this account lacks");
        Assert.That(FeatureModels.EffectiveProvider(storyboards, Account(Key(), chose)), Is.EqualTo("openai"));

        var ce = Setting("set-feature-setting", "storyboards", "model", "synion-pencil");
        Assert.That(await CompositionEnricher.EnrichAsync("set-feature-setting", ce, Tenant, new FakeDataReader { FakeUserProfile = Account() }, new AppSettings()), Is.Not.Null, "the drawer is not one of the feature's models");
        var wire = FeatureModels.ToWire(Account(null, chose), null).Cast<object>().Select(o => System.Text.Json.JsonSerializer.SerializeToNode(o)!.AsObject()).Single(f => f["id"]!.GetValue<string>() == "storyboards");
        var models = wire["models"]!.AsArray().Select(m => m!["id"]!.GetValue<string>()).ToArray();
        Assert.That((wire["key"]!.GetValue<string>(), models), Is.EqualTo(("missing", new[] { "gpt-image-2.5-flare" })), "the page and the director see one model, on the account's own key");
        var clear = Setting("clear-feature-setting", "storyboards", "model");
        Assert.That(await CompositionEnricher.EnrichAsync("clear-feature-setting", clear, Tenant, new FakeDataReader { FakeUserProfile = Account(null, chose) }, new AppSettings()), Is.Null,
            "the old choice can still be cleared, though the feature now has one model");
    }

    [Test]
    public void The_effective_model_is_the_choice_on_a_usable_own_key_and_the_first_otherwise()
    {
        var writing = FeatureCatalogue.Find(null, FeatureModels.Writing)!;
        const string chose = "{\"writing\":{\"model\":\"gpt-5\"}}";
        Assert.That(FeatureModels.Effective(writing, Account(null, chose)), Is.EqualTo(("gpt-4o-mini", "platform")), "no own key: the first, whatever was stored");
        Assert.That(FeatureModels.Effective(writing, Account(Key(), chose)), Is.EqualTo(("gpt-5", "own")));
        Assert.That(FeatureModels.Effective(writing, Account(Key())), Is.EqualTo(("gpt-4o-mini", "own")), "own key, no choice: the first, on the account's key");
        Assert.That(FeatureModels.Effective(writing, Account(Key("PROVIDER_QUOTA_EXCEEDED"), chose)), Is.EqualTo(("gpt-4o-mini", "platform")),
            "a key the provider refused runs no choice: the work goes on the platform's key with the first model (decision 7, the owner 2026-10-07)");
        Assert.That(FeatureModels.Effective(writing, Account(Key(), "{\"writing\":{\"model\":\"gpt-9\"}}")).Model, Is.EqualTo("gpt-4o-mini"), "a stored value off the list is no choice");
        var director = FeatureCatalogue.Find(null, FeatureModels.Director)!;
        Assert.That(FeatureModels.Effective(director, Account(Key("PROVIDER_KEY_INVALID"), "{\"director\":{\"model\":\"gpt-5.6-terra\"}}")), Is.EqualTo(("gpt-5.6-luna", "platform")),
            "the director answers on the platform's key when the account's cannot be used, so the profile says platform (Copilot's review of #51)");
        var all = JsonSerializer.SerializeToElement(FeatureModels.ToWire(Account(Key("PROVIDER_KEY_INVALID")), null)).EnumerateArray().ToDictionary(f => f.GetProperty("id").GetString()!);
        Assert.That((all["director"].GetProperty("key").GetString(), all["director"].GetProperty("keyHint").GetString(), all["director"].GetProperty("keyState").GetString()), Is.EqualTo(("platform", "lEwA", "invalid")));
        Assert.That(all["director"].GetProperty("note").GetString(), Does.Contain("needs attention (invalid)").And.Contain("platform's OpenAI key with gpt-5.6-luna"));
        // Every own-or-platform feature falls back with the director (2026-10-07), and the account page says why; one that runs only on
        // the account's own key has nothing to fall back to and still fails by name.
        foreach (var component in new[] { "writing", "design", "voice", "transcription" })
        {
            Assert.That(all[component].GetProperty("key").GetString(), Is.EqualTo("platform"), component);
            Assert.That(all[component].GetProperty("note").GetString(), Does.Contain("needs attention (invalid)").And.Contain("runs on the platform's OpenAI key"), component);
        }
        Assert.That(all["storyboards"].GetProperty("key").GetString(), Is.EqualTo("own"), "drawing has no platform key: it still fails by name");
        foreach (var single in new[] { "voice", "transcription" })
            Assert.That(JsonSerializer.SerializeToElement(FeatureModels.ToWire(Account(), null)).EnumerateArray().Single(f => f.GetProperty("id").GetString() == single).GetProperty("note").GetString(),
                Does.Not.Contain("chosen").And.Contain("billed to it"), $"{single} has one model: nothing to choose is offered (Copilot's review of #51)");

        var wire = JsonSerializer.SerializeToElement(FeatureModels.ToWire(Account(null, chose), null)).EnumerateArray().Single(f => f.GetProperty("id").GetString() == "writing");
        Assert.That((wire.GetProperty("model").GetString(), wire.GetProperty("chosenModel").GetString(), wire.GetProperty("canChoose").GetBoolean()), Is.EqualTo(("gpt-4o-mini", "gpt-5", true)), "the choice is kept and said, and the first runs");
        var options = wire.GetProperty("models").EnumerateArray().ToList();
        Assert.That(options.Select(o => (o.GetProperty("id").GetString(), o.GetProperty("isDefault").GetBoolean(), o.GetProperty("available").GetBoolean())),
            Is.EqualTo(new[] { ("gpt-4o-mini", true, true), ("gpt-5-mini", false, false), ("gpt-5", false, false) }));
        Assert.That(options[1].GetProperty("reason").GetString(), Does.Contain("own OpenAI key").And.Contain("under Integrations"));
        Assert.That(options[0].GetProperty("reason").ValueKind, Is.EqualTo(JsonValueKind.Null));
    }

    [Test]
    public async Task The_edge_stamps_the_effective_model_on_scripts_and_looks_whatever_a_caller_sent()
    {
        const string pid = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f"; const string cap = "asset://capture/a1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5d";
        var reader = new FakeDataReader { FakeUserProfile = Account() };
        reader.Assets.Add(new Contracts.Model.Composing.AssetDto { Id = cap, TenantId = Tenant, ProjectId = pid, Kind = "capture", Status = "ready", DurationSeconds = 14, Steps = [new Contracts.Model.Composing.AssetStepDto { Index = 0, Kind = "navigate", Url = "https://x.test/", AtMs = 0 }] });
        reader.Projects.Add(new Contracts.Model.Composing.ProjectDto { Id = pid, TenantId = Tenant, Name = "X", Status = "active" });
        CloudEventRequest Draft() => new() { Data = new JsonObject { ["CorrelationId"] = "5c1d2e3f-4a5b-4c6d-8e7f-9a0b1c2d3e4f", ["TenantId"] = Tenant, ["ProjectId"] = pid, ["CaptureId"] = cap, ["Intent"] = "show it", ["Model"] = "smuggled" } };
        CloudEventRequest Look() => new() { Data = new JsonObject { ["CorrelationId"] = "6c1d2e3f-4a5b-4c6d-8e7f-9a0b1c2d3e4f", ["TenantId"] = Tenant, ["ProjectId"] = pid, ["Name"] = "paper", ["Brief"] = "warm paper", ["Model"] = "smuggled" } };
        async Task<string> Stamped(string schema, CloudEventRequest ce)
        {
            Assert.That(await CompositionEnricher.EnrichAsync(schema, ce, Tenant, reader), Is.Null);
            return Data(ce)["Model"]!.GetValue<string>();
        }

        Assert.That(await Stamped("draft-script", Draft()), Is.EqualTo("gpt-4o-mini"), "no own key: the platform's first, and what the caller sent is replaced");
        Assert.That(await Stamped("design-look", Look()), Is.EqualTo("gpt-4o"));
        reader.FakeUserProfile = Account(Key(), "{\"writing\":{\"model\":\"gpt-5-mini\"},\"design\":{\"model\":\"gpt-5\"}}");
        Assert.That(await Stamped("draft-script", Draft()), Is.EqualTo("gpt-5-mini"), "the account's choice, on its own key");
        Assert.That(await Stamped("design-look", Look()), Is.EqualTo("gpt-5"));

        // The schemas declare the field the edge writes, before it writes it (the payload is validated after enrichment).
        var schemas = new RealSchemaProvider();
        foreach (var name in new[] { "draft-script", "design-look", "narrate-script", "preview-voice", "transcribe-asset" })
            Assert.That(JsonDocument.Parse(schemas.GetSchema(name, "1.0")).RootElement.GetProperty("properties").GetProperty("Model").GetProperty("description").GetString(), Does.StartWith("FILLED IN BY SUDIO"), name);
    }

    /// <summary>
    /// Decision 7 for the components (the owner, 2026-10-07): an own key the provider refused stays off the command, so the work runs
    /// on the platform's key with the feature's first model, and voice and transcripts carry their model like scripts and looks do.
    /// A key that still works, and another provider's key, are stamped as before.
    /// </summary>
    [Test]
    public async Task A_refused_own_key_stays_off_a_components_command_and_voice_and_transcripts_carry_their_model()
    {
        const string pid = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f"; const string cap = "asset://capture/a1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5d";
        var settings = new AppSettings { Voices = [new VoiceEntry { Id = "neutral", Use = "x" }] };
        var reader = new FakeDataReader();
        reader.Assets.Add(new Contracts.Model.Composing.AssetDto { Id = cap, TenantId = Tenant, ProjectId = pid, Kind = "capture", Status = "ready", StorageKey = "k/footage", ContentType = "video/webm", Bytes = 2000, DurationSeconds = 14,
            Steps = [new Contracts.Model.Composing.AssetStepDto { Index = 0, Kind = "navigate", Url = "https://example.com" }] });
        reader.Projects.Add(new Contracts.Model.Composing.ProjectDto { Id = pid, TenantId = Tenant, Name = "X", Status = "active" });
        UserProfile WithKeys(ModelProviderKeyDto openai)
        {
            var a = Account(openai, "{\"writing\":{\"model\":\"gpt-5\"}}");
            a.ModelProviderKeys["elevenlabs"] = new ModelProviderKeyDto { Ciphertext = "eleven-cipher", Hint = "LABS" };
            return a;
        }
        CloudEventRequest Draft() => new() { Data = new JsonObject { ["CorrelationId"] = "5c1d2e3f-4a5b-4c6d-8e7f-9a0b1c2d3e4f", ["TenantId"] = Tenant, ["ProjectId"] = pid, ["CaptureId"] = cap, ["Intent"] = "show it" } };
        CloudEventRequest Preview() => new() { Data = new JsonObject { ["CorrelationId"] = "7d2e4f6a-8b1c-4d3e-9f0a-1b2c3d4e5f60", ["TenantId"] = Tenant, ["ProjectId"] = pid, ["Text"] = "One sentence, plainly.", ["Voice"] = "neutral", ["Model"] = "smuggled" } };
        CloudEventRequest Transcribe() => new() { Data = new JsonObject { ["CorrelationId"] = "7a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d", ["TenantId"] = Tenant, ["ProjectId"] = pid, ["AssetId"] = cap, ["Language"] = "en", ["Model"] = "smuggled" } };
        async Task<(string? Model, string[] Keys, JsonObject Data)> Stamp(string schema, CloudEventRequest ce)
        {
            Assert.That(await CompositionEnricher.EnrichAsync(schema, ce, Tenant, reader, settings), Is.Null, schema);
            var data = Data(ce);
            return (data["Model"]?.GetValue<string>(), data["ModelProviderKeys"] is JsonObject keys ? keys.Select(k => k.Key).OrderBy(k => k).ToArray() : [], data);
        }

        reader.FakeUserProfile = WithKeys(Key("PROVIDER_KEY_INVALID"));
        var (draftModel, draftKeys, _) = await Stamp("draft-script", Draft());
        Assert.That((draftModel, draftKeys), Is.EqualTo(("gpt-4o-mini", new[] { "elevenlabs" })), "the refused key is left off: the platform's key, the first model, the choice set aside");
        var (previewModel, previewKeys, preview) = await Stamp("preview-voice", Preview());
        Assert.That((previewModel, previewKeys), Is.EqualTo(("gpt-4o-mini-tts", new[] { "elevenlabs" })), "the voice's model, whatever a caller sent; an ElevenLabs profile keeps its own key");
        Assert.That(preview["AudioHash"]!.GetValue<string>(), Is.EqualTo(AudioIdentity.ForSynionVoice("neutral", "en", null, "One sentence, plainly.")),
            "the first model is the speech made before: nothing already held is bought again");
        var (heardModel, heardKeys, _) = await Stamp("transcribe-asset", Transcribe());
        Assert.That((heardModel, heardKeys), Is.EqualTo(("whisper-1", new[] { "elevenlabs" })));

        reader.FakeUserProfile = WithKeys(Key());
        Assert.That((await Stamp("draft-script", Draft())).Keys, Is.EqualTo(new[] { "elevenlabs", "openai" }), "a key that works pays, as before");
        Assert.That((await Stamp("draft-script", Draft())).Model, Is.EqualTo("gpt-5"), "and runs the account's choice");
        Assert.That((await Stamp("preview-voice", Preview())).Keys, Is.EqualTo(new[] { "elevenlabs", "openai" }));
        Assert.That((await Stamp("transcribe-asset", Transcribe())).Keys, Is.EqualTo(new[] { "elevenlabs", "openai" }));
    }

    [Test]
    public async Task The_director_runs_on_the_accounts_own_key_with_its_choice_and_on_the_platforms_when_that_key_cannot_be_used()
    {
        var made = new List<(string Key, string Model)>();
        IChatClient Factory(string key, string model) { made.Add((key, model)); return new NoClient(); }
        AssistantModels Models(UserProfile? account, string encryptionKey = EncryptionKey) =>
            new(new AppSettings { Assistant = new AssistantSettings { OpenAiApiKey = "sk-platform", EncryptionKey = encryptionKey } }, new FakeDataReader { FakeUserProfile = account }, NullLogger<AssistantModels>.Instance, Factory);

        var none = await Models(Account()).ForAsync(Tenant, default);
        Assert.That((none!.Model, none.OwnKey, none.Notice, made.Last()), Is.EqualTo(("gpt-5.6-luna", false, (string?)null, ("sk-platform", "gpt-5.6-luna"))), "no own key: the platform's first");

        var chosen = await Models(Account(Key(), "{\"director\":{\"model\":\"gpt-5.6-terra\"}}")).ForAsync(Tenant, default);
        Assert.That((chosen!.Model, chosen.OwnKey, chosen.Notice, made.Last()), Is.EqualTo(("gpt-5.6-terra", true, (string?)null, ("sk-account-own", "gpt-5.6-terra"))), "the account's key, decrypted, and its choice");

        var plain = await Models(Account(Key())).ForAsync(Tenant, default);
        Assert.That((plain!.Model, plain.OwnKey), Is.EqualTo(("gpt-5.6-luna", true)), "own key, no choice: the first, billed to the account");

        var revoked = await Models(Account(Key("PROVIDER_KEY_REVOKED"), "{\"director\":{\"model\":\"gpt-5.6-terra\"}}")).ForAsync(Tenant, default);
        Assert.That((revoked!.Model, revoked.OwnKey), Is.EqualTo(("gpt-5.6-luna", false)));
        Assert.That(revoked.Notice, Does.Contain("needs attention (revoked)").And.Contain("platform's key with gpt-5.6-luna").And.Contain("Account page, under Integrations"));
        Assert.That(revoked.Notice, Does.Contain(", and script writing, look design, voice and transcripts run on it too, each on its first model."),
            "the director tells the person the components fall back with it (the owner's answer, 2026-10-07)");

        var unreadable = await Models(Account(Key()), encryptionKey: "").ForAsync(Tenant, default);
        Assert.That((unreadable!.OwnKey, unreadable.Notice), Is.EqualTo((false, "I could not read your OpenAI key, so I am answering on the platform's key with gpt-5.6-luna. Setting it again on your Account page, under Integrations, fixes it.")));

        var off = await new AssistantModels(new AppSettings(), new FakeDataReader { FakeUserProfile = Account(Key()) }, NullLogger<AssistantModels>.Instance, Factory).ForAsync(Tenant, default);
        Assert.That(off, Is.Null, "no platform key: the director is off, as before");
        var own = Models(Account(Key(), "{\"director\":{\"model\":\"gpt-5.6-terra\"}}"));
        var before = made.Count;
        await own.ForAsync(Tenant, default);
        await own.ForAsync(Tenant, default);
        Assert.That(made.Count - before, Is.EqualTo(2), "an account's key is never kept: a client for each turn (Copilot's review of #51)");
        var platform = Models(Account());
        before = made.Count;
        await platform.ForAsync(Tenant, default);
        await platform.ForAsync(Tenant, default);
        Assert.That(made.Count - before, Is.EqualTo(1), "the platform's client is kept, one per model");
    }

    private sealed class NoClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
