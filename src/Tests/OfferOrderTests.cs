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
}
