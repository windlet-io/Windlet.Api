using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Windlet.Contracts;
using Windlet.Services.Platform;

namespace Windlet.Tests;

/// <summary>
/// The price's amounts (spec#201): an administrator sets each size's base and return and the fleet's return multiplier as platform
/// settings, and overrides an amount for one account. A price is base + return x multiplier, so 0 is never a free job.
/// </summary>
[TestFixture]
public class PriceAmountsTests
{
    private const string Lane = "/api/best/tenants/platform-001";
    private const string SmallBase = "price.small.datacenter.base";
    private const string SmallReturn = "price.small.datacenter.return";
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

    private static Task<HttpResponseMessage> Set(HttpClient client, string name, object value) =>
        client.PostAsync($"{Lane}/commands", Testbed.Envelope("set-platform-setting", "SetPlatformSetting", new { Name = name, Value = value }));

    private static Task<HttpResponseMessage> Override(HttpClient client, string account, string name, object value) =>
        client.PostAsync($"{Lane}/commands", Testbed.Envelope("set-account-price", "SetAccountPrice", new { TenantId = account, Name = name, Value = value }));

    private static async Task Created(Task<HttpResponseMessage> sent)
    {
        var answer = await sent;
        Assert.That(answer.StatusCode, Is.EqualTo(HttpStatusCode.Created), await answer.Content.ReadAsStringAsync());
    }

    private static async Task<double> SmallPrice(HttpClient client, string account)
    {
        var read = await client.GetAsync($"/api/best/tenants/{account}/queries/get-menu");
        Assert.That(read.StatusCode, Is.EqualTo(HttpStatusCode.OK), await read.Content.ReadAsStringAsync());
        return (await Testbed.Json(read)).GetProperty("sizes").EnumerateArray().Single(s => s.GetProperty("name").GetString() == "small").GetProperty("price_per_second").GetDouble();
    }

    private static async Task<JsonElement> Amount(HttpClient client, string account, string name)
    {
        var read = await client.GetAsync($"{Lane}/queries/get-account-prices?account={account}");
        Assert.That(read.StatusCode, Is.EqualTo(HttpStatusCode.OK), await read.Content.ReadAsStringAsync());
        return (await Testbed.Json(read)).GetProperty("amounts").EnumerateArray().Single(a => a.GetProperty("name").GetString() == name);
    }

    [Test]
    public void The_amounts_defaults_add_up_to_the_shipped_menus_price_on_both_tiers()
    {
        var menu = Menu.Load(Testbed.MenuPath());
        Assert.That(menu.Sizes, Is.Not.Empty);
        foreach (var size in menu.Sizes)
            foreach (var tier in new[] { PlatformSettings.Datacenter, PlatformSettings.Consumer })
            {
                var perHour = PlatformSettings.Find(PlatformSettings.AmountName(size.Name, tier, "base"))!.Default + PlatformSettings.Find(PlatformSettings.AmountName(size.Name, tier, "return"))!.Default;
                Assert.That(perHour / 3600.0 / 1_000_000, Is.EqualTo(size.PricePerSecond).Within(1e-12), $"{size.Name} on {tier}");
            }
    }

    [Test]
    public void The_schemas_Name_takes_every_account_price_and_no_other()
    {
        var schema = JsonNode.Parse(File.ReadAllText(Path.Combine(Testbed.SchemasDir(), "set-account-price", "1.0", "schema.json")))!;
        var names = schema["properties"]!["Name"]!["enum"]!.AsArray().Select(n => n!.GetValue<string>());
        Assert.That(names, Is.EquivalentTo(PlatformSettings.AccountPrices.Select(d => d.Name)));
    }

    [Test]
    public async Task With_no_amount_set_a_size_keeps_the_menus_price()
    {
        var person = Guid.NewGuid().ToString();
        using var agent = _factory.WithKey(await Testbed.KeyFor(_factory, person));
        Assert.That(await SmallPrice(agent, person), Is.EqualTo(0.00004).Within(1e-12));
    }

    [Test]
    public async Task The_price_is_the_base_plus_the_return_times_the_fleets_multiplier()
    {
        var person = Guid.NewGuid().ToString();
        using var agent = _factory.WithKey(await Testbed.KeyFor(_factory, person));
        using var session = _factory.WithAdminSession(_admin);
        await Created(Set(session, SmallBase, 72_000));
        await Created(Set(session, SmallReturn, 36_000));
        Assert.That(await SmallPrice(agent, person), Is.EqualTo(108_000 / 3600.0 / 1_000_000).Within(1e-12), "at 1.00");

        await Created(Set(session, PlatformSettings.FleetReturnMultiplier, 120));
        Assert.That(await SmallPrice(agent, person), Is.EqualTo((72_000 + 43_200) / 3600.0 / 1_000_000).Within(1e-12), "1.20 is a return 20% larger, not a price 20% higher");

        await Created(Set(session, PlatformSettings.FleetReturnMultiplier, 0));
        Assert.That(await SmallPrice(agent, person), Is.EqualTo(72_000 / 3600.0 / 1_000_000).Within(1e-12), "0 still pays the base");
    }

    [Test]
    public async Task A_receipt_with_extra_disk_is_the_set_price_plus_the_disk_and_without_it_the_set_price()
    {
        var person = Guid.NewGuid().ToString();
        using var agent = _factory.WithKey(await Testbed.KeyFor(_factory, person));
        using var session = _factory.WithAdminSession(_admin);
        await Created(Set(session, SmallBase, 72_000));
        var menu = Menu.Load(Testbed.MenuPath());
        var small = menu.Sizes.Single(s => s.Name == "small");
        const long TwoGiB = 2L * 1024 * 1024 * 1024;
        var price = 72_000 / 3600.0 / 1_000_000;

        async Task<double> Ordered(object order, string id)
        {
            var sent = await agent.PostAsync($"/api/best/tenants/{person}/commands", Testbed.Envelope("run-job", "RunJob", order));
            Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), await sent.Content.ReadAsStringAsync());
            var orders = await Testbed.Json(await agent.GetAsync($"/api/best/tenants/{person}/queries/get-orders"));
            return orders.GetProperty("orders").EnumerateArray().Single(o => o.GetProperty("order").GetString() == id).GetProperty("receipt").GetProperty("price_per_second").GetDouble();
        }

        var (plain, withDisk) = (Guid.NewGuid().ToString(), Guid.NewGuid().ToString());
        Assert.That(await Ordered(new { CorrelationId = plain, TenantId = person, Size = "small", Image = "ghcr.io/example/train:1.2" }, plain), Is.EqualTo(price).Within(1e-12));
        Assert.That(await Ordered(new { CorrelationId = withDisk, TenantId = person, Size = "small", Image = "ghcr.io/example/train:1.2", DiskBytes = small.DiskBytes!.Value + TwoGiB }, withDisk),
            Is.EqualTo(price + 2 * menu.ExtraDiskPricePerGibSecond!.Value).Within(1e-12));
    }

    [Test]
    public async Task A_base_of_0_is_refused_so_no_multiplier_makes_a_free_job()
    {
        using var session = _factory.WithAdminSession(_admin);
        var refused = await Set(session, SmallBase, 0);
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await refused.Content.ReadAsStringAsync(), Does.Contain("Value"));
        await Created(Set(session, SmallReturn, 0));
    }

    [Test]
    public async Task Ending_an_override_the_account_does_not_hold_is_answered_and_is_no_fact()
    {
        var person = Guid.NewGuid().ToString();
        await Testbed.KeyFor(_factory, person);
        using var session = _factory.WithAdminSession(_admin);
        await Created(Override(session, person, SmallBase, "default"));
        var settings = await _factory.Services.GetRequiredService<IAccountStore>().TryGetTenantSettingsAsync(person);
        Assert.That(settings.Item2.Select(s => s.Name), Does.Not.Contain(SmallBase));
    }

    [Test]
    public async Task Get_account_prices_refuses_the_fleet_and_an_account_that_does_not_exist_in_words()
    {
        using var session = _factory.WithAdminSession(_admin);
        foreach (var (account, word) in new[] { ("fleet-001", "get-platform-settings"), ("no-such-account", "get-fleet") })
        {
            var read = await session.GetAsync($"{Lane}/queries/get-account-prices?account={account}");
            Assert.That(read.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), account);
            Assert.That(await read.Content.ReadAsStringAsync(), Does.Contain(word));
        }
    }

    [Test]
    public async Task Get_account_prices_says_an_override_is_held_while_the_amount_applies_globally()
    {
        var person = Guid.NewGuid().ToString();
        await Testbed.KeyFor(_factory, person);
        using var session = _factory.WithAdminSession(_admin);
        Assert.That((await Amount(session, person, SmallBase)).GetProperty("description").GetString(), Does.Contain(PlatformSettings.OverrideHeld));
    }

    [Test]
    public async Task An_administrator_overrides_an_amount_for_one_account_and_ends_it()
    {
        var person = Guid.NewGuid().ToString();
        await Testbed.KeyFor(_factory, person);
        using var session = _factory.WithAdminSession(_admin);
        await Created(Set(session, "price.small.consumer.base", 50_000));

        var before = await Amount(session, person, "price.small.consumer.base");
        Assert.Multiple(() =>
        {
            Assert.That(before.GetProperty("global").GetInt64(), Is.EqualTo(50_000));
            Assert.That(before.GetProperty("override").ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(before.GetProperty("value").GetInt64(), Is.EqualTo(50_000));
        });

        await Created(Override(session, person, "price.small.consumer.base", 20_000));
        var held = await Amount(session, person, "price.small.consumer.base");
        Assert.Multiple(() =>
        {
            Assert.That(held.GetProperty("global").GetInt64(), Is.EqualTo(50_000));
            Assert.That(held.GetProperty("override").GetInt64(), Is.EqualTo(20_000));
            Assert.That(held.GetProperty("value").GetInt64(), Is.EqualTo(20_000));
            Assert.That(held.GetProperty("set_by_self").GetBoolean(), Is.True);
        });

        await Created(Override(session, person, "price.small.consumer.base", "default"));
        var ended = await Amount(session, person, "price.small.consumer.base");
        Assert.Multiple(() =>
        {
            Assert.That(ended.GetProperty("override").ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(ended.GetProperty("value").GetInt64(), Is.EqualTo(50_000));
            Assert.That(ended.GetProperty("set_by").ValueKind, Is.EqualTo(JsonValueKind.Null));
        });
    }

    [Test]
    public async Task An_override_is_refused_in_words_for_the_fleet_an_unknown_account_or_a_value_out_of_bounds()
    {
        var person = Guid.NewGuid().ToString();
        await Testbed.KeyFor(_factory, person);
        using var session = _factory.WithAdminSession(_admin);

        var fleet = await Override(session, "fleet-001", SmallBase, 1);
        Assert.That(fleet.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await fleet.Content.ReadAsStringAsync(), Does.Contain("set-platform-setting"));

        var unknown = await Override(session, "no-such-account", SmallBase, 1);
        Assert.That(unknown.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await unknown.Content.ReadAsStringAsync(), Does.Contain("TenantId"));

        var high = await Override(session, person, PlatformSettings.ReturnMultiplier, 301);
        Assert.That(high.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await high.Content.ReadAsStringAsync(), Does.Contain("Value"));
    }

    [Test]
    public async Task An_account_cannot_set_or_read_a_price_that_is_an_administrators()
    {
        var person = Guid.NewGuid().ToString();
        using var agent = _factory.WithKey(await Testbed.KeyFor(_factory, person));
        using var session = _factory.WithAdminSession(_admin);
        await Created(Override(session, person, SmallBase, 20_000));

        var own = await agent.PostAsync($"/api/best/tenants/{person}/commands", Testbed.Envelope("set-setting", "SetSetting", new { TenantId = person, Name = SmallBase, Value = "1" }));
        Assert.That(own.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), await own.Content.ReadAsStringAsync());
        var admins = await agent.PostAsync($"/api/best/tenants/{person}/commands", Testbed.Envelope("set-account-price", "SetAccountPrice", new { TenantId = person, Name = SmallBase, Value = "1" }));
        Assert.That(admins.StatusCode, Is.AnyOf(HttpStatusCode.BadRequest, HttpStatusCode.Forbidden, HttpStatusCode.NotFound), await admins.Content.ReadAsStringAsync());

        var settings = await Testbed.Json(await agent.GetAsync($"/api/best/tenants/{person}/queries/get-settings"));
        Assert.That(settings.GetProperty("settings").EnumerateArray().Select(s => s.GetProperty("name").GetString()), Does.Not.Contain(SmallBase));
        var read = await agent.GetAsync($"/api/best/tenants/{person}/queries/get-account-prices?account={person}");
        Assert.That(read.StatusCode, Is.AnyOf(HttpStatusCode.BadRequest, HttpStatusCode.Forbidden, HttpStatusCode.NotFound));
        Assert.That((await Amount(session, person, SmallBase)).GetProperty("override").GetInt64(), Is.EqualTo(20_000));
    }
}
