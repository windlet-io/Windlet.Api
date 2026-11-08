using System.Net;
using System.Text.Json;
using Windlet.Services;
using Windlet.Services.Platform;

namespace Windlet.Tests;

/// <summary>
/// An order that answers on a port (spec#211): run-job takes Port, requires a named disk and writes the address the gateway answers it at;
/// a node says it offers ports in its readings; get-orders gives the address once the job answers and until the order ends; and the gateway's
/// two queries say which node a caller's key reaches, refusing anyone else the same as an order that does not exist.
/// </summary>
[TestFixture]
public class JobPortTests
{
    private const string Lane = "/api/best/tenants/platform-001";
    private WindletServerFactory _factory = null!;
    private string _renter = null!;
    private string _renterKey = null!;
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
        _renterKey = await Testbed.KeyFor(_factory, _renter);
        _agent = _factory.WithKey(_renterKey);
    }

    [TearDown]
    public void TearDown()
    {
        _agent.Dispose();
        _factory.Dispose();
    }

    private Task<HttpResponseMessage> RunJob(string order, object extra)
    {
        var body = new Dictionary<string, object?> { ["CorrelationId"] = order, ["TenantId"] = _renter, ["Size"] = "small", ["Image"] = "ollama/ollama", ["DeadlineSeconds"] = 600 };
        foreach (var property in extra.GetType().GetProperties()) body[property.Name] = property.GetValue(extra);
        return _agent.PostAsync($"/api/best/tenants/{_renter}/commands", Testbed.Envelope("run-job", "RunJob", body));
    }

    private async Task<(string Key, string Node)> Node(string name, bool? ports, long hostMemoryBytes = 200L * 1024 * 1024 * 1024, long? freeDiskBytes = null, long? imageBoundBytes = null,
        bool? network = null, bool? land = null, object? device = null)
    {
        var (key, node, _) = await Testbed.NodeKeyFor(_factory, _operator, name);
        using var client = _factory.WithKey(key);
        var sent = await client.PostAsync($"/api/best/tenants/{_operator}/commands", Testbed.Envelope("report-readings", "ReportReadings",
            new { TenantId = _operator, Node = node, Driver = "580.95", Contract = 2, Devices = new[] { device ?? A100 }, HostMemoryBytes = hostMemoryBytes, JobPort = ports,
                FreeDiskBytes = freeDiskBytes, ImageBoundBytes = imageBoundBytes, ImageRoomBytes = imageBoundBytes, JobNetwork = network, JobLand = land }));
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), await sent.Content.ReadAsStringAsync());
        return (key, node);
    }

    private async Task<JsonElement> Menu() =>
        await Testbed.Json(await _agent.GetAsync($"/api/best/tenants/{_renter}/queries/get-menu"));

    private async Task<long> DiskOfSmall() =>
        (await Menu()).GetProperty("sizes").EnumerateArray().Single(s => s.GetProperty("name").GetString() == "small").GetProperty("disk_bytes").GetInt64();

    private async Task<JsonElement> ReadOrder(string order) =>
        (await Testbed.Json(await _agent.GetAsync($"/api/best/tenants/{_renter}/queries/get-orders"))).GetProperty("orders").EnumerateArray().Single(o => o.GetProperty("order").GetString() == order);

    private Task<HttpResponseMessage> Route(string order, string key) =>
        _factory.AsPlatform().GetAsync($"{Lane}/queries/get-gateway-route?order={order}&key_hash={Keys.Sha256Hex(key)}");

    [Test]
    public async Task An_order_with_a_port_carries_the_address_the_gateway_answers_it_at_and_no_network_unless_it_asked()
    {
        var order = Guid.NewGuid().ToString();
        var sent = await RunJob(order, new { Port = 11434, DiskBytes = await DiskOfSmall() });
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), await sent.Content.ReadAsStringAsync());

        var (_, held) = await _factory.Market.TryGetOrderAsync(order);
        Assert.That((held!.Port, held.Endpoint, held.Network), Is.EqualTo(((int?)11434, $"https://{order}.run.windlet.test", (string?)null)));

        var read = await ReadOrder(order);
        Assert.That(read.GetProperty("port").GetInt32(), Is.EqualTo(11434));
        Assert.That(read.GetProperty("endpoint").ValueKind, Is.EqualTo(JsonValueKind.Null), "no address until the job answers");
        var board = await Testbed.Json(await _factory.AsPlatform().GetAsync($"{Lane}/queries/get-market-board"));
        Assert.That(board.GetProperty("orders").EnumerateArray().Single().GetProperty("port").GetInt32(), Is.EqualTo(11434));
    }

    [Test]
    public async Task A_queued_order_says_what_it_waits_for_in_the_menus_words_until_a_card_could_take_it()
    {
        const long GiB = 1024L * 1024 * 1024;
        async Task<string[]?> WaitsFor(string id) =>
            (await ReadOrder(id)).GetProperty("waits_for") is { ValueKind: JsonValueKind.Array } w ? [.. w.EnumerateArray().Select(r => r.GetString()!)] : null;
        var order = Guid.NewGuid().ToString();
        var sent = await RunJob(order, new { Port = 11434, DiskBytes = await DiskOfSmall() });
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), await sent.Content.ReadAsStringAsync());
        Assert.That(await WaitsFor(order), Is.EqualTo(new[] { Placement.WaitNotOffered }), "no node on the market (spec#272)");

        var (_, noPorts) = await Node("no-ports", false, freeDiskBytes: 400 * GiB);
        _factory.Market.Up(_operator, noPorts);
        Assert.That(await WaitsFor(order), Is.EqualTo(new[] { Placement.WaitPort }), "a node serves small but gives no port");

        var (_, thin) = await Node("thin", true, freeDiskBytes: 10 * GiB);
        _factory.Market.Up(_operator, thin);
        Assert.That(await WaitsFor(order), Is.EqualTo(new[] { Placement.ShortDisk }), "the node with ports has 10 GiB free of small's 20");

        var (_, roomy) = await Node("roomy", true, freeDiskBytes: 400 * GiB);
        _factory.Market.Up(_operator, roomy);
        Assert.That(await WaitsFor(order), Is.Empty, "a card could take it now");

        var other = Guid.NewGuid().ToString();
        Assert.That((await RunJob(other, new { })).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        _factory.Market.Place(other, _operator, roomy, device: "GPU-a100");
        Assert.That(await WaitsFor(order), Is.EqualTo(new[] { Placement.ShortBooked, Placement.ShortDisk }), "the card with the room is booked and the other is short of disk, in short_of's order");
        Assert.That(await WaitsFor(other), Is.Null, "placed: it waits for nothing");
        var workloads = await Testbed.Json(await _agent.GetAsync($"/api/best/tenants/{_renter}/queries/get-workloads"));
        Assert.That(workloads.GetProperty("workloads").EnumerateArray().Single(w => w.GetProperty("order").GetString() == order).GetProperty("waits_for").EnumerateArray().Select(r => r.GetString()),
            Is.EqualTo(new[] { Placement.ShortBooked, Placement.ShortDisk }));
        var one = await Testbed.Json(await _agent.GetAsync($"/api/best/tenants/{_renter}/queries/get-order?order={order}"));
        Assert.That(one.GetProperty("order").GetProperty("waits_for").EnumerateArray().Select(r => r.GetString()), Is.EqualTo(new[] { Placement.ShortBooked, Placement.ShortDisk }));
        Assert.That(one.GetRawText(), Does.Not.Contain("roomy").And.Not.Contain("GPU-a100"), "reasons only, never a node or a device");

        _factory.Market.End(other, "finished", "exited 0");
        Assert.That(await WaitsFor(order), Is.Empty, "roomy's card is free again");
        _factory.Market.Place(order, _operator, roomy, device: "GPU-a100");
        _factory.Market.Requeue(order, "the node could not make the order's disk");
        Assert.That(await WaitsFor(order), Is.EqualTo(new[] { Placement.ShortDisk }), "roomy failed it, and the market never gives it roomy again: thin is short of its disk");
    }

    [Test]
    public async Task While_own_nodes_only_holds_an_order_waits_for_its_own_accounts_nodes_alone_and_its_menu_counts_only_them()
    {
        const long GiB = 1024L * 1024 * 1024;
        using var admin = _factory.WithKey(await Testbed.AdminKeyFor(_factory, Guid.NewGuid().ToString()));
        var set = await admin.PostAsync("/api/best/tenants/platform-001/commands", Testbed.Envelope("set-platform-setting", "SetPlatformSetting", new { Name = "market.own_nodes_only", Value = 1 }));
        Assert.That(set.StatusCode, Is.EqualTo(HttpStatusCode.Created), await set.Content.ReadAsStringAsync());
        try
        {
            var (_, roomy) = await Node("roomy", true, freeDiskBytes: 400 * GiB);
            _factory.Market.Up(_operator, roomy);
            var order = Guid.NewGuid().ToString();
            Assert.That((await RunJob(order, new { Port = 11434, DiskBytes = await DiskOfSmall() })).StatusCode, Is.EqualTo(HttpStatusCode.Created));
            var waits = (await ReadOrder(order)).GetProperty("waits_for").EnumerateArray().Select(r => r.GetString()).ToArray();
            Assert.That(waits, Is.EqualTo(new[] { Placement.WaitNotOffered }), "the operator's free node is another account's (spec#290)");

            static int Devices(JsonElement menu) => menu.GetProperty("sizes").EnumerateArray().Single(s => s.GetProperty("name").GetString() == "small").GetProperty("devices").GetInt32();
            var mine = await Testbed.Json(await _agent.GetAsync($"/api/best/tenants/{_renter}/queries/get-menu"));
            Assert.That(Devices(mine), Is.Zero, "the renter's menu counts only its own nodes, and it has none");
            using var owner = _factory.WithKey(await Testbed.KeyFor(_factory, _operator));
            var theirs = await Testbed.Json(await owner.GetAsync($"/api/best/tenants/{_operator}/queries/get-menu"));
            Assert.That(Devices(theirs), Is.EqualTo(1), "the operator's counts its own card");
            var board = await Testbed.Json(await _factory.AsPlatform().GetAsync("/api/best/tenants/platform-001/queries/get-market-board"));
            Assert.That(board.GetProperty("settings").GetProperty("market_own_nodes_only").GetBoolean(), Is.True, "market-pm places by it");
        }
        finally
        {
            await admin.PostAsync("/api/best/tenants/platform-001/commands", Testbed.Envelope("set-platform-setting", "SetPlatformSetting", new { Name = "market.own_nodes_only", Value = 0 }));
        }
    }

    [Test]
    public async Task An_order_that_names_its_own_address_is_refused_since_only_the_edge_writes_it()
    {
        var refused = await RunJob(Guid.NewGuid().ToString(), new { Port = 8080, DiskBytes = await DiskOfSmall(), Endpoint = "https://elsewhere.example" });
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), await refused.Content.ReadAsStringAsync());
    }

    [Test]
    public async Task An_order_with_a_port_that_names_no_disk_is_refused_in_words_and_nothing_is_ordered()
    {
        var order = Guid.NewGuid().ToString();
        var refused = await RunJob(order, new { Port = 8080 });
        var said = await refused.Content.ReadAsStringAsync();
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), said);
        Assert.That(said, Does.Contain("DiskBytes").And.Contain("/work"));
        Assert.That((await _factory.Market.TryGetOrderAsync(order)).Item2, Is.Null);
    }

    [TestCase(1023)]
    [TestCase(65536)]
    [TestCase(0)]
    public async Task A_port_outside_what_the_job_may_bind_is_refused_naming_the_field(int port)
    {
        var refused = await RunJob(Guid.NewGuid().ToString(), new { Port = port, DiskBytes = await DiskOfSmall() });
        var said = await refused.Content.ReadAsStringAsync();
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), said);
        Assert.That(said, Does.Contain("Port"));
    }

    [Test]
    public async Task An_id_in_capitals_cannot_be_a_host_name_so_an_order_with_a_port_says_to_send_it_in_lowercase()
    {
        var order = Guid.NewGuid().ToString().ToUpperInvariant();
        var refused = await RunJob(order, new { Port = 8080, DiskBytes = await DiskOfSmall() });
        var said = await refused.Content.ReadAsStringAsync();
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), said);
        Assert.That(said, Does.Contain("CorrelationId").And.Contain("lowercase"));

        var batch = await RunJob(order, new { });
        Assert.That(batch.StatusCode, Is.EqualTo(HttpStatusCode.Created), "without a port the id is in no host name");
    }

    [Test]
    public async Task A_filter_is_served_and_sized_by_its_own_floors_on_its_offers_cards_and_an_offer_by_its_own()
    {
        const long GiB = 1024L * 1024 * 1024;
        var (_, thin) = await Node("thin", true, hostMemoryBytes: 30 * GiB, freeDiskBytes: 400 * GiB, imageBoundBytes: 120 * GiB, land: true);
        _factory.Market.Up(_operator, thin);
        var unnamed = new
        {
            id = "GPU-other", vendor = "nvidia", name = "a card no offer names",
            memory = new { total_bytes = 80L * GiB, free_bytes = 80L * GiB },
            compute = new[] { new { api = "cuda", version = "13.0" } }, availability = new { state = "free" }
        };
        var (_, other) = await Node("other", null, network: true, device: unnamed);
        _factory.Market.Up(_operator, other);
        var menu = await Menu();
        var port = menu.GetProperty("job_port");
        Assert.That(port.GetProperty("offers").GetArrayLength(), Is.Zero, "the A100's offer gives its orders 48 GiB of host memory, and this node's jobs share 30");
        Assert.That(port.GetProperty("filters").EnumerateArray().Select(s => s.GetString()), Is.EqualTo(new[] { "cuda-24gb", "cuda-32gb" }),
            "a cuda-24gb or cuda-32gb order is placed by its own host floor, on any card an accepted offer names, as market-pm places it (spec#267)");
        Assert.That(menu.GetProperty("job_land").GetProperty("filters").EnumerateArray().Select(s => s.GetString()), Is.EqualTo(new[] { "cuda-24gb", "cuda-32gb" }));
        var network = menu.GetProperty("job_network");
        Assert.That(network.GetProperty("sizes").EnumerateArray().Select(s => s.GetString()), Does.Contain("xlarge"), "the other node's 80 GB card serves sizes");
        Assert.That((network.GetProperty("offers").GetArrayLength(), network.GetProperty("filters").GetArrayLength()), Is.EqualTo((0, 0)),
            "and no offer or filter: no offer names its card, so market-pm places none of their orders on it");

        var a100 = menu.GetProperty("offers").EnumerateArray().Single(o => o.GetProperty("id").GetString() == "a100-80gb");
        var cuda24 = menu.GetProperty("filters").EnumerateArray().Single(f => f.GetProperty("id").GetString() == "cuda-24gb");
        var small = menu.GetProperty("sizes").EnumerateArray().Single(s => s.GetProperty("name").GetString() == "small");
        Assert.That((a100.GetProperty("disk_most_bytes").ValueKind, a100.GetProperty("image_most_bytes").ValueKind), Is.EqualTo((JsonValueKind.Null, JsonValueKind.Null)), "no node serves the offer: nothing known");
        Assert.That(cuda24.GetProperty("image_most_bytes").GetInt64(), Is.EqualTo(120 * GiB), "the node its orders land on pulls 120 GiB");
        Assert.That(cuda24.GetProperty("disk_most_bytes").GetInt64(), Is.EqualTo(400 * GiB), "the node its orders land on has 400 GiB free and holds none");
    }

    [Test]
    public async Task A_node_short_of_an_offers_disk_lists_it_under_no_port_network_or_landing_as_short_of_counts_it()
    {
        const long GiB = 1024L * 1024 * 1024;
        var (_, short_) = await Node("short-of-disk", true, freeDiskBytes: 144 * GiB, network: true, land: true);
        _factory.Market.Up(_operator, short_);
        var menu = await Menu();
        foreach (var gives in new[] { "job_port", "job_network", "job_land" })
        {
            var given = menu.GetProperty(gives);
            Assert.That(given.GetProperty("offers").GetArrayLength(), Is.Zero, $"{gives}: a100-80gb's orders need 150 GiB of disk and the only node has 144 free (spec#272)");
            Assert.That(given.GetProperty("filters").EnumerateArray().Select(s => s.GetString()), Is.EqualTo(new[] { "cuda-24gb", "cuda-32gb" }), $"{gives}: cuda-80gb needs 150 GiB too");
            Assert.That(given.GetProperty("sizes").EnumerateArray().Select(s => s.GetString()), Does.Contain("large").And.Not.Contain("xlarge"), gives);
        }

        var (_, roomy) = await Node("roomy", true, freeDiskBytes: 160 * GiB, network: true, land: true);
        _factory.Market.Up(_operator, roomy);
        menu = await Menu();
        foreach (var gives in new[] { "job_port", "job_network", "job_land" })
            Assert.That(menu.GetProperty(gives).GetProperty("offers").EnumerateArray().Select(s => s.GetString()), Is.EqualTo(new[] { "a100-80gb" }), $"{gives}: a node with the room serves it");
    }

    [Test]
    public async Task A_node_says_it_offers_ports_and_the_fleet_the_board_and_the_menu_read_it_back()
    {
        await Node("no-ports", false);
        var before = await Menu();
        Assert.That(before.GetProperty("job_port").GetProperty("sizes").GetArrayLength(), Is.Zero);
        Assert.That(before.GetProperty("job_port").GetProperty("offers").GetArrayLength(), Is.Zero);

        await Node("ports", true);
        var menu = await Menu();
        Assert.That(menu.GetProperty("job_port").GetProperty("sizes").EnumerateArray().Select(s => s.GetString()), Does.Contain("small"));
        Assert.That(menu.GetProperty("job_port").GetProperty("offers").EnumerateArray().Select(s => s.GetString()), Is.EqualTo(new[] { "a100-80gb" }),
            "an order by an offer can tell whether a node giving ports serves its card (spec#267)");
        Assert.That(menu.GetProperty("job_port").GetProperty("filters").EnumerateArray().Select(s => s.GetString()), Is.EqualTo(new[] { "cuda-24gb", "cuda-32gb", "cuda-80gb" }));
        var open = await Testbed.Json(await _factory.CreateClient().GetAsync("/api/best/public/queries/get-menu"));
        Assert.That(open.GetProperty("offers").EnumerateArray().Concat(open.GetProperty("filters").EnumerateArray()).Any(o => o.TryGetProperty("disk_most_bytes", out _) || o.TryGetProperty("image_most_bytes", out _)), Is.False,
            "without a credential, never");
        Assert.That(menu.GetProperty("job_port").GetProperty("relay_gib_per_order").GetInt64(), Is.EqualTo(100));

        var board = await Testbed.Json(await _factory.AsPlatform().GetAsync($"{Lane}/queries/get-market-board"));
        var nodes = board.GetProperty("nodes").EnumerateArray().ToDictionary(n => n.GetProperty("name").GetString()!, n => n.GetProperty("job_port").GetBoolean());
        Assert.That((nodes["ports"], nodes["no-ports"]), Is.EqualTo((true, false)));
    }

    [Test]
    public async Task Readings_are_answered_with_where_the_node_holds_its_tunnel()
    {
        var (key, node, _) = await Testbed.NodeKeyFor(_factory, _operator, "lab-a");
        using var client = _factory.WithKey(key);
        var sent = await client.PostAsync($"/api/best/tenants/{_operator}/commands", Testbed.Envelope("report-readings", "ReportReadings",
            new { TenantId = _operator, Node = node, Driver = "580.95", Contract = 2, Devices = new[] { A100 } }));
        var answer = (await Testbed.Json(sent)).GetProperty("answer");
        Assert.That(answer.GetProperty("tunnel").GetString(), Is.EqualTo("https://tunnel.run.windlet.test"));
    }

    [Test]
    public async Task A_stranger_a_missing_order_and_an_order_with_no_port_all_answer_the_same_nothing()
    {
        await Node("ports", true);
        var order = Guid.NewGuid().ToString();
        Assert.That((await RunJob(order, new { Port = 8080, DiskBytes = await DiskOfSmall() })).StatusCode, Is.EqualTo(HttpStatusCode.Created));

        var queued = await Route(order, _renterKey);
        Assert.That(queued.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "not running yet");

        var stranger = await Testbed.KeyFor(_factory, Guid.NewGuid().ToString());
        var missing = await Route(Guid.NewGuid().ToString(), _renterKey);
        var refused = await Route(order, stranger);
        Assert.That((missing.StatusCode, refused.StatusCode), Is.EqualTo((HttpStatusCode.NotFound, HttpStatusCode.NotFound)));
        var label = await Route("not-a-uuid-at-all", _renterKey);
        Assert.That(label.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "a host name that reads as no order is no refusal of the query's own: it would answer a stranger 503");
    }

    private async Task<(string Order, string NodeId, Func<string, object, Task> Tell)> Running(string tenant, HttpClient orderer)
    {
        var (key, node, _) = await Testbed.NodeKeyFor(_factory, _operator, "ports");
        var order = Guid.NewGuid().ToString();
        var sent = await orderer.PostAsync($"/api/best/tenants/{tenant}/commands", Testbed.Envelope("run-job", "RunJob",
            new { CorrelationId = order, TenantId = tenant, Size = "small", Image = "ollama/ollama", DeadlineSeconds = 600, Port = 11434, DiskBytes = await DiskOfSmall() }));
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), await sent.Content.ReadAsStringAsync());
        var nodeId = _factory.Market.Node(_operator, node)!.Id;
        var placed = await _factory.AsPlatform().PostAsync($"/api/best/tenants/{tenant}/commands", Testbed.Envelope("place-job", "PlaceJob",
            new { CorrelationId = order, TenantId = tenant, NodeId = nodeId, Node = node, NodeTenantId = _operator, Device = "GPU-a100" }));
        Assert.That(placed.StatusCode, Is.EqualTo(HttpStatusCode.Created), await placed.Content.ReadAsStringAsync());
        async Task Tell(string type, object data)
        {
            using var peer = _factory.WithKey(key);
            var told = await peer.PostAsync($"/api/best/tenants/{_operator}/commands", Testbed.Envelope("report-facts", "ReportFacts", new
            {
                TenantId = _operator, Node = node,
                Facts = new[] { new { specversion = "1.0", id = Guid.NewGuid().ToString(), source = $"best-peer/{node}", type, time = DateTime.UtcNow.ToString("O"), correlationid = order, data } }
            }));
            Assert.That(told.StatusCode, Is.EqualTo(HttpStatusCode.Created), await told.Content.ReadAsStringAsync());
        }
        await Tell("JobStarted", new { job = order, order, peer = node, device = "GPU-a100" });
        return (order, nodeId, Tell);
    }

    [Test]
    public async Task The_stream_carries_the_fact_to_anyone_following_only_it()
    {
        var (order, _, tell) = await Running(_renter, _agent);
        var following = Testbed.ReadStreamAsync(_agent, $"/api/best/tenants/{_renter}/events/stream?type=JobListening", events => events.Any(e => e.Type() == "JobListening"), TimeSpan.FromSeconds(10));
        await Task.Delay(150);

        await tell("JobListening", new { job = order, order, port = 11434 });

        var heard = (await following).Single(e => e.Type() == "JobListening");
        Assert.That(heard.Data.GetProperty("data").GetProperty("order").GetString(), Is.EqualTo(order));
        Assert.That(BestEvents.Described, Does.Contain("JobListening"));
    }

    [Test]
    public async Task The_address_shows_once_the_job_answers_routes_the_accounts_key_alone_and_stops_with_the_order()
    {
        var (order, nodeId, tell) = await Running(_renter, _agent);
        Assert.That((await ReadOrder(order)).GetProperty("endpoint").ValueKind, Is.EqualTo(JsonValueKind.Null), "started, and not answering yet");

        await tell("JobListening", new { job = order, order, port = 11434 });
        Assert.That((await ReadOrder(order)).GetProperty("endpoint").GetString(), Is.EqualTo($"https://{order}.run.windlet.test"));

        var routed = await Route(order, _renterKey);
        Assert.That(routed.StatusCode, Is.EqualTo(HttpStatusCode.OK), await routed.Content.ReadAsStringAsync());
        var route = await Testbed.Json(routed);
        Assert.That((route.GetProperty("order").GetString(), route.GetProperty("node").GetString(), route.GetProperty("relay_gib").GetInt64()), Is.EqualTo((order, nodeId, 100L)));

        var another = await Testbed.KeyFor(_factory, Guid.NewGuid().ToString());
        Assert.That((await Route(order, another)).StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "another account's key");

        await tell("JobFinished", new { job = order, order, peer = "ports", exit_code = 0 });
        Assert.That((await ReadOrder(order)).GetProperty("endpoint").ValueKind, Is.EqualTo(JsonValueKind.Null), "the address stops with the order");
        Assert.That((await Route(order, _renterKey)).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    [Test]
    public async Task A_revoked_key_no_longer_routes()
    {
        var (order, _, _) = await Running(_renter, _agent);
        Assert.That((await Route(order, _renterKey)).StatusCode, Is.EqualTo(HttpStatusCode.OK));

        using var session = _factory.WithSession(_renter);
        var revoked = await session.PostAsync($"/api/best/tenants/{_renter}/commands", Testbed.Envelope("revoke-api-key", "RevokeApiKey", new { TenantId = _renter, KeyId = _factory.Accounting.Account(_renter)!.ApiKeys.Single().Id }));
        Assert.That(revoked.StatusCode, Is.EqualTo(HttpStatusCode.Created), await revoked.Content.ReadAsStringAsync());
        Assert.That((await Route(order, _renterKey)).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    [Test]
    public async Task A_workspaces_order_routes_the_key_of_a_person_in_it_and_no_one_elses()
    {
        var created = await _agent.PostAsync($"/api/best/tenants/{_renter}/commands", Testbed.Envelope("create-workspace", "CreateWorkspace", new { TenantId = _renter, Name = "Acme" }));
        Assert.That(created.StatusCode, Is.EqualTo(HttpStatusCode.Created), await created.Content.ReadAsStringAsync());
        var workspace = (await Testbed.Json(created)).GetProperty("id").GetString()!;

        var (order, _, _) = await Running(workspace, _agent);
        Assert.That((await Route(order, _renterKey)).StatusCode, Is.EqualTo(HttpStatusCode.OK), "its owner's own key");
        var stranger = await Testbed.KeyFor(_factory, Guid.NewGuid().ToString());
        Assert.That((await Route(order, stranger)).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    [Test]
    public async Task The_gateways_two_queries_are_the_platforms_alone()
    {
        var hash = Keys.Sha256Hex(_renterKey);
        var denied = await _agent.GetAsync($"{Lane}/queries/get-gateway-route?order=abc&key_hash={hash}");
        Assert.That(denied.StatusCode, Is.AnyOf(HttpStatusCode.Forbidden, HttpStatusCode.Unauthorized));
        var own = await _agent.GetAsync($"/api/best/tenants/{_renter}/queries/get-gateway-node?key_hash={hash}");
        Assert.That(own.IsSuccessStatusCode, Is.False, "not on a renter's own route either");
    }

    [Test]
    public async Task A_tunnels_key_names_its_node_and_a_renters_key_names_none()
    {
        var (key, node) = await Node("ports", true);
        var found = await _factory.AsPlatform().GetAsync($"{Lane}/queries/get-gateway-node?key_hash={Keys.Sha256Hex(key)}");
        Assert.That(found.StatusCode, Is.EqualTo(HttpStatusCode.OK), await found.Content.ReadAsStringAsync());
        var (_, record) = await _factory.Market.TryGetNodeAsync(_operator, node);
        Assert.That((await Testbed.Json(found)).GetProperty("node").GetString(), Is.EqualTo(record!.Id));

        var none = await _factory.AsPlatform().GetAsync($"{Lane}/queries/get-gateway-node?key_hash={Keys.Sha256Hex(_renterKey)}");
        Assert.That(none.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    [Test]
    public async Task The_recipes_say_it_is_an_order_and_what_a_host_can_read()
    {
        foreach (var said in new[]
        {
            await (await _agent.GetAsync($"/api/best/tenants/{_renter}/workflows/io.windlet.workflows.serve-a-model")).Content.ReadAsStringAsync(),
            await (await _agent.GetAsync($"/api/best/tenants/{_renter}/commands/run-job/1.0")).Content.ReadAsStringAsync()
        })
        {
            Assert.That(said, Does.Contain("not a managed endpoint").And.Contain("no failover").And.Contain("On the consumer tier, the host can read this traffic as it happens, prompts and answers included."));
            Assert.That(said, Does.Contain("0.0.0.0"), "a server bound to loopback is never reached");
        }
    }
}
