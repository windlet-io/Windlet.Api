using System.Text.Json;
using Contracts.Model;
using Contracts.Model.Accounting;
using Services;
using Services.Queries;
using Tests.Fakes;

namespace Tests;

/// <summary>
/// The studio's features as ONE document (features.json, 2026-10-06, the owner: one primitive for what a feature is): shipped
/// the same in both hosts, read by the limits' checks and by get-tenant-profile, and served per feature with the provider, the
/// model and the key each one runs on (the account page's Integrations tab, by feature; Synion.Docs#1).
/// </summary>
[TestFixture]
public class FeatureCatalogueTests
{
    private const string Tenant = "6f2a1c4e-1111-4bbb-9ccc-000000000001";

    private static string ProjectFile(string project, string name) =>
        Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(RealSchemaProvider.SchemasDir())!)!, project, name);

    [Test]
    public void The_document_ships_the_same_in_both_hosts_and_every_entry_is_whole()
    {
        var api = ProjectFile("Api", FeatureCatalogue.FileName);
        var baas = ProjectFile("Api.Baas", FeatureCatalogue.FileName);
        Assert.That(File.ReadAllText(baas), Is.EqualTo(File.ReadAllText(api)), "one document: the BaaS's copy is the Api's");
        var features = FeatureCatalogue.Read(api);

        // An Id is what an account's settings are stored under: these are kept for good.
        Assert.That(features.Select(f => f.Id), Is.EqualTo(new[] { "director", "writing", "design", "voice", "transcription", "storyboards", "films", "uploads" }));
        var commands = new RealSchemaProvider().GetAvailableSchemas().Select(s => s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var f in features)
        {
            Assert.That(f.Name.Length > 0 && f.Use.Length > 10, Is.True, $"{f.Id} says what it is and does, in the person's words");
            Assert.That(FeatureKeys.All, Does.Contain(f.Key), $"{f.Id}: a key rule the page and the edge know");
            // A feature the studio runs on its own GPU only (films, 2026-10-08) takes no key at all: its provider is the platform's, never a key card.
            if (f.Key != FeatureKeys.Platform) Assert.That(ModelProviders.Offers(null, f.Provider), Is.True, $"{f.Id}: a provider the account can bring a key for");
            else Assert.That(f.Models.All(m => m.RunsOnPlatform), Is.True, $"{f.Id}: every model on the platform's GPU");
            Assert.That(commands, Is.SupersetOf(f.Commands), $"{f.Id}: every command it serves is in the catalogue");
            Assert.That(f.Settings.Select(s => s.Name), Is.Unique, f.Id);
            foreach (var s in f.Settings)
                Assert.That(s.Minimum <= s.Default && s.Default <= s.Maximum && s.Label.Length > 0 && s.Description.Length > 20, Is.True, $"{f.Id}.{s.Name}");
        }
        // Each feature lists its models, the platform's first (2026-10-06): what runs without the account's own key.
        Assert.That(features.All(f => (f.Models.Count > 0 || f.Key == FeatureKeys.Platform) && f.Models.All(m => m.Id.Length > 0 && m.Note.Length > 0) && f.Models.Select(m => m.Id).Distinct().Count() == f.Models.Count), Is.True, "every feature lists distinct models, each with a note; only a platform feature with no provider (uploads) lists none");
        Assert.That(features.Select(f => (f.Id, f.DefaultModel)), Is.EqualTo(new[] { ("director", "gpt-5.6-luna"), ("writing", "gpt-4o-mini"), ("design", "gpt-4o"), ("voice", "gpt-4o-mini-tts"), ("transcription", "whisper-1"), ("storyboards", "gpt-image-2.5-flare"), ("films", "synion-clip-quick"), ("uploads", (string?)null) }),
            "the platform's models are the ones the components run today");
        Assert.That(features.Where(f => f.HasModelChoice).Select(f => f.Id), Is.EqualTo(new[] { "director", "writing", "design", "films" }), "a choice only where there is more than one model");
        var storyboards = features.Single(f => f.Id == "storyboards");
        Assert.That(storyboards.Models.Select(m => (m.Id, m.Provider, m.RunsOnPlatform)), Is.EqualTo(new[] { ("gpt-image-2.5-flare", (string?)null, false) }),
            "a storyboard is drawn only on the account's own OpenAI key: the studio's GPU is for keyframes and films, never offered for the drawing (the owner, 2026-10-11)");
        Assert.That(storyboards.DefaultModel, Is.EqualTo("gpt-image-2.5-flare"));
        Assert.That(features.All(f => f.Unit.Length > 0), Is.True, "every feature says what one piece of its work is");
        Assert.That(features.Where(f => f.HasModelChoice).SelectMany(f => f.Models).All(m => m.UsdPerUnit > 0), Is.True,
            "a feature that offers a choice prices every model per piece of its work: the platform's is computed from it (the owner, 2026-10-06)");

        // The providers are the document's too (2026-10-06): a provider is one entry, and every feature's provider is one of them.
        var providers = FeatureCatalogue.ReadProviders(api);
        Assert.That(providers.Select(p => (p.Id, p.PlatformKey)), Is.EqualTo(new[] { ("openai", true), ("elevenlabs", false) }));
        Assert.That(providers.All(p => p.Name.Length > 0 && p.Use.Length > 20), Is.True, "each says what it is used for, in the person's words");
        Assert.That(ModelProviders.Of(null).Select(p => p.Id), Is.EqualTo(providers.Select(p => p.Id)), "a host that bound none reads the shipped copy");
        Assert.That(features.Single(f => f.Id == FeatureModels.Director).Key, Is.EqualTo(FeatureKeys.OwnOrPlatform), "the director runs on the account's own key when it has one (Synion.Docs#1)");
        Assert.That(features.Single(f => f.Id == "storyboards").Key, Is.EqualTo(FeatureKeys.Own), "storyboards run on the account's own key only (the owner, 2026-10-06)");

        // The limits are what they were in code before the document: the same numbers, the same words.
        var limits = features.Single(f => f.Id == FeatureSettings.Storyboards).Settings;
        Assert.That(limits.Select(s => (s.Name, s.Default, s.Minimum, s.Maximum)), Is.EqualTo(new[] { ("maxPanels", 36, 1, 120), ("boardsPerDay", 20, 1, 200) }));
        Assert.That(limits.Select(s => s.Label), Is.EqualTo(new[] { "Panels in one storyboard", "Storyboards in a day" }));
        Assert.That(FeatureCatalogue.Of(null).Select(f => f.Id), Is.EqualTo(features.Select(f => f.Id)), "a host that bound none reads the shipped copy");
    }

    [Test]
    public void The_platforms_model_is_the_cheapest_by_its_measured_price_never_by_its_place_in_the_list()
    {
        var design = new FeatureEntry
        {
            Id = "design", Name = "Look design", Use = "Designs the look.", Provider = "openai", Unit = "look", Key = FeatureKeys.OwnOrPlatform,
            Models = [new FeatureModelEntry { Id = "dear", Note = "Dear.", UsdPerUnit = 0.05m }, new FeatureModelEntry { Id = "unpriced", Note = "No price." }, new FeatureModelEntry { Id = "cheap", Note = "Cheap.", UsdPerUnit = 0.01m }]
        };
        Assert.That(design.DefaultModel, Is.EqualTo("cheap"), "listed last, priced lowest: the platform's");
        Assert.That(design.Ranked.Select(m => m.Id), Is.EqualTo(new[] { "cheap", "dear", "unpriced" }), "cheapest first, a model without a price after every priced one");
        Assert.That(FeatureModels.Effective(design, new UserProfile { Id = Tenant }), Is.EqualTo(("cheap", "platform")), "it runs without the account's own key");

        var settings = new AppSettings { Features = [design] };
        var wire = JsonSerializer.SerializeToElement(FeatureModels.ToWire(new UserProfile { Id = Tenant }, settings)).EnumerateArray().Single();
        Assert.That(wire.GetProperty("models").EnumerateArray().Select(m => (m.GetProperty("id").GetString(), m.GetProperty("isDefault").GetBoolean(), m.GetProperty("available").GetBoolean())),
            Is.EqualTo(new[] { ("cheap", true, true), ("dear", false, false), ("unpriced", false, false) }), "an agent and the page read the same ranking");
    }

    [Test]
    public void The_key_commands_take_every_provider_the_document_lists()
    {
        var settings = new AppSettings
        {
            ModelProviders = [new ModelProviderEntry { Id = "openai", Name = "OpenAI", Use = "Used by every feature of the studio.", PlatformKey = true },
                              new ModelProviderEntry { Id = "mistral", Name = "Mistral", Use = "Used by a feature that runs on Mistral.", PlatformKey = false }]
        };
        var schemas = new FeatureAwareSchemaProvider(new RealSchemaProvider(), settings);
        foreach (var name in FeatureAwareSchemaProvider.KeySchemas)
            Assert.That(JsonDocument.Parse(schemas.GetSchema(name, "1.0")).RootElement.GetProperty("properties").GetProperty("Provider").GetProperty("enum").EnumerateArray().Select(e => e.GetString()),
                Is.EqualTo(new[] { "openai", "mistral" }), $"{name}: a provider added to the document is accepted at once");
        Assert.That(JsonSerializer.SerializeToElement(ModelProviders.ToWire(new UserProfile { Id = Tenant }, settings)).EnumerateArray().Select(p => p.GetProperty("id").GetString()),
            Is.EqualTo(new[] { "openai", "mistral" }), "the account page's key cards follow the document");
    }

    [Test]
    public void A_host_that_binds_the_document_reads_its_own_and_never_the_shipped_copy()
    {
        var settings = new AppSettings { Features = [new FeatureEntry { Id = "storyboards", Name = "Storyboards", Use = "Draws.", Provider = "openai", Models = [new FeatureModelEntry { Id = "m", Note = "The one." }], Key = FeatureKeys.Own, Settings = [new FeatureSettingEntry { Name = "maxPanels", Label = "Panels", Default = 5, Minimum = 1, Maximum = 9, Description = "The most panels one storyboard may have." }] }] };
        Assert.That(FeatureCatalogue.Of(settings).Select(f => f.Id), Is.EqualTo(new[] { "storyboards" }));
        Assert.That(FeatureSettings.ValueOf(settings, null, "storyboards", "maxPanels"), Is.EqualTo(5), "the limits come from the document in force");
        Assert.That(FeatureSettings.Find(settings, "storyboards")!.SettingNamed("MAXPANELS")!.Maximum, Is.EqualTo(9));
    }

    [Test]
    public void Each_feature_says_its_provider_its_model_and_the_key_it_runs_on_now()
    {
        var settings = new AppSettings { Assistant = new AssistantSettings { Model = "gpt-5.6-luna" } };
        Dictionary<string, JsonElement> Wire(UserProfile p) =>
            JsonSerializer.SerializeToElement(FeatureModels.ToWire(p, settings)).EnumerateArray().ToDictionary(f => f.GetProperty("id").GetString()!);
        static string Key(JsonElement f) => f.GetProperty("key").GetString()!;

        // A fresh account: the platform's key everywhere it has one; storyboards cannot run.
        var fresh = Wire(new UserProfile { Id = Tenant });
        Assert.That(fresh.Keys, Is.EqualTo(new[] { "director", "writing", "design", "voice", "transcription", "storyboards", "films" }), "the document's order");
        Assert.That(fresh.Values.Select(f => f.GetProperty("provider").GetString()), Is.EqualTo(new[] { "openai", "openai", "openai", "openai", "openai", "openai", "synion" }), "films are the studio's own");
        Assert.That((fresh["films"].GetProperty("model").GetString(), Key(fresh["films"])), Is.EqualTo(("synion-clip-quick", "platform")), "quick by default, on no key of the account's");
        Assert.That(fresh["director"].GetProperty("model").GetString(), Is.EqualTo("gpt-5.6-luna"), "the director's first model, the platform's");
        Assert.That(fresh["writing"].GetProperty("model").GetString(), Is.EqualTo("gpt-4o-mini"));
        Assert.That(fresh["storyboards"].GetProperty("model").GetString(), Is.EqualTo("gpt-image-2.5-flare"));
        Assert.That(new[] { "director", "writing", "design", "voice", "transcription" }.Select(id => Key(fresh[id])), Is.All.EqualTo("platform"));
        Assert.That(Key(fresh["storyboards"]), Is.EqualTo("missing"));
        Assert.That(fresh["storyboards"].GetProperty("ownKeyRequired").GetBoolean(), Is.True);
        Assert.That(fresh["storyboards"].GetProperty("note").GetString(), Does.Contain("account page under Integrations").And.Not.Contain("workspace"));
        Assert.That(fresh["voice"].GetProperty("commands").EnumerateArray().Select(c => c.GetString()), Is.EqualTo(new[] { "narrate-script", "preview-voice" }));

        // The account's own OpenAI key: every feature of the provider runs on it, the director included (2026-10-06, Synion.Docs#1).
        var keyed = Wire(new UserProfile { Id = Tenant, ModelProviderKeys = new() { ["openai"] = new ModelProviderKeyDto { Ciphertext = "c", Hint = "lEwA", LastOkAt = new DateTime(2026, 10, 5, 0, 0, 0, DateTimeKind.Utc) } } });
        Assert.That(new[] { "director", "writing", "design", "voice", "transcription", "storyboards" }.Select(id => (Key(keyed[id]), keyed[id].GetProperty("keyHint").GetString(), keyed[id].GetProperty("keyState").GetString())),
            Is.All.EqualTo(("own", "lEwA", "ok")));
        Assert.That(keyed["writing"].GetProperty("models").EnumerateArray().Select(m => (m.GetProperty("id").GetString(), m.GetProperty("available").GetBoolean())),
            Is.EqualTo(new[] { ("gpt-4o-mini", true), ("gpt-5-mini", true), ("gpt-5", true) }), "with a usable own key, every model can be chosen");

        // A key the provider refused reads so on every feature it pays for.
        var refused = Wire(new UserProfile { Id = Tenant, ModelProviderKeys = new() { ["openai"] = new ModelProviderKeyDto { Ciphertext = "c", Hint = "lEwA", LastFailure = "PROVIDER_KEY_REVOKED", LastFailureAt = DateTime.UtcNow } } });
        Assert.That(refused["storyboards"].GetProperty("keyState").GetString(), Is.EqualTo("revoked"));

        // A host without the setting says the platform's model, not an older default.
        Assert.That(JsonSerializer.SerializeToElement(FeatureModels.ToWire(new UserProfile { Id = Tenant }, null))[0].GetProperty("model").GetString(), Is.EqualTo("gpt-5.6-luna"));
    }

    [Test]
    public async Task Get_tenant_profile_serves_the_features_inside_integrations_and_each_limit_with_its_label()
    {
        var endpoint = new QueryEndpoint();
        TenantProfileQueries.RegisterWith(endpoint, new FakeDataReader { FakeUserProfile = new UserProfile { Id = Tenant, LicenseName = "Beta", Email = "a@example.com", Features = ["Storyboards"] } }, new AppSettings());
        var result = await endpoint.ExecuteAsync(Tenant, "get-tenant-profile", new Dictionary<string, string?>());
        Assert.That(result.IsError, Is.False, result.ErrorMessage);
        var profile = JsonSerializer.SerializeToElement(result.Data, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });

        var features = profile.GetProperty("integrations").GetProperty("features").EnumerateArray().ToList();
        Assert.That(features.Select(f => f.GetProperty("id").GetString()), Is.EqualTo(FeatureCatalogue.Of(null).Where(f => f.Models.Count > 0).Select(f => f.Id)), "integrations are the features that run on a model; uploads has none and lives in featureSettings");
        Assert.That(features.Select(f => f.GetProperty("name").GetString()), Does.Contain("Script writing").And.Contain("Storyboards"));
        Assert.That(profile.GetProperty("featureSettings")[0].GetProperty("settings").EnumerateArray().Select(s => s.GetProperty("label").GetString()),
            Is.EqualTo(new[] { "Panels in one storyboard", "Storyboards in a day" }), "the person's words beside the agent's description");
        Assert.That(profile.GetProperty("features").EnumerateArray().Select(f => f.GetString()), Is.EqualTo(new[] { "Storyboards" }), "the licence's own features list is untouched");

        // The schema an agent reads names every field the page shows.
        var schema = endpoint.GetSchema("get-tenant-profile", "1.0")!;
        Assert.That(schema, Does.Contain("\"features\": { \"type\": \"array\", \"description\": \"The studio's features").And.Contain("\"ownKeyRequired\"").And.Contain("\"keyState\"").And.Contain("\"label\""));
    }
}
