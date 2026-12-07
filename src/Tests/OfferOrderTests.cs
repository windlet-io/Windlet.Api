using System.Net;
using System.Text.Json;
using Windlet.Services.Platform;

namespace Windlet.Tests;

/// <summary>
/// What an order accepts (Windlet.Ui#141, Windlet.Ui#234): run-job names Model alone, a card of the account's own, and the order records
/// the one offer it accepts, the own card at no price, which it is placed as and billed at. Offer, Filter, Size and MaxPricePerSecond are
/// no longer taken.
/// </summary>
[TestFixture]
public class OfferOrderTests
{
    private const long GiB = Menu.GiB;
    private WindletServerFactory _factory = null!;
    private HttpClient _agent = null!;
    private string _person = null!;
    private Testbed.OwnCard _card = null!;

    [SetUp]
    public async Task SetUp()
    {
        _factory = new WindletServerFactory();
        _person = Guid.NewGuid().ToString();
        _agent = _factory.WithKey(await Testbed.KeyFor(_factory, _person));
        _card = await Testbed.OwnCardFor(_factory, _person, "lab-a100", deviceId: "GPU-lab-0");
    }

    [TearDown]
    public void TearDown()
    {
        _agent.Dispose();
        _factory.Dispose();
    }

    private async Task<HttpResponseMessage> Order(string id, Dictionary<string, object> fields)
    {
        var data = new Dictionary<string, object> { ["CorrelationId"] = id, ["TenantId"] = _person, ["Model"] = _card.Model, ["Image"] = "ghcr.io/example/train:1.2" };
        foreach (var (k, v) in fields) data[k] = v;
        return await _agent.PostAsync($"/api/best/tenants/{_person}/commands", Testbed.Envelope("run-job", "RunJob", data));
    }

    private async Task<JsonElement> OrderView(string id) =>
        (await Testbed.Json(await _agent.GetAsync($"/api/best/tenants/{_person}/queries/get-orders"))).GetProperty("orders").EnumerateArray()
            .Single(o => o.GetProperty("order").GetString() == id);

    private static (string Offer, double Price)[] Accepted(JsonElement receipt) =>
        [.. receipt.GetProperty("accepted").EnumerateArray().Select(a => (a.GetProperty("offer").GetString()!, a.GetProperty("price_per_second").GetDouble()))];

    [Test]
    public async Task An_order_by_a_model_accepts_the_own_card_alone_at_no_price_and_names_no_size()
    {
        var id = Guid.NewGuid().ToString();
        var taken = await Order(id, new());
        Assert.That(taken.StatusCode, Is.EqualTo(HttpStatusCode.Created), await taken.Content.ReadAsStringAsync());

        var order = await OrderView(id);
        var receipt = order.GetProperty("receipt");
        Assert.Multiple(() =>
        {
            Assert.That((order.GetProperty("asked").GetString(), order.GetProperty("size").ValueKind), Is.EqualTo((Placement.OwnOffer, JsonValueKind.Null)));
            Assert.That(receipt.GetProperty("asked").GetString(), Is.EqualTo(Placement.OwnOffer));
            Assert.That(Accepted(receipt), Is.EqualTo(new[] { (Placement.OwnOffer, 0d) }));
            Assert.That(receipt.GetProperty("price_per_second").GetDouble(), Is.Zero);
            Assert.That(receipt.GetProperty("disk_bytes").GetInt64(), Is.EqualTo(50 * GiB), "market.own_disk_bytes");
        });
    }

    [Test]
    public async Task An_order_that_names_no_Model_or_names_a_retired_Offer_Filter_Size_or_MaxPricePerSecond_is_refused()
    {
        var none = await _agent.PostAsync($"/api/best/tenants/{_person}/commands", Testbed.Envelope("run-job", "RunJob",
            new { CorrelationId = Guid.NewGuid().ToString(), TenantId = _person, Image = "ghcr.io/example/train:1.2" }));
        Assert.That(none.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await none.Content.ReadAsStringAsync(), Does.Contain("Model"));

        foreach (var (field, value) in new (string, object)[] { ("Offer", "rtx-4090"), ("Filter", "cuda-24gb"), ("Size", "small"), ("MaxPricePerSecond", 0.001) })
        {
            var refused = await Order(Guid.NewGuid().ToString(), new() { [field] = value });
            Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), field);
        }
        Assert.That(_factory.Market.SentOf("run-job"), Is.Empty, "nothing reaches the market");
    }

    [Test]
    public async Task What_an_order_accepts_and_its_prices_are_the_edges_to_write_never_the_senders()
    {
        var refused = await Order(Guid.NewGuid().ToString(), new()
        {
            ["Accepted"] = new[] { new { Offer = Placement.OwnOffer, PricePerSecond = 0.0 } }
        });

        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "run-job's schema takes no Accepted");
    }

    [Test]
    public async Task An_order_by_a_model_is_placed_only_as_the_own_card_and_reads_it_at_no_price()
    {
        var id = Guid.NewGuid().ToString();
        Assert.That((await Order(id, new())).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        var nodeId = _factory.Market.Node(_person, _card.Node)!.Id;
        async Task<HttpResponseMessage> Place(string? offer) => await _factory.AsPlatform().PostAsync($"/api/best/tenants/{_person}/commands", Testbed.Envelope("place-job", "PlaceJob",
            new { CorrelationId = id, TenantId = _person, NodeId = nodeId, Node = _card.Node, NodeTenantId = _person, Device = "GPU-lab-0", Offer = offer }));

        var unnamed = await Place(null);
        Assert.That(unnamed.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "the edge refuses a placement that names no offer");
        Assert.That(await unnamed.Content.ReadAsStringAsync(), Does.Contain("Offer"));
        Assert.That((await Place("rtx-3090")).StatusCode, Is.EqualTo(HttpStatusCode.Created), "taken, and a silent no-op in the market");
        Assert.That((await OrderView(id)).GetProperty("phase").GetString(), Is.EqualTo("queued"), "never placed as an offer it does not accept");
        Assert.That((await Place(Placement.OwnOffer)).StatusCode, Is.EqualTo(HttpStatusCode.Created));

        var receipt = (await OrderView(id)).GetProperty("receipt");
        Assert.Multiple(() =>
        {
            Assert.That(_factory.Market.SentOf("place-job").Last()["Offer"]!.GetValue<string>(), Is.EqualTo(Placement.OwnOffer), "the edge forwards the offer");
            Assert.That((receipt.GetProperty("offer").GetString(), receipt.GetProperty("model").GetString()), Is.EqualTo((Placement.OwnOffer, _card.Model)));
            Assert.That(receipt.GetProperty("price_per_second").GetDouble(), Is.Zero, "the account's own card has no price");
        });
    }

    [Test]
    public async Task An_order_by_a_model_holds_nothing_of_the_cap_and_its_usage_bills_nothing_and_names_no_device()
    {
        var id = Guid.NewGuid().ToString();
        Assert.That((await Order(id, new() { ["DeadlineSeconds"] = 600 })).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        async Task<JsonElement> Usage() => await Testbed.Json(await _agent.GetAsync($"/api/best/tenants/{_person}/queries/get-usage"));
        Assert.That((await Usage()).GetProperty("cap").GetProperty("held").GetDouble(), Is.Zero, "queued: no price to hold");

        _factory.Market.Place(id, _person, _card.Node, "GPU-lab-0", Placement.OwnOffer);
        _factory.Market.Start(id);
        var usage = await Usage();
        var job = usage.GetProperty("jobs").EnumerateArray().Single(j => j.GetProperty("order").GetString() == id);
        var orders = (await Testbed.Json(await _agent.GetAsync($"/api/best/tenants/{_person}/queries/get-orders"))).GetRawText();
        Assert.Multiple(() =>
        {
            Assert.That((job.GetProperty("asked").GetString(), job.GetProperty("offer").GetString(), job.GetProperty("model").GetString()),
                Is.EqualTo((Placement.OwnOffer, Placement.OwnOffer, _card.Model)));
            Assert.That(job.GetProperty("cost").GetDouble(), Is.Zero);
            Assert.That(usage.GetProperty("cap").GetProperty("held").GetDouble(), Is.Zero, "placed: still nothing");
            Assert.That(orders, Does.Contain("GPU-lab-0"), "get-orders names the own card it runs on, Windlet.Ui#233");
            Assert.That(usage.GetRawText(), Does.Not.Contain("GPU-lab-0"), "get-usage names no device");
        });
    }
}
