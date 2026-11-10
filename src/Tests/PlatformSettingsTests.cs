using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Windlet.Tests;

/// <summary>
/// The platform's settings on the admin lane (spec#148): an administrator reads every setting with its default and bounds,
/// sets one, and every account reads the new value where it applies, with no deploy. The registry quota is the first.
/// </summary>
[TestFixture]
public class PlatformSettingsTests
{
    private const string Lane = "/api/best/tenants/platform-001";
    private const string Quota = "registry.quota_bytes";
    private const long GiB = 1024L * 1024 * 1024;
    private WindletServerFactory _factory = null!;
    private string _admin = null!;

    [SetUp]
    public void SetUp()
    {
        _admin = Guid.NewGuid().ToString();
        _factory = new WindletServerFactory();
    }

    [TearDown]
    public void TearDown() => _factory.Dispose();

    private static Task<HttpResponseMessage> Set(HttpClient client, object value, string name = Quota) =>
        client.PostAsync($"{Lane}/commands", Testbed.Envelope("set-platform-setting", "SetPlatformSetting", new { Name = name, Value = value }));

    private static async Task<JsonElement> QuotaSetting(HttpClient client)
    {
        var read = await client.GetAsync($"{Lane}/queries/get-platform-settings");
        Assert.That(read.StatusCode, Is.EqualTo(HttpStatusCode.OK), await read.Content.ReadAsStringAsync());
        return (await Testbed.Json(read)).GetProperty("settings").EnumerateArray().Single(s => s.GetProperty("name").GetString() == Quota);
    }

    private async Task<long> AccountsQuota(string person)
    {
        using var agent = _factory.WithKey(await Testbed.KeyFor(_factory, person));
        var read = await agent.GetAsync($"/api/best/tenants/{person}/queries/get-registry");
        Assert.That(read.StatusCode, Is.EqualTo(HttpStatusCode.OK), await read.Content.ReadAsStringAsync());
        return (await Testbed.Json(read)).GetProperty("quota_bytes").GetInt64();
    }

    [Test]
    public void The_answers_schema_names_every_category_a_setting_is_read_in()
    {
        var endpoint = new Windlet.Services.QueryEndpoint();
        Windlet.Services.Queries.SettingsQueries.RegisterWith(endpoint, null!, new Windlet.Contracts.Model.AppSettings());
        var schema = JsonNode.Parse(endpoint.GetSchema("get-platform-settings", "1.0", Windlet.Contracts.QueryLanes.Admin)!)!;
        var named = schema["response"]!["properties"]!["settings"]!["items"]!["properties"]!["category"]!["enum"]!.AsArray().Select(c => c!.GetValue<string>());
        Assert.That(named, Is.SupersetOf(Windlet.Services.Platform.PlatformSettings.All.Select(d => d.Category).Distinct()), "a client that checks the answer against its schema takes every category the catalogue gives");
    }

    [Test]
    public async Task A_setting_never_set_holds_its_default_and_says_its_bounds()
    {
        using var session = _factory.WithAdminSession(_admin);
        var quota = await QuotaSetting(session);
        Assert.Multiple(() =>
        {
            Assert.That(quota.GetProperty("value").GetInt64(), Is.EqualTo(50 * GiB));
            Assert.That(quota.GetProperty("default").GetInt64(), Is.EqualTo(50 * GiB));
            Assert.That(quota.GetProperty("minimum").GetInt64(), Is.EqualTo(GiB));
            Assert.That(quota.GetProperty("maximum").GetInt64(), Is.EqualTo(10240 * GiB));
            Assert.That(quota.GetProperty("unit").GetString(), Is.EqualTo("bytes"));
            Assert.That(quota.GetProperty("is_default").GetBoolean(), Is.True);
            Assert.That(quota.GetProperty("set_by").ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(quota.GetProperty("set_at").ValueKind, Is.EqualTo(JsonValueKind.Null));
        });
    }

    [Test]
    public async Task An_administrator_sets_the_registry_quota_and_every_account_reads_it_on_get_registry()
    {
        var person = Guid.NewGuid().ToString();
        Assert.That(await AccountsQuota(person), Is.EqualTo(50 * GiB));

        using var session = _factory.WithAdminSession(_admin);
        var set = await Set(session, (100 * GiB).ToString());
        Assert.That(set.StatusCode, Is.EqualTo(HttpStatusCode.Created), await set.Content.ReadAsStringAsync());

        var quota = await QuotaSetting(session);
        Assert.Multiple(() =>
        {
            Assert.That(quota.GetProperty("value").GetInt64(), Is.EqualTo(100 * GiB));
            Assert.That(quota.GetProperty("is_default").GetBoolean(), Is.False);
            Assert.That(quota.GetProperty("set_by").GetString(), Is.EqualTo(_admin));
            Assert.That(quota.GetProperty("set_by_self").GetBoolean(), Is.True);
            Assert.That(quota.GetProperty("set_at").ValueKind, Is.EqualTo(JsonValueKind.String));
        });
        using (var other = _factory.WithAdminSession(Guid.NewGuid().ToString()))
            Assert.That((await QuotaSetting(other)).GetProperty("set_by_self").GetBoolean(), Is.False, "self is the reader, not whoever set it");
        Assert.That(await AccountsQuota(person), Is.EqualTo(100 * GiB));
        Assert.That(await AccountsQuota(Guid.NewGuid().ToString()), Is.EqualTo(100 * GiB), "every account's");
    }

    [Test]
    public async Task The_command_reaches_Accounting_on_the_platforms_stream_with_the_value_as_digits_and_the_administrator_as_its_sender()
    {
        using var session = _factory.WithAdminSession(_admin);
        Assert.That((await Set(session, 2 * GiB)).StatusCode, Is.EqualTo(HttpStatusCode.Created), "a JSON integer is taken too");

        var sent = (JsonObject)_factory.Accounting.Sent.Single(r => r.DataSchema!.ToString() == "set-platform-setting/1.0").Data!;
        Assert.That(sent.ToDictionary(p => p.Key, p => p.Value!.GetValue<string>()), Is.EquivalentTo(new Dictionary<string, string>
        {
            ["CorrelationId"] = "platform-001", ["Name"] = Quota, ["Value"] = (2 * GiB).ToString(), ["SenderId"] = _admin, ["SenderKind"] = "admin"
        }));

        foreach (var smuggled in new object[] { new { AdminId = "someone-else", Name = Quota, Value = "5368709120" }, new { SenderId = "someone-else", Name = Quota, Value = "5368709120" } })
            Assert.That((await session.PostAsync($"{Lane}/commands", Testbed.Envelope("set-platform-setting", "SetPlatformSetting", smuggled))).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "no caller names who set it");
    }

    [Test]
    public async Task A_value_out_of_bounds_or_not_a_whole_number_or_an_unknown_setting_is_refused_naming_the_field()
    {
        using var session = _factory.WithAdminSession(_admin);
        foreach (var value in new object[] { (GiB - 1).ToString(), (10241 * GiB).ToString(), "100 GiB", "-1", 1.5 })
        {
            var refused = await Set(session, value);
            Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), $"{value}: {await refused.Content.ReadAsStringAsync()}");
            Assert.That(await refused.Content.ReadAsStringAsync(), Does.Contain("Value"), $"{value}");
        }
        foreach (var value in new object[] { "-1", "20000000000000000000", -1, JsonNode.Parse("20000000000000000000")!, (10241 * GiB).ToString() })
        {
            var refused = await Set(session, value);
            Assert.That(await refused.Content.ReadAsStringAsync(), Does.Contain("between 1073741824 and 10995116277760"), $"{value}: the bounds, as for any whole number past them");
        }
        var unknown = await Set(session, "1", name: "registry.colour");
        Assert.That(unknown.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await unknown.Content.ReadAsStringAsync(), Does.Contain("Name"));
        Assert.That(_factory.Accounting.Sent.Where(r => r.DataSchema!.ToString() == "set-platform-setting/1.0"), Is.Empty);
        Assert.That((await QuotaSetting(session)).GetProperty("is_default").GetBoolean(), Is.True);
    }

    [Test]
    public void The_schemas_Name_takes_every_setting_of_the_catalogue_and_no_other()
    {
        var schema = JsonNode.Parse(File.ReadAllText(Path.Combine(Testbed.SchemasDir(), "set-platform-setting", "1.0", "schema.json")))!;
        var names = schema["properties"]!["Name"]!["enum"]!.AsArray().Select(n => n!.GetValue<string>());
        Assert.That(names, Is.EquivalentTo(Windlet.Services.Platform.PlatformSettings.All.Select(d => d.Name)), "a new setting is an entry in PlatformSettings.All and in this enum");
    }

    [Test]
    public async Task A_set_the_store_does_not_show_in_time_is_a_503_that_says_to_read_again()
    {
        using var session = _factory.WithAdminSession(_admin);
        _factory.Accounting.Applies = false;
        var unsettled = await Set(session, (100 * GiB).ToString());
        Assert.That(unsettled.StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable));
        Assert.That(await unsettled.Content.ReadAsStringAsync(), Does.Contain("get-platform-settings"));
    }

    [Test]
    public async Task The_Consoles_model_is_a_name_an_administrator_sets_and_its_turns_a_number_with_bounds()
    {
        using var session = _factory.WithAdminSession(_admin);

        foreach (var refused in new object[] { "two words", "UPPER", 5, "" })
            Assert.That((await Set(session, refused, "console.model")).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), $"{refused}");
        Assert.That((await Set(session, 0, "console.turns_per_day")).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));

        Assert.That((await Set(session, "gpt-next.1", "console.model")).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        Assert.That((await Set(session, 7, "console.turns_per_day")).StatusCode, Is.EqualTo(HttpStatusCode.Created));

        var all = (await Testbed.Json(await session.GetAsync($"{Lane}/queries/get-platform-settings"))).GetProperty("settings").EnumerateArray().ToList();
        var model = all.Single(s => s.GetProperty("name").GetString() == "console.model");
        var turns = all.Single(s => s.GetProperty("name").GetString() == "console.turns_per_day");
        Assert.Multiple(() =>
        {
            Assert.That(model.GetProperty("type").GetString(), Is.EqualTo("text"));
            Assert.That(model.GetProperty("value").GetString(), Is.EqualTo("gpt-next.1"));
            Assert.That(model.GetProperty("default").GetString(), Is.EqualTo("gpt-5.6-luna"));
            Assert.That(model.GetProperty("is_default").GetBoolean(), Is.False);
            Assert.That(model.GetProperty("minimum").ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(turns.GetProperty("type").GetString(), Is.EqualTo("integer"));
            Assert.That(turns.GetProperty("value").GetInt64(), Is.EqualTo(7));
        });
    }

    [Test]
    public async Task Each_setting_is_served_with_the_category_it_is_read_in()
    {
        using var session = _factory.WithAdminSession(_admin);
        var all = (await Testbed.Json(await session.GetAsync($"{Lane}/queries/get-platform-settings"))).GetProperty("settings").EnumerateArray().ToList();
        var categoryOf = all.ToDictionary(s => s.GetProperty("name").GetString()!, s => s.GetProperty("category").GetString());

        Assert.Multiple(() =>
        {
            Assert.That(categoryOf["registry.quota_bytes"], Is.EqualTo("Storage"));
            Assert.That(categoryOf["storage.url_seconds"], Is.EqualTo("Storage"));
            Assert.That(categoryOf["funding.min_top_up"], Is.EqualTo("Funding"));
            Assert.That(categoryOf["console.model"], Is.EqualTo("Console"));
            Assert.That(categoryOf["jobs.allowed_sites"], Is.EqualTo("Jobs"));
            Assert.That(categoryOf["price.small.datacenter.base"], Is.EqualTo("Prices"));
            Assert.That(categoryOf["price.fleet_return_multiplier"], Is.EqualTo("Prices"));
            Assert.That(categoryOf.Values, Has.None.EqualTo("General"), "a new setting's first name part is given a category");
        });
    }

    [Test]
    public async Task An_account_neither_reads_nor_sets_the_platforms_settings()
    {
        var person = Guid.NewGuid().ToString();
        using var agent = _factory.WithKey(await Testbed.KeyFor(_factory, person));
        Assert.That((await agent.GetAsync($"{Lane}/queries/get-platform-settings")).StatusCode, Is.AnyOf(HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden));
        Assert.That((await agent.GetAsync($"/api/best/tenants/{person}/queries/get-platform-settings")).StatusCode, Is.Not.EqualTo(HttpStatusCode.OK));
        var sent = await agent.PostAsync($"/api/best/tenants/{person}/commands", Testbed.Envelope("set-platform-setting", "SetPlatformSetting", new { AdminId = person, Name = Quota, Value = "1073741824" }));
        Assert.That(sent.StatusCode, Is.Not.EqualTo(HttpStatusCode.Created));
        Assert.That(_factory.Accounting.Sent.Where(r => r.DataSchema!.ToString() == "set-platform-setting/1.0"), Is.Empty);
    }
}
