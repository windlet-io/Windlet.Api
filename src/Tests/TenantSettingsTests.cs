using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Windlet.Tests;

/// <summary>
/// An account's own settings on its own lane (Windlet.Ui#47 decision 9): its agent reads every setting with its values and default,
/// sets one, and reads it back. Automatic node upgrades (Windlet.Ui#34) are the first.
/// </summary>
[TestFixture]
public class TenantSettingsTests
{
    private const string Upgrades = "node.upgrades";
    private WindletServerFactory _factory = null!;
    private string _person = null!;

    [SetUp]
    public void SetUp()
    {
        _person = Guid.NewGuid().ToString();
        _factory = new WindletServerFactory();
    }

    [TearDown]
    public void TearDown() => _factory.Dispose();

    private async Task<HttpClient> Agent(string? person = null) => _factory.WithKey(await Testbed.KeyFor(_factory, person ?? _person));

    private Task<HttpResponseMessage> Set(HttpClient client, object value, string name = Upgrades, string? tenant = null) =>
        client.PostAsync($"/api/best/tenants/{tenant ?? _person}/commands",
            Testbed.Envelope("set-setting", "SetSetting", new { TenantId = tenant ?? _person, Name = name, Value = value }));

    private async Task<JsonElement> Setting(HttpClient client, string? tenant = null)
    {
        var read = await client.GetAsync($"/api/best/tenants/{tenant ?? _person}/queries/get-settings");
        Assert.That(read.StatusCode, Is.EqualTo(HttpStatusCode.OK), await read.Content.ReadAsStringAsync());
        return (await Testbed.Json(read)).GetProperty("settings").EnumerateArray().Single(s => s.GetProperty("name").GetString() == Upgrades);
    }

    [Test]
    public async Task A_setting_never_set_holds_its_default_and_says_the_values_it_takes()
    {
        using var agent = await Agent();
        var upgrades = await Setting(agent);
        Assert.Multiple(() =>
        {
            Assert.That(upgrades.GetProperty("value").GetString(), Is.EqualTo("manual"));
            Assert.That(upgrades.GetProperty("default").GetString(), Is.EqualTo("manual"));
            Assert.That(upgrades.GetProperty("values").EnumerateArray().Select(v => v.GetString()), Is.EqualTo(new[] { "manual", "automatic" }));
            Assert.That(upgrades.GetProperty("is_default").GetBoolean(), Is.True);
            Assert.That(upgrades.GetProperty("set_by").ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(upgrades.GetProperty("description").GetString(), Does.Contain("install.sh"));
        });
    }

    [Test]
    public async Task The_accounts_agent_opts_into_automatic_upgrades_and_reads_it_back_and_another_account_keeps_its_own()
    {
        using var agent = await Agent();
        var set = await Set(agent, "automatic");
        Assert.That(set.StatusCode, Is.EqualTo(HttpStatusCode.Created), await set.Content.ReadAsStringAsync());

        var upgrades = await Setting(agent);
        Assert.Multiple(() =>
        {
            Assert.That(upgrades.GetProperty("value").GetString(), Is.EqualTo("automatic"));
            Assert.That(upgrades.GetProperty("is_default").GetBoolean(), Is.False);
            Assert.That(upgrades.GetProperty("set_by").GetString(), Is.EqualTo(_person));
            Assert.That(upgrades.GetProperty("set_at").ValueKind, Is.EqualTo(JsonValueKind.String));
        });

        var other = Guid.NewGuid().ToString();
        using var otherAgent = await Agent(other);
        Assert.That((await Setting(otherAgent, other)).GetProperty("value").GetString(), Is.EqualTo("manual"));

        var back = await Set(agent, "manual");
        Assert.That(back.StatusCode, Is.EqualTo(HttpStatusCode.Created), await back.Content.ReadAsStringAsync());
        Assert.That((await Setting(agent)).GetProperty("value").GetString(), Is.EqualTo("manual"));
    }

    [Test]
    public async Task Setting_the_default_is_answered_only_once_get_settings_reads_it_as_set()
    {
        using var agent = await Agent();
        _factory.Accounting.Applies = false;
        var held = await Set(agent, "manual");
        Assert.That(held.StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable), "the default is not the account's choice until the fact shows");

        _factory.Accounting.Deliver();
        var upgrades = await Setting(agent);
        Assert.That((upgrades.GetProperty("value").GetString(), upgrades.GetProperty("is_default").GetBoolean()), Is.EqualTo(("manual", false)));
    }

    [Test]
    public async Task A_value_the_setting_does_not_take_is_a_400_naming_Value_and_the_values_and_nothing_is_sent()
    {
        using var agent = await Agent();
        foreach (var value in new object[] { "auto", "Automatic", 1, true })
        {
            var refused = await Set(agent, value);
            Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), $"{value}");
            var body = await refused.Content.ReadAsStringAsync();
            Assert.That(body, Does.Contain("Value"), $"{value}");
        }
        var named = await Set(agent, "auto");
        Assert.That(await named.Content.ReadAsStringAsync(), Does.Contain("manual, automatic"));
        Assert.That(_factory.Accounting.Sent.Where(r => r.DataSchema!.ToString() == "set-setting/1.0"), Is.Empty);
        Assert.That((await Setting(agent)).GetProperty("is_default").GetBoolean(), Is.True);
    }

    [Test]
    public async Task Another_accounts_settings_are_neither_read_nor_set()
    {
        var other = Guid.NewGuid().ToString();
        using var otherAgent = await Agent(other);
        using var agent = await Agent();
        var read = await agent.GetAsync($"/api/best/tenants/{other}/queries/get-settings");
        Assert.That(read.StatusCode, Is.AnyOf(HttpStatusCode.Forbidden, HttpStatusCode.Unauthorized, HttpStatusCode.NotFound));
        var set = await Set(agent, "automatic", tenant: other);
        Assert.That(set.StatusCode, Is.AnyOf(HttpStatusCode.Forbidden, HttpStatusCode.Unauthorized, HttpStatusCode.NotFound));
        Assert.That((await Setting(otherAgent, other)).GetProperty("value").GetString(), Is.EqualTo("manual"));
    }

    [Test]
    public void The_schemas_Name_takes_every_setting_of_the_catalogue_and_no_other()
    {
        var schema = JsonNode.Parse(File.ReadAllText(Path.Combine(Testbed.SchemasDir(), "set-setting", "1.0", "schema.json")))!;
        var names = schema["properties"]!["Name"]!["enum"]!.AsArray().Select(n => n!.GetValue<string>());
        Assert.That(names, Is.EquivalentTo(Windlet.Services.Platform.TenantSettings.All.Select(d => d.Name)), "a new setting is an entry in TenantSettings.All and in this enum");
    }
}
