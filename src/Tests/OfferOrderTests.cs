using System.Net;
using System.Text.Json;
using Windlet.Services.Platform;

namespace Windlet.Tests;

/// <summary>
/// An order by an offer or a filter (behavioralstate/spec#252): run-job names an Offer, one GPU model, or a Filter, every offer meeting
/// its floors, and may set MaxPricePerSecond; the order records what it asked for and the offers it accepts at their prices when it was
/// queued, the extra disk priced on top of each. Its price, until its placement sets one, is the highest accepted. An order by size
/// reads as it did.
/// </summary>
[TestFixture]
public class OfferOrderTests
{
    private const long GiB = Menu.GiB;
    private WindletServerFactory _factory = null!;
    private HttpClient _agent = null!;
    private string _person = null!;
    private Menu _menu = null!;

    [SetUp]
    public async Task SetUp()
    {
        _factory = new WindletServerFactory();
        _person = Guid.NewGuid().ToString();
        _agent = _factory.WithKey(await Testbed.KeyFor(_factory, _person));
        _menu = Menu.Load(Testbed.MenuPath());
    }

    [TearDown]
    public void TearDown()
    {
        _agent.Dispose();
        _factory.Dispose();
    }

    private double Price(string offer) => _menu.Offers.Single(o => o.Id == offer).PricePerSecond;

    private async Task<HttpResponseMessage> Order(string id, Dictionary<string, object> fields)
    {
        var data = new Dictionary<string, object> { ["CorrelationId"] = id, ["TenantId"] = _person, ["Image"] = "ghcr.io/example/train:1.2" };
        foreach (var (k, v) in fields) data[k] = v;
        return await _agent.PostAsync($"/api/best/tenants/{_person}/commands", Testbed.Envelope("run-job", "RunJob", data));
    }

    private async Task<JsonElement> OrderView(string id) =>
        (await Testbed.Json(await _agent.GetAsync($"/api/best/tenants/{_person}/queries/get-orders"))).GetProperty("orders").EnumerateArray()
            .Single(o => o.GetProperty("order").GetString() == id);

    private static (string Offer, double Price)[] Accepted(JsonElement receipt) =>
        [.. receipt.GetProperty("accepted").EnumerateArray().Select(a => (a.GetProperty("offer").GetString()!, a.GetProperty("price_per_second").GetDouble()))];

    [Test]
    public async Task An_order_by_an_offer_accepts_that_offer_alone_at_its_price_and_names_no_size()
    {
        var id = Guid.NewGuid().ToString();
        var taken = await Order(id, new() { ["Offer"] = "rtx-4090" });
        Assert.That(taken.StatusCode, Is.EqualTo(HttpStatusCode.Created), await taken.Content.ReadAsStringAsync());

        var order = await OrderView(id);
        var receipt = order.GetProperty("receipt");
        Assert.Multiple(() =>
        {
            Assert.That((order.GetProperty("asked").GetString(), order.GetProperty("size").ValueKind), Is.EqualTo(("rtx-4090", JsonValueKind.Null)));
            Assert.That(receipt.GetProperty("asked").GetString(), Is.EqualTo("rtx-4090"));
            Assert.That(Accepted(receipt), Is.EqualTo(new[] { ("rtx-4090", Price("rtx-4090")) }));
            Assert.That(receipt.GetProperty("price_per_second").GetDouble(), Is.EqualTo(Price("rtx-4090")));
            Assert.That(receipt.GetProperty("disk_bytes").GetInt64(), Is.EqualTo(_menu.Offers.Single(o => o.Id == "rtx-4090").DiskBytes));
        });
    }

    [Test]
    public async Task An_order_by_a_filter_accepts_every_offer_meeting_its_floors_cheapest_first_with_the_highest_as_its_price()
    {
        var id = Guid.NewGuid().ToString();
        var taken = await Order(id, new() { ["Filter"] = "cuda-24gb" });
        Assert.That(taken.StatusCode, Is.EqualTo(HttpStatusCode.Created), await taken.Content.ReadAsStringAsync());

        var receipt = (await OrderView(id)).GetProperty("receipt");
        var expected = _menu.Accepts(_menu.Filters.Single(f => f.Id == "cuda-24gb")).Select(o => (o.Id, o.PricePerSecond)).ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(expected.Select(e => e.Id), Is.EqualTo(new[] { "rtx-3090", "rtx-4090", "rtx-5090", "a100-80gb" }));
            Assert.That(Accepted(receipt), Is.EqualTo(expected));
            Assert.That(receipt.GetProperty("price_per_second").GetDouble(), Is.EqualTo(Price("a100-80gb")), "what the cap holds until its placement sets a price");
        });
    }

    [Test]
    public async Task MaxPricePerSecond_drops_the_offers_above_it_and_one_below_every_offer_is_refused_naming_the_cheapest()
    {
        var id = Guid.NewGuid().ToString();
        var taken = await Order(id, new() { ["Filter"] = "cuda-24gb", ["MaxPricePerSecond"] = Price("rtx-4090") });
        Assert.That(taken.StatusCode, Is.EqualTo(HttpStatusCode.Created), await taken.Content.ReadAsStringAsync());
        var receipt = (await OrderView(id)).GetProperty("receipt");
        Assert.That(Accepted(receipt).Select(a => a.Offer), Is.EqualTo(new[] { "rtx-3090", "rtx-4090" }));
        Assert.That(receipt.GetProperty("price_per_second").GetDouble(), Is.EqualTo(Price("rtx-4090")));

        var refused = await Order(Guid.NewGuid().ToString(), new() { ["Filter"] = "cuda-24gb", ["MaxPricePerSecond"] = Price("rtx-3090") / 2 });
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await refused.Content.ReadAsStringAsync(), Does.Contain("MaxPricePerSecond").And.Contain("rtx-3090"));

        var dearOffer = await Order(Guid.NewGuid().ToString(), new() { ["Offer"] = "a100-80gb", ["MaxPricePerSecond"] = Price("rtx-5090") });
        Assert.That(dearOffer.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "an offer above the most is refused too");
    }

    [Test]
    public async Task A_disk_past_an_offers_own_is_priced_on_top_of_each_accepted_offer()
    {
        var id = Guid.NewGuid().ToString();
        var taken = await Order(id, new() { ["Filter"] = "cuda-24gb", ["DiskBytes"] = 100 * GiB });
        Assert.That(taken.StatusCode, Is.EqualTo(HttpStatusCode.Created), await taken.Content.ReadAsStringAsync());

        var receipt = (await OrderView(id)).GetProperty("receipt");
        var expected = _menu.Accepts(_menu.Filters.Single(f => f.Id == "cuda-24gb")).Select(o => (o.Id, _menu.PriceWithDisk(o.Floors, 100 * GiB))).ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(Accepted(receipt), Is.EqualTo(expected));
            Assert.That(expected.Single(e => e.Id == "a100-80gb").Item2, Is.EqualTo(Price("a100-80gb")), "the A100's own disk holds 100 GiB already");
            Assert.That(expected.Single(e => e.Id == "rtx-3090").Item2, Is.GreaterThan(Price("rtx-3090")), "50 GiB past the 3090's own");
            Assert.That(receipt.GetProperty("disk_bytes").GetInt64(), Is.EqualTo(100 * GiB));
        });
    }

    [TestCase("Offer", "rtx-9999", "Offer")]
    [TestCase("Filter", "cuda-1gb", "Filter")]
    public async Task An_offer_or_a_filter_not_on_the_menu_is_refused_listing_the_menus(string field, string name, string named)
    {
        var refused = await Order(Guid.NewGuid().ToString(), new() { [field] = name });

        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await refused.Content.ReadAsStringAsync(), Does.Contain(named).And.Contain("rtx-5090").And.Contain("cuda-32gb"));
    }

    [Test]
    public async Task An_order_naming_two_of_Offer_Filter_and_Size_or_none_is_refused_naming_Offer_and_Filter()
    {
        var both = await Order(Guid.NewGuid().ToString(), new() { ["Offer"] = "rtx-4090", ["Size"] = "small" });
        var filterAndOffer = await Order(Guid.NewGuid().ToString(), new() { ["Offer"] = "rtx-4090", ["Filter"] = "cuda-24gb" });
        var none = await Order(Guid.NewGuid().ToString(), new());

        foreach (var refused in new[] { both, filterAndOffer, none })
        {
            Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That(await refused.Content.ReadAsStringAsync(), Does.Contain("Offer").And.Contain("Filter"));
        }
    }

    [Test]
    public async Task What_an_order_accepts_and_its_prices_are_the_edges_to_write_never_the_senders()
    {
        var refused = await Order(Guid.NewGuid().ToString(), new()
        {
            ["Offer"] = "a100-80gb", ["Accepted"] = new[] { new { Offer = "a100-80gb", PricePerSecond = 0.0 } }
        });

        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "run-job's schema takes no Accepted");
    }

    [Test]
    public async Task An_order_by_size_reads_as_it_did()
    {
        var id = Guid.NewGuid().ToString();
        var taken = await Order(id, new() { ["Size"] = "small" });
        Assert.That(taken.StatusCode, Is.EqualTo(HttpStatusCode.Created), await taken.Content.ReadAsStringAsync());

        var order = await OrderView(id);
        Assert.That((order.GetProperty("size").GetString(), order.GetProperty("asked").ValueKind), Is.EqualTo(("small", JsonValueKind.Null)));
        Assert.That(order.GetProperty("receipt").EnumerateObject().Select(p => p.Name), Is.EqualTo(new[] { "size", "price_per_second", "currency", "disk_bytes" }));
    }

    [Test]
    public async Task An_order_by_a_filter_records_each_offers_model_and_device_names_for_market_pm_and_no_account_reads_a_device_name()
    {
        var id = Guid.NewGuid().ToString();
        var taken = await Order(id, new() { ["Filter"] = "cuda-24gb" });
        Assert.That(taken.StatusCode, Is.EqualTo(HttpStatusCode.Created), await taken.Content.ReadAsStringAsync());

        var sent = _factory.Market.SentOf("run-job").Single()["Accepted"]!.AsArray().Select(a => (a!["Offer"]!.GetValue<string>(), a["Model"]!.GetValue<string>(), a["DeviceNames"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray())).ToList();
        var board = await Testbed.Json(await _factory.AsPlatform().GetAsync("/api/best/tenants/platform-001/queries/get-market-board"));
        var onBoard = board.GetProperty("orders").EnumerateArray().Single(o => o.GetProperty("order").GetString() == id).GetProperty("accepted").EnumerateArray()
            .Select(a => (a.GetProperty("offer").GetString()!, a.GetProperty("device_names").EnumerateArray().Select(n => n.GetString()!).ToArray())).ToList();
        var read = (await _agent.GetStringAsync($"/api/best/tenants/{_person}/queries/get-orders")) + await _agent.GetStringAsync($"/api/best/tenants/{_person}/queries/get-order?order={id}");
        var rtx3090 = _menu.Offers.Single(o => o.Id == "rtx-3090");
        Assert.Multiple(() =>
        {
            Assert.That(sent.Single(a => a.Item1 == "rtx-3090"), Is.EqualTo(("rtx-3090", rtx3090.Model, rtx3090.DeviceNames.ToArray())));
            Assert.That(onBoard.Single(a => a.Item1 == "rtx-3090").Item2, Is.EqualTo(rtx3090.DeviceNames.ToArray()), "market-pm places it by these names");
            Assert.That(onBoard.Select(a => a.Item1), Is.EqualTo(sent.Select(a => a.Item1)));
            foreach (var name in _menu.Offers.SelectMany(o => o.DeviceNames)) Assert.That(read, Does.Not.Contain(name), "no account's view names a card");
        });
    }

    [Test]
    public async Task A_filter_order_placed_as_one_of_its_offers_reads_that_offer_and_its_price_and_is_never_placed_as_one_it_does_not_accept()
    {
        var id = Guid.NewGuid().ToString();
        Assert.That((await Order(id, new() { ["Filter"] = "cuda-24gb" })).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        var host = Guid.NewGuid().ToString();
        var (_, node, _) = await Testbed.NodeKeyFor(_factory, host, "lab-3090");
        var nodeId = _factory.Market.Node(host, node)!.Id;
        async Task<HttpResponseMessage> Place(string? offer) => await _factory.AsPlatform().PostAsync($"/api/best/tenants/{_person}/commands", Testbed.Envelope("place-job", "PlaceJob",
            new { CorrelationId = id, TenantId = _person, NodeId = nodeId, Node = node, NodeTenantId = host, Device = "gpu-0", Offer = offer }));

        Assert.That((await Place("h100-80gb")).StatusCode, Is.EqualTo(HttpStatusCode.Created), "taken, and a silent no-op in the market");
        Assert.That((await OrderView(id)).GetProperty("phase").GetString(), Is.EqualTo("queued"), "never placed as an offer it does not accept");
        Assert.That((await Place("rtx-3090")).StatusCode, Is.EqualTo(HttpStatusCode.Created));

        var receipt = (await OrderView(id)).GetProperty("receipt");
        Assert.Multiple(() =>
        {
            Assert.That(_factory.Market.SentOf("place-job").Last()["Offer"]!.GetValue<string>(), Is.EqualTo("rtx-3090"), "the edge forwards the offer");
            Assert.That((receipt.GetProperty("offer").GetString(), receipt.GetProperty("model").GetString()), Is.EqualTo(("rtx-3090", _menu.Offers.Single(o => o.Id == "rtx-3090").Model)));
            Assert.That(receipt.GetProperty("price_per_second").GetDouble(), Is.EqualTo(Price("rtx-3090")), "the price set at placement");
        });
    }

    [Test]
    public async Task A_filter_orders_cap_holds_the_highest_accepted_price_until_placed_then_its_offers_and_usage_bills_it_there_naming_no_host()
    {
        var id = Guid.NewGuid().ToString();
        Assert.That((await Order(id, new() { ["Filter"] = "cuda-24gb", ["DeadlineSeconds"] = 600 })).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        var highest = (await OrderView(id)).GetProperty("receipt").GetProperty("accepted").EnumerateArray().Max(a => a.GetProperty("price_per_second").GetDouble());
        async Task<JsonElement> Usage() => await Testbed.Json(await _agent.GetAsync($"/api/best/tenants/{_person}/queries/get-usage"));

        Assert.That((await Usage()).GetProperty("cap").GetProperty("held").GetDouble(), Is.EqualTo(Math.Round(600 * highest, 6)), "queued: the highest accepted price");

        var host = Guid.NewGuid().ToString();
        var (_, node, _) = await Testbed.NodeKeyFor(_factory, host, "lab-3090");
        var nodeId = _factory.Market.Node(host, node)!.Id;
        _factory.Market.Place(id, host, node, "gpu-0", "rtx-3090");
        Assert.That((await Usage()).GetProperty("cap").GetProperty("held").GetDouble(), Is.EqualTo(Math.Round(600 * Price("rtx-3090"), 6)), "placed: the offer's price");

        _factory.Market.Start(id);
        var usage = await Usage();
        var job = usage.GetProperty("jobs").EnumerateArray().Single(j => j.GetProperty("order").GetString() == id);
        var orders = (await Testbed.Json(await _agent.GetAsync($"/api/best/tenants/{_person}/queries/get-orders"))).GetRawText();
        Assert.Multiple(() =>
        {
            Assert.That((job.GetProperty("asked").GetString(), job.GetProperty("offer").GetString(), job.GetProperty("model").GetString()),
                Is.EqualTo(("cuda-24gb", "rtx-3090", _menu.Offers.Single(o => o.Id == "rtx-3090").Model)));
            Assert.That(job.GetProperty("intervals")[0].GetProperty("price_per_second").GetDouble(), Is.EqualTo(Price("rtx-3090")));
            Assert.That(job.GetProperty("cost").GetDouble(), Is.EqualTo(Math.Round(job.GetProperty("seconds").GetDouble() * Price("rtx-3090"), 6)).Within(0.000001));
            foreach (var named in new[] { host, node, nodeId, "gpu-0" })
            {
                Assert.That(orders, Does.Not.Contain(named), "get-orders names no host, node or device");
                Assert.That(usage.GetRawText(), Does.Not.Contain(named), "get-usage names no host, node or device");
            }
        });
    }
}
