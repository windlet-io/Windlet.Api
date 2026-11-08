using System.Net;
using System.Text.Json;

namespace Windlet.Tests;

/// <summary>
/// An image's size against the nodes' image bounds (spec#163): a node reports its bound in its readings, the fleet and the board serve
/// it; run-job sizes an image of the platform's registry from its manifest, records it on the order, and refuses at once an image no
/// node that serves the size takes, naming both sizes. An image elsewhere is not sized.
/// </summary>
[TestFixture]
public class ImageBoundTests
{
    private const long Small = 8_000_000_000L;
    private const long Large = 30_000_000_000L;
    private WindletServerFactory _factory = null!;
    private string _renter = null!;
    private HttpClient _agent = null!;
    private string _operator = null!;

    private static readonly object A100 = new
    {
        id = "GPU-a100", vendor = "nvidia", name = "NVIDIA A100 80GB PCIe",
        memory = new { total_bytes = 80L * 1024 * 1024 * 1024, free_bytes = 80L * 1024 * 1024 * 1024 },
        compute = new[] { new { api = "cuda", version = "13.0" } }, availability = new { state = "free" }
    };

    [SetUp]
    public async Task SetUp()
    {
        _factory = new WindletServerFactory();
        _renter = Guid.NewGuid().ToString();
        _operator = Guid.NewGuid().ToString();
        _agent = _factory.WithKey(await Testbed.KeyFor(_factory, _renter));
    }

    [TearDown]
    public void TearDown()
    {
        _agent.Dispose();
        _factory.Dispose();
    }

    private static object Card(string name, long gib) => new
    {
        id = "GPU-" + name.Replace(' ', '-'), vendor = "nvidia", name,
        memory = new { total_bytes = gib * 1024 * 1024 * 1024, free_bytes = gib * 1024 * 1024 * 1024 },
        compute = new[] { new { api = "cuda", version = "13.0" } }, availability = new { state = "free" }
    };

    private async Task Node(string name, long? bound, long? room = null, bool draining = false, long hostMemoryBytes = 200L * 1024 * 1024 * 1024, object? device = null, string? owner = null)
    {
        owner ??= _operator;
        var (key, node, _) = await Testbed.NodeKeyFor(_factory, owner, name);
        using var client = _factory.WithKey(key);
        var sent = await client.PostAsync($"/api/best/tenants/{owner}/commands", Testbed.Envelope("report-readings", "ReportReadings",
            new { TenantId = owner, Node = node, Driver = "580.95", Contract = 2, Devices = new[] { device ?? A100 }, HostMemoryBytes = hostMemoryBytes, ImageBoundBytes = bound, ImageRoomBytes = room, Draining = draining }));
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), await sent.Content.ReadAsStringAsync());
    }

    private string Image(string name) => $"{WindletServerFactory.RegistryHost}/{_renter}/{name}:1";

    private Task<HttpResponseMessage> RunJob(string image, string order) =>
        _agent.PostAsync($"/api/best/tenants/{_renter}/commands",
            Testbed.Envelope("run-job", "RunJob", new { CorrelationId = order, TenantId = _renter, Size = "small", Image = image, DeadlineSeconds = 600 }));

    private async Task<JsonElement> Board() =>
        await Testbed.Json(await _factory.AsPlatform().GetAsync("/api/best/tenants/platform-001/queries/get-market-board"));

    [Test]
    public async Task The_room_left_past_a_nodes_disk_floor_is_told_coarsely_and_never_refuses_an_image_a_node_may_already_hold()
    {
        async Task<JsonElement> Most()
        {
            var menu = await Testbed.Json(await _agent.GetAsync($"/api/best/tenants/{_renter}/queries/get-menu"));
            return menu.GetProperty("sizes").EnumerateArray().Single(s => s.GetProperty("name").GetString() == "small").GetProperty("image_most_bytes");
        }

        const long Step = 5L << 30;
        await Node("lab-a", Large, Small);
        _factory.Market.Up(_operator, "lab-a");
        await Node("lab-b", null, Small / 2);
        _factory.Market.Up(_operator, "lab-b");
        Assert.That((await Most()).GetInt64(), Is.EqualTo(Step), "the largest of the lower of each node's bound and room, rounded down");

        _factory.Images.Sizes[Image("qwen")] = 9_050_000_000L;
        Assert.That((await RunJob(Image("qwen"), Guid.NewGuid().ToString())).StatusCode, Is.EqualTo(HttpStatusCode.Created), "a node pulls nothing for an image its engine holds");

        await Node("lab-c", null);
        _factory.Market.Up(_operator, "lab-c");
        Assert.That((await Most()).ValueKind, Is.EqualTo(JsonValueKind.Null), "a node that says nothing: not known");

        _factory.Market.Lose(_operator, "lab-c");
        Assert.That((await Most()).GetInt64(), Is.EqualTo(Step), "a lost node takes no order");

        await Node("lab-a", Large, Large);
        Assert.That((await Most()).GetInt64(), Is.EqualTo(25L << 30), "rounded down to a step");
        await Node("lab-a", Large, Large, draining: true);
        Assert.That((await Most()).GetInt64(), Is.EqualTo(0L), "one draining takes no order, and half a step of room rounds to none");

        using var door = _factory.CreateClient();
        var anonymous = await Testbed.Json(await door.GetAsync("/api/best/public/queries/get-menu"));
        Assert.That(anonymous.GetProperty("sizes")[0].TryGetProperty("image_most_bytes", out _), Is.False, "a caller no door authenticated reads no such figure");
    }

    [Test]
    public async Task While_own_nodes_only_holds_an_image_is_held_to_the_accounts_own_nodes_and_the_refusal_names_no_strangers_bound()
    {
        await Node("lab-own", Small, owner: _renter);
        await Node("lab-strangers", Large);
        _factory.Images.Sizes[Image("qwen")] = 9_050_000_000L;
        Assert.That((await RunJob(Image("qwen"), Guid.NewGuid().ToString())).StatusCode, Is.EqualTo(HttpStatusCode.Created), "the marketplace: the stranger's node pulls it");

        using var admin = _factory.WithKey(await Testbed.AdminKeyFor(_factory, Guid.NewGuid().ToString()));
        var flag = await admin.PostAsync("/api/best/tenants/platform-001/commands", Testbed.Envelope("set-platform-setting", "SetPlatformSetting", new { Name = "market.own_nodes_only", Value = 2 }));
        Assert.That(await flag.Content.ReadAsStringAsync(), Does.Contain("Value must be 1 (on) or 0 (off) for market.own_nodes_only"), "a flag's refusal says so in words");
        var on = await admin.PostAsync("/api/best/tenants/platform-001/commands", Testbed.Envelope("set-platform-setting", "SetPlatformSetting", new { Name = "market.own_nodes_only", Value = 1 }));
        Assert.That(on.StatusCode, Is.EqualTo(HttpStatusCode.Created), await on.Content.ReadAsStringAsync());

        var refused = await RunJob(Image("qwen"), Guid.NewGuid().ToString());
        var said = await refused.Content.ReadAsStringAsync();
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), said);
        Assert.That(said, Does.Contain("takes this account's orders").And.Contain("8.0 GB").And.Not.Contain("30.0 GB"),
            "only the renter's own node counts (spec#290), and the stranger's bound is never told");
    }

    [Test]
    public async Task A_filter_order_is_held_to_the_nodes_market_pm_would_place_it_on_by_the_filters_own_floors()
    {
        await Node("lab-roomy", Small);
        await Node("lab-thin", Large, hostMemoryBytes: 30L * 1024 * 1024 * 1024);
        _factory.Images.Sizes[Image("qwen")] = 9_050_000_000L;

        var order = Guid.NewGuid().ToString();
        var taken = await _agent.PostAsync($"/api/best/tenants/{_renter}/commands",
            Testbed.Envelope("run-job", "RunJob", new { CorrelationId = order, TenantId = _renter, Filter = "cuda-24gb", Image = Image("qwen"), DeadlineSeconds = 600 }));
        Assert.That(taken.StatusCode, Is.EqualTo(HttpStatusCode.Created),
            "lab-thin's A100 takes a cuda-24gb order, whose host floor is 24 GiB, though the A100's offer asks 48 (spec#267): " + await taken.Content.ReadAsStringAsync());

        var byOffer = await _agent.PostAsync($"/api/best/tenants/{_renter}/commands",
            Testbed.Envelope("run-job", "RunJob", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = _renter, Offer = "a100-80gb", Image = Image("qwen"), DeadlineSeconds = 600 }));
        Assert.That(byOffer.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "by the offer only lab-roomy serves it, and it pulls 8 GB at most");
        Assert.That(await byOffer.Content.ReadAsStringAsync(), Does.Contain("Image"));
    }

    private Task<HttpResponseMessage> ByFilter(string image, double? most = null) =>
        _agent.PostAsync($"/api/best/tenants/{_renter}/commands", Testbed.Envelope("run-job", "RunJob", most is { } cap
            ? new { CorrelationId = Guid.NewGuid().ToString(), TenantId = _renter, Filter = "cuda-24gb", Image = image, DeadlineSeconds = 600, MaxPricePerSecond = cap }
            : (object)new { CorrelationId = Guid.NewGuid().ToString(), TenantId = _renter, Filter = "cuda-24gb", Image = image, DeadlineSeconds = 600 }));

    [Test]
    public async Task A_filter_order_is_not_held_to_a_node_whose_card_no_accepted_offer_names()
    {
        await Node("lab-unnamed", Large, device: Card("a card no offer names", 80));
        await Node("lab-a100", Small);
        _factory.Images.Sizes[Image("qwen")] = 9_050_000_000L;

        var refused = await ByFilter(Image("qwen"));
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest),
            "market-pm places a filter order only on a card an accepted offer names, so the unnamed card's large bound holds nothing (spec#267)");
        Assert.That(await refused.Content.ReadAsStringAsync(), Does.Contain("Image"));
    }

    [Test]
    public async Task A_filter_order_with_a_cap_is_held_to_the_cards_of_the_offers_the_cap_keeps()
    {
        await Node("lab-a100", Large);
        await Node("lab-4090", Small, device: Card("NVIDIA GeForce RTX 4090", 24));
        _factory.Images.Sizes[Image("qwen")] = 9_050_000_000L;

        Assert.That((await ByFilter(Image("qwen"))).StatusCode, Is.EqualTo(HttpStatusCode.Created), "uncapped, the A100's offer is accepted and its node holds the image");
        var refused = await ByFilter(Image("qwen"), most: 0.0003);
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest),
            "capped below the A100's price, the order is placed on the 4090 alone, whose node pulls 8 GB at most (spec#267)");
        Assert.That(await refused.Content.ReadAsStringAsync(), Does.Contain("Image"));
    }

    private const long GiB = 1024L * 1024 * 1024;

    /// <summary>A node whose engine's disk its running order's image fills: its bound pulls a large image, its room says 2 GiB.</summary>
    private async Task Busy(string name)
    {
        await Node(name, Large, room: 2 * GiB);
        var running = Guid.NewGuid().ToString();
        Assert.That((await RunJob("ghcr.io/example/train:1.2", running)).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        _factory.Market.Place(running, _operator, name);
    }

    [Test]
    public async Task A_node_whose_room_its_running_order_fills_still_counts_for_an_image_as_market_pm_places_it()
    {
        _factory.Accounting.HoldPlatformSetting("size.small.image_room_bytes", (5 * GiB).ToString());
        await Busy("lab-busy");
        await Node("lab-b", Small);
        _factory.Images.Sizes[Image("qwen")] = 9_050_000_000L;

        var taken = await RunJob(Image("qwen"), Guid.NewGuid().ToString());
        Assert.That(taken.StatusCode, Is.EqualTo(HttpStatusCode.Created),
            "lab-busy holds small's image room while its order runs, so its bound takes the image though lab-b's does not: " + await taken.Content.ReadAsStringAsync());
    }

    [Test]
    public async Task Get_node_holds_the_image_room_of_a_node_whose_running_order_is_older_than_its_newest_two_hundred()
    {
        _factory.Accounting.HoldPlatformSetting("size.small.image_room_bytes", (5 * GiB).ToString());
        await Busy("lab-busy");
        _factory.Market.HoldEndedOn(_operator, "lab-busy", 200);

        using var owner = _factory.WithKey(await Testbed.KeyFor(_factory, _operator));
        var node = (await Testbed.Json(await owner.GetAsync($"/api/best/tenants/{_operator}/queries/get-node?node=lab-busy"))).GetProperty("node");
        var small = node.GetProperty("floors").EnumerateArray().Single(f => f.GetProperty("size").GetString() == "small");
        Assert.That(small.GetProperty("met").GetBoolean(), Is.True, "the order runs, so its 2 GiB of room still hold small's 5 GiB, as get-nodes and market-pm say");
    }

    [Test]
    public async Task An_image_no_node_takes_is_refused_at_once_naming_both_sizes_and_nothing_is_ordered()
    {
        await Node("lab-a", Small);
        await Node("lab-b", Small / 2);
        _factory.Images.Sizes[Image("qwen")] = 9_050_000_000L;

        var order = Guid.NewGuid().ToString();
        var refused = await RunJob(Image("qwen"), order);
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        var body = await refused.Content.ReadAsStringAsync();
        Assert.That(body, Does.Contain("Image").And.Contain("9.1 GB").And.Contain("8.0 GB"), "the field, the image's size and the largest any node takes");
        Assert.That(body, Does.Contain("9050000000").And.Contain("8000000000"), "the bytes, for an agent");
        Assert.That((await _factory.Market.TryGetOrderAsync(order)).Order, Is.Null);
    }

    [Test]
    public async Task One_some_node_takes_is_ordered_with_its_size_and_the_board_shows_it_beside_each_nodes_bound()
    {
        await Node("lab-a", Small);
        await Node("lab-b", Large);
        _factory.Images.Sizes[Image("qwen")] = 9_050_000_000L;

        var order = Guid.NewGuid().ToString();
        var taken = await RunJob(Image("qwen"), order);
        Assert.That(taken.StatusCode, Is.EqualTo(HttpStatusCode.Created), await taken.Content.ReadAsStringAsync());

        var board = await Board();
        Assert.That(board.GetProperty("orders").EnumerateArray().Single(o => o.GetProperty("order").GetString() == order).GetProperty("image_bytes").GetInt64(), Is.EqualTo(9_050_000_000L));
        var bounds = board.GetProperty("nodes").EnumerateArray().Where(n => n.GetProperty("tenant_id").GetString() == _operator)
            .ToDictionary(n => n.GetProperty("name").GetString()!, n => n.GetProperty("image_bound_bytes").GetInt64());
        Assert.That(bounds, Is.EquivalentTo(new Dictionary<string, long> { ["lab-a"] = Small, ["lab-b"] = Large }));
    }

    [Test]
    public async Task A_node_that_sets_no_bound_takes_any_image_and_an_image_elsewhere_is_not_sized()
    {
        await Node("lab-a", null);
        _factory.Images.Sizes[Image("huge")] = 900_000_000_000L;

        var huge = Guid.NewGuid().ToString();
        Assert.That((await RunJob(Image("huge"), huge)).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        var elsewhere = Guid.NewGuid().ToString();
        Assert.That((await RunJob("ghcr.io/example/train:1.2", elsewhere)).StatusCode, Is.EqualTo(HttpStatusCode.Created));

        Assert.That(_factory.Images.Asked, Is.EqualTo(new[] { Image("huge") }), "only the platform's registry is asked");
        var orders = (await Board()).GetProperty("orders").EnumerateArray().ToDictionary(o => o.GetProperty("order").GetString()!, o => o.GetProperty("image_bytes"));
        Assert.That((orders[huge].GetInt64(), orders[elsewhere].ValueKind), Is.EqualTo((900_000_000_000L, JsonValueKind.Null)));
        Assert.That((await Board()).GetProperty("nodes").EnumerateArray().Single(n => n.GetProperty("tenant_id").GetString() == _operator).GetProperty("image_bound_bytes").ValueKind,
            Is.EqualTo(JsonValueKind.Null));
    }

    [Test]
    public async Task With_no_node_serving_the_size_the_order_is_taken_and_waits_as_any_other()
    {
        _factory.Images.Sizes[Image("qwen")] = 9_050_000_000L;
        Assert.That((await RunJob(Image("qwen"), Guid.NewGuid().ToString())).StatusCode, Is.EqualTo(HttpStatusCode.Created));
    }
}
