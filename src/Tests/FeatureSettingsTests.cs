using System.Text.Json;
using System.Text.Json.Nodes;
using CloudEventData;
using Contracts.Model;
using Contracts.Model.Accounting;
using Services;
using Services.Queries;
using Tests.Fakes;

namespace Tests;

/// <summary>
/// The account's settings per feature (2026-10-04): one catalogue at the edge (FeatureSettings), set and cleared by name
/// within its bounds, sent to the account as canonical text, and served on get-tenant-profile as featureSettings.
/// </summary>
[TestFixture]
public class FeatureSettingsTests
{
    private const string Tenant = "6f2a1c4e-1111-4bbb-9ccc-000000000001";

    private static FakeDataReader Reader(string? featureSettingsJson = null) => new()
    {
        FakeUserProfile = new UserProfile { Id = Tenant, LicenseName = "Beta", Email = "a@example.com", Features = ["Storyboards"], FeatureSettingsJson = featureSettingsJson }
    };

    private static CloudEventRequest SettingCe(string schema, object? feature, object? name, JsonNode? value = null, bool withValue = true)
    {
        var data = new JsonObject { ["TenantId"] = Tenant, ["Feature"] = JsonValue.Create(feature), ["Name"] = JsonValue.Create(name) };
        if (withValue) data["Value"] = value;
        return new CloudEventRequest
        {
            Id = Guid.NewGuid().ToString(), Type = schema == "set-feature-setting" ? "SetFeatureSetting" : "ClearFeatureSetting", Source = new Uri("accounting", UriKind.Relative),
            DataContentType = "application/json", DataSchema = new Uri($"{schema}/1.0", UriKind.Relative), Data = data
        };
    }

    private static JsonObject Data(CloudEventRequest ce) =>
        (JsonObject)JsonNode.Parse(ce.Data is string s ? s : JsonSerializer.Serialize(ce.Data))!;

    [Test]
    public void The_schemas_name_exactly_the_catalogues_features_and_settings()
    {
        // The schemas are SERVED with the features document's names (FeatureAwareSchemaProvider, 2026-10-06): the enum an agent
        // validates against is the document's, and the files' own enums are only what a host with no document reads.
        var schemas = new FeatureAwareSchemaProvider(new RealSchemaProvider(), new AppSettings());
        foreach (var name in FeatureAwareSchemaProvider.Schemas)
        {
            var root = JsonDocument.Parse(schemas.GetSchema(name, "1.0")).RootElement;
            var p = root.GetProperty("properties");
            // A feature with a limit, or with a choice of models (2026-10-06); each limit's name, and model.
            Assert.That(p.GetProperty("Feature").GetProperty("enum").EnumerateArray().Select(v => v.GetString()), Is.EqualTo(new[] { "director", "writing", "design", "storyboards", "films", "uploads" }), name);
            Assert.That(p.GetProperty("Name").GetProperty("enum").EnumerateArray().Select(v => v.GetString()), Is.EqualTo(new[] { "maxPanels", "boardsPerDay", "filmsPerDay", "secondsPerFilm", "filesAtOnce", "maxFileMb", "model" }), name);
            Assert.That(p.TryGetProperty("CorrelationId", out _), Is.False, $"{name}: an account command carries no CorrelationId, like set-model-provider-key");
            Assert.That(root.GetProperty("x-source").GetString(), Is.EqualTo("accounting"), name);
            Assert.That(root.GetProperty("x-scope").GetString(), Is.EqualTo("tenant"), name);
        }
        Assert.That(JsonDocument.Parse(schemas.GetSchema("set-feature-setting", "1.0")).RootElement.GetProperty("required").EnumerateArray().Select(v => v.GetString()), Does.Contain("Value"));
    }

    [Test]
    public async Task A_setting_the_hosts_document_adds_passes_the_edge_and_the_schema_an_agent_validates_against()
    {
        // Copilot's review of Synion.Api#50: the files' enums named storyboards, maxPanels and boardsPerDay only, so a setting
        // added to the bound document passed the edge and was then refused by the schema validation that follows it.
        var settings = new AppSettings
        {
            Features =
            [
                .. FeatureCatalogue.Of(null),
                new FeatureEntry { Id = "music", Name = "Music", Use = "Scores a video.", Provider = "openai", Models = [new FeatureModelEntry { Id = "m", Note = "The one." }], Key = FeatureKeys.Own,
                    Settings = [new FeatureSettingEntry { Name = "maxTracks", Label = "Tracks in one video", Default = 12, Minimum = 1, Maximum = 40, Description = "The most tracks one video may have." }] }
            ]
        };
        var schemas = new FeatureAwareSchemaProvider(new RealSchemaProvider(), settings);
        var served = JsonDocument.Parse(schemas.GetSchema("set-feature-setting", "1.0")).RootElement.GetProperty("properties");
        Assert.That(served.GetProperty("Feature").GetProperty("enum").EnumerateArray().Select(v => v.GetString()), Is.EqualTo(new[] { "director", "writing", "design", "storyboards", "films", "uploads", "music" }));
        Assert.That(served.GetProperty("Name").GetProperty("enum").EnumerateArray().Select(v => v.GetString()), Is.EqualTo(new[] { "maxPanels", "boardsPerDay", "filmsPerDay", "secondsPerFilm", "filesAtOnce", "maxFileMb", "maxTracks", "model" }));

        var ce = SettingCe("set-feature-setting", "MUSIC", "maxtracks", 30);
        Assert.That(await CompositionEnricher.EnrichAsync("set-feature-setting", ce, Tenant, Reader(), settings), Is.Null, "the edge checks it against the document");
        var data = Data(ce);
        Assert.That((data["Feature"]!.GetValue<string>(), data["Name"]!.GetValue<string>(), data["Value"]!.GetValue<string>()), Is.EqualTo(("music", "maxTracks", "30")), "in the document's spelling");
        var validator = new AltPayloadValidator(new ResourceElements(), schemas);
        Assert.That(validator.Validate("set-feature-setting/1.0", data.ToJsonString()).IsValid, Is.True, "and the schema validated after it agrees");
        var unchanged = new AltPayloadValidator(new ResourceElements(), new RealSchemaProvider());
        Assert.That(unchanged.Validate("set-feature-setting/1.0", data.ToJsonString()).IsValid, Is.False, "the file alone would have refused it: the reason for the wrapper");
        Assert.That(new FeatureAwareSchemaProvider(new RealSchemaProvider(), settings).GetSchema("narrate-script", "1.0"), Is.EqualTo(new RealSchemaProvider().GetSchema("narrate-script", "1.0")),
            "every other schema is served as it is");
    }

    [Test]
    public async Task A_feature_setting_is_checked_against_the_catalogue_and_its_bounds_by_name_and_stored_as_canonical_text()
    {
        var reader = Reader();
        Task<string?> Set(CloudEventRequest ce) => CompositionEnricher.EnrichAsync("set-feature-setting", ce, Tenant, reader, new AppSettings());

        Assert.That(await Set(SettingCe("set-feature-setting", "voices", "maxPanels", 3)), Does.Contain("Feature 'voices' is not one").And.Contain("storyboards"));
        Assert.That(await Set(SettingCe("set-feature-setting", "storyboards", "panels", 3)), Does.Contain("storyboards has no setting 'panels'").And.Contain("maxPanels (1-120, default 36)").And.Contain("boardsPerDay (1-200, default 20)"));
        Assert.That(await Set(SettingCe("set-feature-setting", "storyboards", "maxPanels", "lots")), Does.Contain("Value must be a whole number"));
        Assert.That(await Set(SettingCe("set-feature-setting", "storyboards", "maxPanels", 12.5)), Does.Contain("Value must be a whole number"));
        Assert.That(await Set(SettingCe("set-feature-setting", "storyboards", "maxPanels", withValue: false)), Does.Contain("Value must be a whole number"));
        foreach (var (name, value) in new[] { ("maxPanels", 0), ("maxPanels", 121), ("boardsPerDay", 201) })
            Assert.That(await Set(SettingCe("set-feature-setting", "storyboards", name, value)), Does.Contain("outside it").And.Contain("nothing is clamped").And.Contain("clear-feature-setting"), $"{name} {value}");
        Assert.That(await Set(SettingCe("set-feature-setting", 7, "maxPanels", 3)), Is.EqualTo("Feature must be text."));

        foreach (var (sent, text) in new (JsonNode, string)[] { (60, "60"), ("60", "60"), (60.0, "60"), (" 007 ", "7") })
        {
            var ce = SettingCe("set-feature-setting", "STORYBOARDS", "maxpanels", sent);
            Assert.That(await Set(ce), Is.Null, sent.ToJsonString());
            var data = Data(ce);
            Assert.That((data["Feature"]!.GetValue<string>(), data["Name"]!.GetValue<string>(), data["Value"]!.GetValue<string>()), Is.EqualTo(("storyboards", "maxPanels", text)),
                "the catalogue's own spelling, and the value as the account stores it: canonical integer text");
        }

        var clear = SettingCe("clear-feature-setting", "Storyboards", "BOARDSPERDAY", withValue: false);
        Assert.That(await CompositionEnricher.EnrichAsync("clear-feature-setting", clear, Tenant, reader, new AppSettings()), Is.Null);
        Assert.That((Data(clear)["Feature"]!.GetValue<string>(), Data(clear)["Name"]!.GetValue<string>()), Is.EqualTo(("storyboards", "boardsPerDay")));
        Assert.That(await CompositionEnricher.EnrichAsync("clear-feature-setting", SettingCe("clear-feature-setting", "storyboards", "nope", withValue: false), Tenant, reader, new AppSettings()), Does.Contain("has no setting 'nope'"));
    }

    [Test]
    public async Task Get_tenant_profile_serves_featureSettings_with_each_value_in_force_its_default_and_bounds_beside_the_licences_features()
    {
        async Task<JsonElement> Profile(string? json)
        {
            var endpoint = new QueryEndpoint();
            TenantProfileQueries.RegisterWith(endpoint, Reader(json), new AppSettings());
            var result = await endpoint.ExecuteAsync(Tenant, "get-tenant-profile", new Dictionary<string, string?>());
            Assert.That(result.IsError, Is.False, result.ErrorMessage);
            return JsonSerializer.SerializeToElement(result.Data, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        }
        static (string Name, int Value, int Default, int Min, int Max) Row(JsonElement s) =>
            (s.GetProperty("name").GetString()!, s.GetProperty("value").GetInt32(), s.GetProperty("default").GetInt32(), s.GetProperty("minimum").GetInt32(), s.GetProperty("maximum").GetInt32());
        async Task<int> MaxPanels(string json) => Row((await Profile(json)).GetProperty("featureSettings")[0].GetProperty("settings")[0]).Value;

        var fresh = await Profile(null);
        Assert.That(fresh.GetProperty("featureSettings").EnumerateArray().Select(f => f.GetProperty("feature").GetString()), Is.EqualTo(new[] { "storyboards", "films", "uploads" }));
        var feature = fresh.GetProperty("featureSettings")[0];
        Assert.That(fresh.GetProperty("featureSettings")[1].GetProperty("settings").EnumerateArray().Select(Row), Is.EqualTo(new[] { ("filmsPerDay", 5, 5, 1, 50), ("secondsPerFilm", 60, 60, 10, 300) }));
        Assert.That(feature.GetProperty("settings").EnumerateArray().Select(Row), Is.EqualTo(new[] { ("maxPanels", 36, 36, 1, 120), ("boardsPerDay", 20, 20, 1, 200) }));
        Assert.That(feature.GetProperty("settings").EnumerateArray().All(s => s.GetProperty("description").GetString()!.Length > 20), Is.True, "each setting says what it bounds");
        Assert.That(fresh.GetProperty("features").EnumerateArray().Select(f => f.GetString()), Is.EqualTo(new[] { "Storyboards" }), "the licence's words keep their own name: features is untouched");

        var set = (await Profile("{\"storyboards\":{\"maxPanels\":\"60\"}}")).GetProperty("featureSettings")[0].GetProperty("settings");
        Assert.That(Row(set[0]).Value, Is.EqualTo(60));
        Assert.That(Row(set[1]).Value, Is.EqualTo(20), "a setting the account never set reads its default");
        Assert.That(await MaxPanels("{\"Storyboards\":{\"MaxPanels\":75}}"), Is.EqualTo(75), "a value stored as a number, under another case, still reads");
        Assert.That(await MaxPanels("{\"storyboards\":{\"maxPanels\":\"500\"}}"), Is.EqualTo(120), "past a ceiling lowered later: the ceiling");
        Assert.That(await MaxPanels("{\"storyboards\":{\"maxPanels\":\"many\"}}"), Is.EqualTo(36), "unreadable: the default");
        Assert.That(await MaxPanels("not json"), Is.EqualTo(36));
        Assert.That(FeatureSettings.ValueOf(null, null, FeatureSettings.Storyboards, FeatureSettings.BoardsPerDay), Is.EqualTo(20), "no account document: the defaults");
    }
}
