using System.Net;
using System.Text.Json;
using Windlet.Services.Platform;

namespace Windlet.Tests;

/// <summary>
/// The menu's offers and filters set by an administrator (behavioralstate/spec#257): set-offers takes each list whole, checks the menu it
/// makes (an alias on two offers, a filter that accepts no offer), and records it as two platform settings; get-menu answers it at once,
/// get-offers gives the device names and the cards no offer names, and a node's page says which offer each card sells as. An order already
/// queued keeps the offers and prices it was taken with.
/// </summary>
[TestFixture]
public class SetOffersTests
{
    private const string Lane = "/api/best/tenants/platform-001";
    private const long GiB = Menu.GiB;
    private const string Unnamed = "NVIDIA RTX PRO 6000 Blackwell Workstation Edition";
    private WindletServerFactory _factory = null!;
    private HttpClient _admin = null!;
    private Menu _menu = null!;

    [SetUp]
    public void SetUp()
    {
        _factory = new WindletServerFactory();
        _admin = _factory.WithAdminSession(Guid.NewGuid().ToString());
        _menu = Menu.Load(Testbed.MenuPath());
    }

    [TearDown]
    public void TearDown()
    {
        _admin.Dispose();
        _factory.Dispose();
    }

    private static object Wire(Offer o) => new
    {
        o.Id, o.Model, Description = o.Description ?? "", o.DeviceNames, o.MemoryBytes, ComputeApi = o.Compute.Api, ComputeVersion = o.Compute.Version ?? "12",
        HostMemoryBytes = o.HostMemoryBytes ?? 0, DiskBytes = o.DiskBytes ?? 0, o.PricePerSecond
    };

    private static object Wire(Filter f) => new
    {
        f.Id, Description = f.Description ?? "", f.MemoryBytes, ComputeApi = f.Compute.Api, ComputeVersion = f.Compute.Version ?? "12", HostMemoryBytes = f.HostMemoryBytes ?? 0, DiskBytes = f.DiskBytes ?? 0
    };

    private Offer Pro6000 => new("rtx-pro-6000", "RTX PRO 6000", "96 GB on Blackwell.", [Unnamed], 96 * GiB, new Compute("cuda", "12.8"), 64 * GiB, 200 * GiB, 0.0005);

    private Task<HttpResponseMessage> SetOffers(object data) =>
        _admin.PostAsync($"{Lane}/commands", Testbed.Envelope("set-offers", "SetOffers", data));

    private async Task<JsonElement> Read(HttpClient client, string path)
    {
        var response = await client.GetAsync(path);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), await response.Content.ReadAsStringAsync());
        return await Testbed.Json(response);
    }

    [Test]
    public async Task An_offer_added_through_set_offers_alone_is_what_get_menu_and_get_offers_answer()
    {
        var set = await SetOffers(new { Offers = _menu.Offers.Select(Wire).Append(Wire(Pro6000)).ToArray() });
        Assert.That(set.StatusCode, Is.EqualTo(HttpStatusCode.Created), await set.Content.ReadAsStringAsync());

        var menu = await Read(_factory.CreateClient(), "/api/best/public/queries/get-menu");
        var offer = menu.GetProperty("offers").EnumerateArray().Single(o => o.GetProperty("id").GetString() == "rtx-pro-6000");
        var offers = await Read(_admin, $"{Lane}/queries/get-offers");
        var held = offers.GetProperty("offers").EnumerateArray().Single(o => o.GetProperty("id").GetString() == "rtx-pro-6000");
        Assert.Multiple(() =>
        {
            Assert.That((offer.GetProperty("model").GetString(), offer.GetProperty("price_per_second").GetDouble()), Is.EqualTo(("RTX PRO 6000", 0.0005)));
            Assert.That(offer.TryGetProperty("device_names", out _), Is.False, "get-menu never serves a device name");
            Assert.That(held.GetProperty("device_names").EnumerateArray().Select(n => n.GetString()), Is.EqualTo(new[] { Unnamed }));
            Assert.That(offers.GetProperty("offers_set").GetProperty("set_at").ValueKind, Is.EqualTo(JsonValueKind.String));
            Assert.That(offers.GetProperty("filters_set").ValueKind, Is.EqualTo(JsonValueKind.Null), "the filters are still menu.json's");
            Assert.That(menu.GetProperty("filters").EnumerateArray().Single(f => f.GetProperty("id").GetString() == "cuda-80gb").GetProperty("offers").EnumerateArray().Select(o => o.GetString()),
                Does.Contain("rtx-pro-6000"), "a filter accepts the new offer that meets its floors");
        });
    }

    [Test]
    public async Task A_device_name_on_two_offers_and_a_filter_that_accepts_no_offer_are_refused_and_change_nothing()
    {
        var twice = _menu.Offers.Select(Wire).Append(Wire(Pro6000 with { DeviceNames = ["NVIDIA GeForce RTX 4090"] })).ToArray();
        var refused = await SetOffers(new { Offers = twice });
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await refused.Content.ReadAsStringAsync(), Does.Contain("NVIDIA GeForce RTX 4090").And.Contain("rtx-4090").And.Contain("rtx-pro-6000"));

        var empty = await SetOffers(new { Filters = _menu.Filters.Select(Wire).Append(Wire(new Filter("cuda-200gb", null, 200 * GiB, new Compute("cuda", "12"), null, null))).ToArray() });
        Assert.That(empty.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await empty.Content.ReadAsStringAsync(), Does.Contain("cuda-200gb").And.Contain("accepts no offer"));

        var dropped = await SetOffers(new { Offers = _menu.Offers.Where(o => o.Id != "a100-80gb").Select(Wire).ToArray() });
        Assert.That(dropped.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "cuda-80gb would accept no offer without the A100");

        var offers = await Read(_admin, $"{Lane}/queries/get-offers");
        Assert.That(offers.GetProperty("offers_set").ValueKind, Is.EqualTo(JsonValueKind.Null), "nothing was recorded");
    }

    [Test]
    public async Task Both_lists_sent_a_filter_that_accepts_no_offer_is_refused_naming_Filters_and_a_size_past_the_largest_naming_its_field()
    {
        var accepting = await SetOffers(new
        {
            Offers = _menu.Offers.Select(Wire).ToArray(),
            Filters = _menu.Filters.Select(Wire).Append(Wire(new Filter("cuda-200gb", null, 200 * GiB, new Compute("cuda", "12"), null, null))).ToArray()
        });
        var said = await accepting.Content.ReadAsStringAsync();
        Assert.That(accepting.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(said, Does.Contain("Filters: the menu would not hold").And.Not.Contain("Offers: the menu would not hold"), said);

        var twice = await SetOffers(new { Offers = _menu.Offers.Select(Wire).ToArray(), Filters = _menu.Filters.Select(Wire).Append(Wire(_menu.Filters[0])).ToArray() });
        var repeated = await twice.Content.ReadAsStringAsync();
        Assert.That(twice.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(repeated, Does.Contain("Filters: the menu would not hold").And.Contain("\"field\":\"Filters\""), repeated);

        var clash = await SetOffers(new { Offers = _menu.Offers.Select(Wire).ToArray(), Filters = _menu.Filters.Select(Wire).Append(Wire(_menu.Filters[0] with { Id = "rtx-3090" })).ToArray() });
        var both = await clash.Content.ReadAsStringAsync();
        Assert.That(clash.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(both, Does.Contain("Offers and Filters: the menu would not hold").And.Contain("\"fields\":[\"Offers\",\"Filters\"]"), both);

        var huge = _menu.Offers.Select(o => o.Id == "rtx-3090" ? Huge(Wire(o)) : Wire(o)).ToArray();
        var past = await SetOffers(new { Offers = huge });
        var told = await past.Content.ReadAsStringAsync();
        Assert.That(past.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), told);
        Assert.That(told, Does.Contain("MemoryBytes"), told);

        var offers = await Read(_admin, $"{Lane}/queries/get-offers");
        Assert.That(offers.GetProperty("offers_set").ValueKind, Is.EqualTo(JsonValueKind.Null), "nothing was recorded");
    }

    private static object Huge(object offer)
    {
        var wire = JsonSerializer.SerializeToNode(offer)!.AsObject();
        wire["MemoryBytes"] = System.Text.Json.Nodes.JsonValue.Create(1e30);
        return wire;
    }

    [Test]
    public async Task An_account_cannot_set_the_menu()
    {
        var person = Guid.NewGuid().ToString();
        using var agent = _factory.WithKey(await Testbed.KeyFor(_factory, person));
        var refused = await agent.PostAsync($"/api/best/tenants/{person}/commands", Testbed.Envelope("set-offers", "SetOffers", new { Offers = _menu.Offers.Select(Wire).ToArray() }));

        Assert.That((int)refused.StatusCode, Is.AnyOf(400, 403, 404));
    }

    [Test]
    public async Task An_offer_whose_disk_falls_under_a_filters_is_named_in_the_answer_and_one_that_stays_in_names_none()
    {
        var lowered = await SetOffers(new { Offers = _menu.Offers.Select(o => Wire(o.Id == "rtx-5090" ? o with { DiskBytes = 60 * GiB } : o)).ToArray() });
        var body = await lowered.Content.ReadAsStringAsync();
        Assert.That(lowered.StatusCode, Is.EqualTo(HttpStatusCode.Created), body);
        var answer = JsonDocument.Parse(body).RootElement.GetProperty("answer");
        Assert.That(answer.GetProperty("dropped").EnumerateArray().Select(d => (d.GetProperty("offer").GetString(), d.GetProperty("filter").GetString())),
            Is.EqualTo(new[] { ("rtx-5090", "cuda-32gb") }), "cuda-32gb asks 80 GiB of disk, so the 60 GiB RTX 5090 left it; cuda-24gb's 50 GiB still takes it");
        Assert.That(answer.GetProperty("note").GetString(), Does.Contain("rtx-5090 from cuda-32gb"));

        var menu = await Read(_factory.CreateClient(), "/api/best/public/queries/get-menu");
        Assert.That(menu.GetProperty("filters").EnumerateArray().Single(f => f.GetProperty("id").GetString() == "cuda-32gb").GetProperty("offers").EnumerateArray().Select(o => o.GetString()),
            Does.Not.Contain("rtx-5090"), "the change holds: naming it refuses nothing");

        var both = await SetOffers(new { Filters = _menu.Filters.Select(f => Wire(f.Id == "cuda-32gb" ? f with { DiskBytes = 60 * GiB } : f)).ToArray() });
        var again = await both.Content.ReadAsStringAsync();
        Assert.That(both.StatusCode, Is.EqualTo(HttpStatusCode.Created), again);
        Assert.That(JsonDocument.Parse(again).RootElement.GetProperty("answer").GetProperty("dropped").GetArrayLength(), Is.Zero, "a filter lowered to take it back drops nothing");
    }

    [Test]
    public async Task A_menu_not_confirmed_in_time_names_the_offers_it_takes_out_of_a_filter_since_sending_it_again_will_not()
    {
        _factory.Accounting.Applies = false;
        var lowered = await SetOffers(new { Offers = _menu.Offers.Select(o => Wire(o.Id == "rtx-5090" ? o with { DiskBytes = 60 * GiB } : o)).ToArray() });
        Assert.That(lowered.StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable));
        Assert.That(await lowered.Content.ReadAsStringAsync(), Does.Contain("not confirmed yet").And.Contain("rtx-5090 from cuda-32gb"));
    }

    [Test]
    public async Task An_offer_removed_is_not_named_as_dropped()
    {
        var set = await SetOffers(new { Offers = _menu.Offers.Where(o => o.Id != "rtx-3090").Select(Wire).ToArray() });
        var body = await set.Content.ReadAsStringAsync();
        Assert.That(set.StatusCode, Is.EqualTo(HttpStatusCode.Created), body);
        Assert.That(JsonDocument.Parse(body).RootElement.GetProperty("answer").GetProperty("dropped").GetArrayLength(), Is.Zero, "removing an offer was the change asked");
    }

    [Test]
    public async Task A_price_set_after_orders_were_queued_leaves_their_accepted_prices_and_prices_the_next()
    {
        var person = Guid.NewGuid().ToString();
        using var agent = _factory.WithKey(await Testbed.KeyFor(_factory, person));
        async Task<string> Order(object what)
        {
            var id = Guid.NewGuid().ToString();
            var data = JsonSerializer.SerializeToNode(what)!.AsObject();
            data["CorrelationId"] = id; data["TenantId"] = person; data["Image"] = "ghcr.io/example/train:1.2";
            var taken = await agent.PostAsync($"/api/best/tenants/{person}/commands", Testbed.Envelope("run-job", "RunJob", data));
            Assert.That(taken.StatusCode, Is.EqualTo(HttpStatusCode.Created), await taken.Content.ReadAsStringAsync());
            return id;
        }
        async Task<JsonElement> Receipt(string id) =>
            (await Read(agent, $"/api/best/tenants/{person}/queries/get-orders")).GetProperty("orders").EnumerateArray().Single(o => o.GetProperty("order").GetString() == id).GetProperty("receipt");

        var byOffer = await Order(new { Offer = "rtx-3090" });
        var byFilter = await Order(new { Filter = "cuda-24gb" });
        var before = (await Receipt(byOffer)).GetRawText();
        var filterBefore = (await Receipt(byFilter)).GetRawText();

        var dearer = _menu.Offers.Select(o => Wire(o.Id == "rtx-3090" ? o with { PricePerSecond = 0.0001 } : o)).ToArray();
        var set = await SetOffers(new { Offers = dearer });
        Assert.That(set.StatusCode, Is.EqualTo(HttpStatusCode.Created), await set.Content.ReadAsStringAsync());

        var after = await Order(new { Offer = "rtx-3090" });
        Assert.Multiple(async () =>
        {
            Assert.That((await Receipt(byOffer)).GetRawText(), Is.EqualTo(before));
            Assert.That((await Receipt(byFilter)).GetRawText(), Is.EqualTo(filterBefore));
            Assert.That((await Receipt(after)).GetProperty("price_per_second").GetDouble(), Is.EqualTo(0.0001), "the next order takes the price as set");
        });
    }

    [Test]
    public async Task A_card_no_offer_names_is_unsold_and_sells_as_nothing_until_its_name_is_added_to_an_offer()
    {
        var host = Guid.NewGuid().ToString();
        var (key, node, _) = await Testbed.NodeKeyFor(_factory, host, "lab-pro");
        using var client = _factory.WithKey(key);
        var card = new
        {
            id = "GPU-pro", vendor = "nvidia", name = Unnamed, memory = new { total_bytes = 96 * GiB, free_bytes = 96 * GiB },
            compute = new[] { new { api = "cuda", version = "13.0" } }, availability = new { state = "free" }
        };
        var sent = await client.PostAsync($"/api/best/tenants/{host}/commands", Testbed.Envelope("report-readings", "ReportReadings",
            new { TenantId = host, Node = node, Driver = "580.95", Contract = 2, Devices = new[] { card }, HostMemoryBytes = 200 * GiB, FreeDiskBytes = 500 * GiB }));
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), await sent.Content.ReadAsStringAsync());
        _factory.Market.Up(host, node);

        using var owner = _factory.WithKey(await Testbed.KeyFor(_factory, host));
        async Task<string?> SellsAs() => (await Read(owner, $"/api/best/tenants/{host}/queries/get-node?node={node}")).GetProperty("node").GetProperty("sizes").EnumerateArray().Single() is var d
            && d.GetProperty("device_name").GetString() == Unnamed ? d.GetProperty("offer").GetString() : "the card's name is missing";

        Assert.That(await SellsAs(), Is.Null, "sells as nothing");
        var unsold = (await Read(_admin, $"{Lane}/queries/get-offers")).GetProperty("unsold").EnumerateArray().Select(u => (u.GetProperty("device_name").GetString(), u.GetProperty("cards").GetInt32()));
        Assert.That(unsold, Does.Contain((Unnamed, 1)));

        var a100 = _menu.Offers.Single(o => o.Id == "a100-80gb");
        var set = await SetOffers(new { Offers = _menu.Offers.Select(o => Wire(o.Id == a100.Id ? o with { DeviceNames = [.. o.DeviceNames, Unnamed] } : o)).ToArray() });
        Assert.That(set.StatusCode, Is.EqualTo(HttpStatusCode.Created), await set.Content.ReadAsStringAsync());

        Assert.That(await SellsAs(), Is.EqualTo("a100-80gb"));
        Assert.That((await Read(_admin, $"{Lane}/queries/get-offers")).GetProperty("unsold").GetArrayLength(), Is.Zero);
    }

    [Test]
    public async Task An_offers_cards_and_the_unsold_count_only_nodes_the_market_can_place_on_not_a_closed_or_a_lost_one()
    {
        var host = Guid.NewGuid().ToString();
        var a100 = _menu.Offers.Single(o => o.Id == "a100-80gb");
        object Card(string id, string name, long memory) => new
        {
            id, vendor = "nvidia", name, memory = new { total_bytes = memory, free_bytes = memory },
            compute = new[] { new { api = "cuda", version = "13.0" } }, availability = new { state = "free" }
        };
        async Task<string> Up(string label)
        {
            var (key, node, _) = await Testbed.NodeKeyFor(_factory, host, label);
            using var client = _factory.WithKey(key);
            var sent = await client.PostAsync($"/api/best/tenants/{host}/commands", Testbed.Envelope("report-readings", "ReportReadings", new
            {
                TenantId = host, Node = node, Driver = "580.95", Contract = 2,
                Devices = new[] { Card($"GPU-{label}-a", a100.DeviceNames[0], 80 * GiB), Card($"GPU-{label}-b", Unnamed, 96 * GiB) },
                HostMemoryBytes = 400 * GiB, FreeDiskBytes = 500 * GiB
            }));
            Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), await sent.Content.ReadAsStringAsync());
            _factory.Market.Up(host, node);
            return node;
        }
        async Task<(int Offer, int Unsold)> Counts()
        {
            var offers = await Read(_admin, $"{Lane}/queries/get-offers");
            return (offers.GetProperty("offers").EnumerateArray().Single(o => o.GetProperty("id").GetString() == a100.Id).GetProperty("cards").GetInt32(),
                offers.GetProperty("unsold").EnumerateArray().Where(u => u.GetProperty("device_name").GetString() == Unnamed).Sum(u => u.GetProperty("cards").GetInt32()));
        }

        await Up("lab-open");
        var closing = await Up("lab-closed");
        var losing = await Up("lab-lost");
        Assert.That(await Counts(), Is.EqualTo((3, 3)), "three nodes open and up");

        Assert.That((await _admin.PostAsync($"{Lane}/commands", Testbed.Envelope("close-node", "CloseNode", new { TenantId = host, Node = closing }))).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        _factory.Market.Lose(host, losing);

        Assert.That(await Counts(), Is.EqualTo((1, 1)), "a closed node and a lost one hold no card the market can place on");
    }
}
