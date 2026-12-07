using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Windlet.Contracts;
using Windlet.Services.Platform;

namespace Windlet.Tests;

/// <summary>
/// An account's own value of a platform setting (Windlet.Ui#47 decision 8): an administrator gives one account its own registry quota
/// with set-account-setting, get-registry serves it to that account alone, and default gives it the platform's again.
/// </summary>
[TestFixture]
public class AccountSettingsTests
{
    private const string Lane = "/api/best/tenants/platform-001";
    private const string Quota = PlatformSettings.RegistryQuotaBytes;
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

    private static Task<HttpResponseMessage> Give(HttpClient client, string account, string name, object value) =>
        client.PostAsync($"{Lane}/commands", Testbed.Envelope("set-account-setting", "SetAccountSetting", new { TenantId = account, Name = name, Value = value }));

    private static async Task Created(Task<HttpResponseMessage> sent)
    {
        var answer = await sent;
        Assert.That(answer.StatusCode, Is.EqualTo(HttpStatusCode.Created), await answer.Content.ReadAsStringAsync());
    }

    private static async Task<long> RegistryQuota(HttpClient agent, string account)
    {
        var read = await agent.GetAsync($"/api/best/tenants/{account}/queries/get-registry");
        Assert.That(read.StatusCode, Is.EqualTo(HttpStatusCode.OK), await read.Content.ReadAsStringAsync());
        return (await Testbed.Json(read)).GetProperty("quota_bytes").GetInt64();
    }

    private static async Task<JsonElement> Setting(HttpClient client, string account)
    {
        var read = await client.GetAsync($"{Lane}/queries/get-account-settings?account={account}");
        Assert.That(read.StatusCode, Is.EqualTo(HttpStatusCode.OK), await read.Content.ReadAsStringAsync());
        return (await Testbed.Json(read)).GetProperty("settings").EnumerateArray().Single(s => s.GetProperty("name").GetString() == Quota);
    }

    [Test]
    public void The_schemas_Name_takes_every_setting_an_account_may_hold_its_own_value_of_and_no_other()
    {
        var schema = JsonNode.Parse(File.ReadAllText(Path.Combine(Testbed.SchemasDir(), "set-account-setting", "1.0", "schema.json")))!;
        var names = schema["properties"]!["Name"]!["enum"]!.AsArray().Select(n => n!.GetValue<string>());
        Assert.That(names, Is.EquivalentTo(PlatformSettings.AccountOwn.Select(d => d.Name)));
        Assert.That(PlatformSettings.AccountOwn.Select(d => d.Name), Is.All.Not.StartWith("price."), "no price is an account's own setting (Windlet.Ui#234)");
    }

    [Test]
    public async Task An_administrator_gives_one_account_its_own_registry_quota_and_get_registry_serves_it_to_that_account_alone()
    {
        var (client, other) = (Guid.NewGuid().ToString(), Guid.NewGuid().ToString());
        using var clientAgent = _factory.WithKey(await Testbed.KeyFor(_factory, client));
        using var otherAgent = _factory.WithKey(await Testbed.KeyFor(_factory, other));
        using var session = _factory.WithAdminSession(_admin);
        Assert.That(await RegistryQuota(clientAgent, client), Is.EqualTo(50 * GiB), "the platform's default");

        await Created(Give(session, client, Quota, 100 * GiB));
        Assert.That(await RegistryQuota(clientAgent, client), Is.EqualTo(100 * GiB));
        Assert.That(await RegistryQuota(otherAgent, other), Is.EqualTo(50 * GiB), "every other account keeps the platform's");
        var held = await Setting(session, client);
        Assert.Multiple(() =>
        {
            Assert.That(held.GetProperty("global").GetInt64(), Is.EqualTo(50 * GiB));
            Assert.That(held.GetProperty("override").GetInt64(), Is.EqualTo(100 * GiB));
            Assert.That(held.GetProperty("value").GetInt64(), Is.EqualTo(100 * GiB));
            Assert.That(held.GetProperty("set_by_self").GetBoolean(), Is.True);
            Assert.That(held.GetProperty("set_by").GetString(), Is.EqualTo(_admin));
        });

        var platform = await session.PostAsync($"{Lane}/commands", Testbed.Envelope("set-platform-setting", "SetPlatformSetting", new { Name = Quota, Value = 20 * GiB }));
        Assert.That(platform.StatusCode, Is.EqualTo(HttpStatusCode.Created), await platform.Content.ReadAsStringAsync());
        Assert.That((await RegistryQuota(clientAgent, client), await RegistryQuota(otherAgent, other)), Is.EqualTo((100 * GiB, 20 * GiB)),
            "the platform's value moves every account but the one that holds its own");

        await Created(Give(session, client, Quota, "default"));
        Assert.That(await RegistryQuota(clientAgent, client), Is.EqualTo(20 * GiB), "default: the platform's again");
        var ended = await Setting(session, client);
        Assert.That((ended.GetProperty("override").ValueKind, ended.GetProperty("set_by").ValueKind), Is.EqualTo((JsonValueKind.Null, JsonValueKind.Null)));
    }

    [Test]
    public async Task Ending_a_value_the_account_does_not_hold_is_answered_and_is_no_fact()
    {
        var person = Guid.NewGuid().ToString();
        await Testbed.KeyFor(_factory, person);
        using var session = _factory.WithAdminSession(_admin);
        await Created(Give(session, person, Quota, "default"));
        var settings = await _factory.Services.GetRequiredService<IAccountStore>().TryGetTenantSettingsAsync(person);
        Assert.That(settings.Item2.Select(s => s.Name), Does.Not.Contain(Quota));
    }

    [Test]
    public async Task A_value_is_refused_in_words_for_an_unknown_account_a_setting_no_account_holds_or_a_value_out_of_bounds()
    {
        var person = Guid.NewGuid().ToString();
        await Testbed.KeyFor(_factory, person);
        using var session = _factory.WithAdminSession(_admin);

        var unknown = await Give(session, "no-such-account", Quota, 100 * GiB);
        Assert.That(unknown.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await unknown.Content.ReadAsStringAsync(), Does.Contain("TenantId"));

        var price = await Give(session, person, "price.small.datacenter.base", 1);
        Assert.That(price.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "no price is an account's own setting (Windlet.Ui#234)");
        Assert.That(await price.Content.ReadAsStringAsync(), Does.Contain("Name"));

        var high = await Give(session, person, Quota, 11L * 1024 * GiB);
        Assert.That(high.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await high.Content.ReadAsStringAsync(), Does.Contain("Value").And.Contain("default"));

        var read = await session.GetAsync($"{Lane}/queries/get-account-settings?account=no-such-account");
        Assert.That(read.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await read.Content.ReadAsStringAsync(), Does.Contain("account"));

        var fleet = await Give(session, "fleet-001", Quota, 100 * GiB);
        Assert.That(fleet.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "the fleet's account rents nothing");
        Assert.That(await fleet.Content.ReadAsStringAsync(), Does.Contain("TenantId").And.Contain("set-platform-setting"));
        var fleetRead = await session.GetAsync($"{Lane}/queries/get-account-settings?account=fleet-001");
        Assert.That(fleetRead.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "the reader stands in an open account for the fleet, so it is refused by its id");
        Assert.That(await fleetRead.Content.ReadAsStringAsync(), Does.Contain("get-platform-settings"));
    }

    [Test]
    public async Task Get_platform_settings_says_which_settings_one_account_can_hold_its_own_value_of()
    {
        using var session = _factory.WithAdminSession(_admin);
        var read = await session.GetAsync($"{Lane}/queries/get-platform-settings");
        Assert.That(read.StatusCode, Is.EqualTo(HttpStatusCode.OK), await read.Content.ReadAsStringAsync());
        var settings = (await Testbed.Json(read)).GetProperty("settings").EnumerateArray().ToDictionary(s => s.GetProperty("name").GetString()!, s => s.GetProperty("description").GetString()!);
        Assert.That(settings[Quota], Does.Contain(PlatformSettings.OwnValueHeld), "whoever moves it learns it moves not every account");
        Assert.That(settings[PlatformSettings.StorageQuotaBytes], Does.Not.Contain(PlatformSettings.OwnValueHeld));
    }

    [Test]
    public async Task An_account_cannot_give_itself_a_quota_nor_read_the_administrators_view()
    {
        var person = Guid.NewGuid().ToString();
        using var agent = _factory.WithKey(await Testbed.KeyFor(_factory, person));

        var own = await agent.PostAsync($"/api/best/tenants/{person}/commands", Testbed.Envelope("set-setting", "SetSetting", new { TenantId = person, Name = Quota, Value = (100 * GiB).ToString() }));
        Assert.That(own.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), await own.Content.ReadAsStringAsync());
        var admins = await agent.PostAsync($"/api/best/tenants/{person}/commands", Testbed.Envelope("set-account-setting", "SetAccountSetting", new { TenantId = person, Name = Quota, Value = 100 * GiB }));
        Assert.That(admins.StatusCode, Is.AnyOf(HttpStatusCode.BadRequest, HttpStatusCode.Forbidden, HttpStatusCode.NotFound), await admins.Content.ReadAsStringAsync());
        var read = await agent.GetAsync($"/api/best/tenants/{person}/queries/get-account-settings?account={person}");
        Assert.That(read.StatusCode, Is.AnyOf(HttpStatusCode.BadRequest, HttpStatusCode.Forbidden, HttpStatusCode.NotFound));
        Assert.That(await RegistryQuota(agent, person), Is.EqualTo(50 * GiB));
    }
}
