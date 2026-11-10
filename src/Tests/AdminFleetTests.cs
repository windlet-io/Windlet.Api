using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Windlet.Contracts;
using Windlet.Services.Platform;

namespace Windlet.Tests;

/// <summary>
/// get-fleet and get-fleet-node on the admin lane: every node of every account with its id, owner, devices and the orders on it, one
/// node in depth by its id or its name, the answers naming no args, email or key hash, and no account reading either.
/// </summary>
[TestFixture]
public class AdminFleetTests
{
    private const string Lane = "/api/best/tenants/platform-001";
    private const string Fleet = "fleet-001";
    private static readonly JsonObject Mig = JsonNode.Parse("""
        { "id": "MIG-0000-test", "vendor": "nvidia", "name": "NVIDIA A100-SXM4-80GB MIG 3g.40gb",
          "memory": { "total_bytes": 42144366592, "free_bytes": 18522046464 }, "compute": [{ "api": "cuda", "version": "13.0" }],
          "temperature_c": 41, "power_w": 77, "utilisation_pct": 12, "slicing": "mig", "isolation": "user-namespace",
          "availability": { "state": "busy", "reason": "running a workload" } }
        """)!.AsObject();

    private WindletServerFactory _factory = null!;
    private HttpClient _admin = null!;
    private string _host = null!;
    private string _renter = null!;
    private string _fleetNodeId = null!;
    private string _hostNodeId = null!;
    private string _fleetKeyHash = null!;

    [SetUp]
    public async Task SetUp()
    {
        var subject = Guid.NewGuid().ToString();
        _factory = new WindletServerFactory();
        _admin = _factory.WithAdminSession(subject);
        _host = Guid.NewGuid().ToString();
        _renter = Guid.NewGuid().ToString();
        _renterKey = null;
        await OnboardFleetNode("fleet-a1", "fleet-key");
        await Testbed.NodeKeyFor(_factory, _host, "host-b1");
        _fleetNodeId = FakeMarket.NodeIdOf(Fleet, "fleet-a1");
        _hostNodeId = FakeMarket.NodeIdOf(_host, "host-b1");
        _fleetKeyHash = Keys.Sha256Hex("fleet-key");
        await _factory.Market.PublishAsync(new NodeReadings(Fleet, _fleetNodeId, "fleet-a1", "580.95", new JsonArray(Mig.DeepClone()), DateTime.UtcNow, Build: "9a2921af55229be51762db476cc1422b2b3bffb5"));
        _factory.Market.Up(Fleet, "fleet-a1");
    }

    [TearDown]
    public void TearDown()
    {
        _admin.Dispose();
        _factory.Dispose();
    }

    private async Task OnboardFleetNode(string name, string key)
    {
        var sent = await _admin.PostAsync($"{Lane}/commands", Testbed.Envelope("onboard-node", "OnboardNode", new { Name = name }));
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), await sent.Content.ReadAsStringAsync());
        var script = (await Testbed.Json(sent)).GetProperty("answer").GetProperty("startup_script").GetString()!;
        var token = System.Text.RegularExpressions.Regex.Match(script, "WINDLET_ONBOARDING_TOKEN=(\\S+)").Groups[1].Value;
        var claimed = await _factory.CreateClient().PostAsJsonAsync(NodeOnboarding.ClaimPath, new { account = Fleet, node = name, token, key_hash = Keys.Sha256Hex(key) });
        Assert.That(claimed.StatusCode, Is.EqualTo(HttpStatusCode.OK), await claimed.Content.ReadAsStringAsync());
    }

    [Test]
    public async Task Onboard_node_says_in_its_description_and_its_answer_that_the_node_offers_networks_ports_and_landing_as_its_script_turns_them_on()
    {
        var sent = await _admin.PostAsync($"{Lane}/commands", Testbed.Envelope("onboard-node", "OnboardNode", new { Name = "fleet-offers" }));
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), await sent.Content.ReadAsStringAsync());
        var answer = (await Testbed.Json(sent)).GetProperty("answer");
        Assert.That(answer.GetProperty("startup_script").GetString(), Does.Contain("WINDLET_JOB_NETWORK=on"));
        Assert.That(answer.GetProperty("note").GetString(), Does.Contain(NodeOnboarding.Offers));
        var schema = File.ReadAllText(Path.Combine(Testbed.SrcDir(), "Api", "Schemas", "onboard-node", "1.0", "schema.json"));
        Assert.That(System.Text.Json.JsonDocument.Parse(schema).RootElement.GetProperty("description").GetString(), Does.Contain(NodeOnboarding.Offers), "an agent reads it before it sends the command (spec#272)");
    }

    [Test]
    public async Task Onboard_node_answers_from_the_menu_the_machine_each_offer_needs_and_names_the_offers_its_image_bound_sells_none_of()
    {
        foreach (var (name, value) in new[] { ("size.xlarge.image_room_bytes", 80L << 30), ("size.xlarge.download_bytes_per_second", 24_000_000L) })
        {
            var floor = await _admin.PostAsync($"{Lane}/commands", Testbed.Envelope("set-platform-setting", "SetPlatformSetting", new { Name = name, Value = value }));
            Assert.That(floor.StatusCode, Is.EqualTo(HttpStatusCode.Created), await floor.Content.ReadAsStringAsync());
        }
        var sent = await _admin.PostAsync($"{Lane}/commands", Testbed.Envelope("onboard-node", "OnboardNode", new { Name = "fleet-needs" }));
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), await sent.Content.ReadAsStringAsync());
        var answer = (await Testbed.Json(sent)).GetProperty("answer");
        var a100 = answer.GetProperty("needs").EnumerateArray().Single(n => n.GetProperty("offer").GetString() == "a100-80gb");
        Assert.Multiple(() =>
        {
            Assert.That(a100.GetProperty("disk_gib").GetInt64(), Is.EqualTo(50 + 80 + 150), "the system's, xlarge's 80 GiB image room and the offer's 150 GiB disk, made after the pull that held the 50 GiB floor (spec#272)");
            Assert.That((a100.GetProperty("memory_gib").GetInt64(), a100.GetProperty("job_memory_gib").GetInt64()), Is.EqualTo((56L, 48L)));
            Assert.That(a100.GetProperty("image_bound_gib").GetInt64(), Is.EqualTo(80));
            Assert.That(a100.GetProperty("link_bytes_per_second").GetInt64(), Is.EqualTo(24_000_000));
            Assert.That(answer.GetProperty("needs").GetArrayLength(), Is.EqualTo(4), "one per offer on the menu, and no own-card entry: the fleet's node takes no order by Model");
            Assert.That(answer.GetProperty("note").GetString(), Does.Contain("25 GiB (the node's default), the node sells none of a100-80gb (80 GiB)"), "the other sizes have no floor here");
            Assert.That(answer.GetProperty("needs").EnumerateArray().Single(n => n.GetProperty("offer").GetString() == "rtx-3090").GetProperty("link_bytes_per_second").ValueKind, Is.EqualTo(JsonValueKind.Null), "no floor, no link asked");
            Assert.That(answer.GetProperty("note").GetString(), Does.Not.Contain("200 GB"));
        });

        var bound = await _admin.PostAsync($"{Lane}/commands", Testbed.Envelope("onboard-node", "OnboardNode", new { Name = "fleet-needs-bound", ImageBoundGiB = 80, DiskFloorGiB = 200 }));
        Assert.That(bound.StatusCode, Is.EqualTo(HttpStatusCode.Created), await bound.Content.ReadAsStringAsync());
        var bounded = (await Testbed.Json(bound)).GetProperty("answer");
        Assert.That(bounded.GetProperty("note").GetString(), Does.Not.Contain("sells none of"), "an 80 GiB bound pulls every offer's image");
        Assert.That(bounded.GetProperty("needs").EnumerateArray().Single(n => n.GetProperty("offer").GetString() == "a100-80gb").GetProperty("disk_gib").GetInt64(),
            Is.EqualTo(50 + 80 + 200), "a floor named over the offer's disk is the one counted, the larger of the two");
    }

    [Test]
    public async Task Onboard_node_writes_the_owner_settings_it_is_given_into_the_script()
    {
        var sent = await _admin.PostAsync($"{Lane}/commands", Testbed.Envelope("onboard-node", "OnboardNode", new { Name = "fleet-small-disk", DiskFloorGiB = 20, ImageBoundGiB = 40, JobMemoryGiB = 17 }));
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), await sent.Content.ReadAsStringAsync());
        var answer = (await Testbed.Json(sent)).GetProperty("answer");
        var script = answer.GetProperty("startup_script").GetString()!;
        Assert.That(script, Does.Contain("WINDLET_DISK_FLOOR=20G").And.Contain("WINDLET_IMAGE_BOUND=40G").And.Contain("memory=17"));
        Assert.That(answer.GetProperty("note").GetString(), Does.Contain("17 GiB of the machine's memory").And.Contain("replaces those defaults").And.Not.Contain("less 8"));

        var refused = await _admin.PostAsync($"{Lane}/commands", Testbed.Envelope("onboard-node", "OnboardNode", new { Name = "fleet-no-disk", DiskFloorGiB = 0 }));
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "a floor of nothing is not what this is for");
        Assert.That(await refused.Content.ReadAsStringAsync(), Does.Contain("DiskFloorGiB"));

        var sellsNothing = await _admin.PostAsync($"{Lane}/commands", Testbed.Envelope("onboard-node", "OnboardNode", new { Name = "fleet-no-memory", JobMemoryGiB = 9 }));
        Assert.That(sellsNothing.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "job memory under the smallest size sells nothing");
        Assert.That(await sellsNothing.Content.ReadAsStringAsync(), Does.Contain("JobMemoryGiB").And.Contain("small").And.Contain("16 GiB"));
    }

    [Test]
    public async Task Onboard_node_refuses_an_image_bound_under_the_smallest_sizes_image_room_floor_the_nodes_default_among_them()
    {
        var unset = await _admin.PostAsync($"{Lane}/commands", Testbed.Envelope("onboard-node", "OnboardNode", new { Name = "fleet-no-floor" }));
        Assert.That(unset.StatusCode, Is.EqualTo(HttpStatusCode.Created), "no floor set: the node's default bound sells");

        var onlyXlarge = await _admin.PostAsync($"{Lane}/commands", Testbed.Envelope("set-platform-setting", "SetPlatformSetting", new { Name = "size.xlarge.image_room_bytes", Value = 80L << 30 }));
        Assert.That(onlyXlarge.StatusCode, Is.EqualTo(HttpStatusCode.Created), await onlyXlarge.Content.ReadAsStringAsync());
        Assert.That((await _admin.PostAsync($"{Lane}/commands", Testbed.Envelope("onboard-node", "OnboardNode", new { Name = "fleet-xlarge-floor" }))).StatusCode, Is.EqualTo(HttpStatusCode.Created),
            "the sizes with no floor still sell to the node's default bound (spec#272)");

        foreach (var (size, gib) in new[] { ("small", 30L), ("medium", 40L), ("large", 50L) })
        {
            var set = await _admin.PostAsync($"{Lane}/commands", Testbed.Envelope("set-platform-setting", "SetPlatformSetting", new { Name = $"size.{size}.image_room_bytes", Value = gib << 30 }));
            Assert.That(set.StatusCode, Is.EqualTo(HttpStatusCode.Created), await set.Content.ReadAsStringAsync());
        }
        var byDefault = await _admin.PostAsync($"{Lane}/commands", Testbed.Envelope("onboard-node", "OnboardNode", new { Name = "fleet-default-bound" }));
        Assert.That(byDefault.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "the node's 25 GiB default is under small's 30");
        Assert.That(await byDefault.Content.ReadAsStringAsync(), Does.Contain("ImageBoundGiB").And.Contain("25 GiB (the node's default)").And.Contain("small").And.Contain("30 GiB"));
        var meets = await _admin.PostAsync($"{Lane}/commands", Testbed.Envelope("onboard-node", "OnboardNode", new { Name = "fleet-room", ImageBoundGiB = 30 }));
        Assert.That(meets.StatusCode, Is.EqualTo(HttpStatusCode.Created), await meets.Content.ReadAsStringAsync());
    }

    private string? _renterKey;

    private async Task<string> Order(string size = "small", string image = "ghcr.io/example/render:1")
    {
        var key = _renterKey ??= await Testbed.KeyFor(_factory, _renter);
        using var agent = _factory.WithKey(key);
        var id = Guid.NewGuid().ToString();
        var sent = await agent.PostAsync($"/api/best/tenants/{_renter}/commands",
            Testbed.Envelope("run-job", "RunJob", new { CorrelationId = id, TenantId = _renter, Size = size, Image = image, Args = new[] { "--secret-flag" } }));
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), await sent.Content.ReadAsStringAsync());
        return id;
    }

    private async Task<JsonElement> Read(string path)
    {
        var response = await _admin.GetAsync(path);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), await response.Content.ReadAsStringAsync());
        return await Testbed.Json(response);
    }

    [Test]
    public async Task The_fleet_lists_every_node_of_every_account_with_its_id_owner_devices_and_the_orders_on_it_beside_what_it_already_served()
    {
        var placed = await Order();
        _factory.Market.Place(placed, Fleet, "fleet-a1", device: "MIG-0000-test");
        var waiting = await Order();

        var nodes = (await Read($"{Lane}/queries/get-fleet")).GetProperty("nodes").EnumerateArray().ToDictionary(n => n.GetProperty("name").GetString()!);
        Assert.That(nodes.Keys, Is.EquivalentTo(new[] { "fleet-a1", "host-b1" }));
        var fleet = nodes["fleet-a1"];
        Assert.Multiple(() =>
        {
            Assert.That(fleet.GetProperty("node_id").GetString(), Is.EqualTo(_fleetNodeId));
            Assert.That(fleet.GetProperty("owner").GetRawText(), Is.EqualTo("""{"kind":"fleet"}"""));
            Assert.That((fleet.GetProperty("status").GetString(), fleet.GetProperty("on_market").GetBoolean(), fleet.GetProperty("holds_key").GetBoolean(), fleet.GetProperty("fleet").GetBoolean()),
                Is.EqualTo(("onboarded", false, true, true)), "what it served before");
            Assert.That((fleet.GetProperty("state").GetString(), fleet.GetProperty("driver").GetString()), Is.EqualTo(("up", "580.95")));
            Assert.That(fleet.GetProperty("build").GetString(), Is.EqualTo("9a2921af55229be51762db476cc1422b2b3bffb5"), "the build the node runs, for the administrators");
            Assert.That(fleet.GetProperty("devices")[0].GetProperty("slicing").GetString(), Is.EqualTo("mig"), "the devices as the node reported them");
            var orders = fleet.GetProperty("orders").EnumerateArray().ToList();
            Assert.That(orders, Has.Count.EqualTo(1), "an order waiting for a node is on none");
            Assert.That((orders[0].GetProperty("order").GetString(), orders[0].GetProperty("account").GetString(), orders[0].GetProperty("size").GetString()), Is.EqualTo((placed, _renter, "small")));
            Assert.That((orders[0].GetProperty("phase").GetString(), orders[0].GetProperty("device").GetString(), orders[0].GetProperty("started_at").ValueKind), Is.EqualTo(("queued", "MIG-0000-test", JsonValueKind.Null)));
            Assert.That(waiting, Is.Not.EqualTo(placed));
            var host = nodes["host-b1"];
            Assert.That(host.GetProperty("node_id").GetString(), Is.EqualTo(_hostNodeId));
            Assert.That(host.GetProperty("owner").GetProperty("kind").GetString(), Is.EqualTo("hosted"));
            Assert.That(host.GetProperty("owner").GetProperty("account").GetString(), Is.EqualTo(_host));
            Assert.That((host.GetProperty("state").GetString(), host.GetProperty("orders").GetArrayLength(), host.GetProperty("devices").GetArrayLength()), Is.EqualTo(("registered", 0, 0)));
        });
    }

    [Test]
    public async Task The_fleet_says_what_each_device_is_sold_as_and_every_floor_that_stops_the_next_size_its_free_disk_among_them()
    {
        const long GiB = 1024L * 1024 * 1024;
        var a100 = new JsonObject
        {
            ["id"] = "GPU-a100", ["vendor"] = "nvidia", ["name"] = "NVIDIA A100-SXM4-80GB",
            ["memory"] = new JsonObject { ["total_bytes"] = 85_899_345_920L, ["free_bytes"] = 85_000_000_000L },
            ["compute"] = new JsonArray(new JsonObject { ["api"] = "cuda", ["version"] = "13.0" })
        };
        await _factory.Market.PublishAsync(new NodeReadings(Fleet, _fleetNodeId, "fleet-a1", "580.95", new JsonArray(a100), DateTime.UtcNow,
            HostMemoryBytes: 40 * GiB, FreeDiskBytes: 125_000_000_000L, ImageBoundBytes: 25L << 30));

        var listed = (await Read($"{Lane}/queries/get-fleet")).GetProperty("nodes").EnumerateArray().Single(n => n.GetProperty("name").GetString() == "fleet-a1");
        var node = (await Read($"{Lane}/queries/get-fleet-node?node={_fleetNodeId}")).GetProperty("node");
        foreach (var read in new[] { listed, node })
        {
            Assert.That(read.GetProperty("free_disk_bytes").GetInt64(), Is.EqualTo(125_000_000_000L));
            Assert.That(read.GetProperty("image_bound_bytes").GetInt64(), Is.EqualTo(25L << 30), "the largest image it pulls, as its readings said");
            var device = read.GetProperty("sizes").EnumerateArray().Single();
            Assert.That(device.GetProperty("device").GetString(), Is.EqualTo("GPU-a100"));
            Assert.That(device.GetProperty("sells_as").EnumerateArray().Select(s => s.GetString()), Is.EqualTo(new[] { "small", "medium", "large" }), "large's 100 GiB fits a 125 GB disk");
            var next = device.GetProperty("next");
            Assert.That(next.GetProperty("size").GetString(), Is.EqualTo("xlarge"));
            var stops = next.GetProperty("stopped_by").EnumerateArray().ToDictionary(s => s.GetProperty("floor").GetString()!);
            Assert.That(stops.Keys, Is.EquivalentTo(new[] { "host_memory", "disk" }), "the card meets xlarge; its node's host memory and disk do not");
            Assert.That((stops["host_memory"].GetProperty("needs_bytes").GetInt64(), stops["host_memory"].GetProperty("has_bytes").GetInt64()), Is.EqualTo((48 * GiB, 40 * GiB)));
            Assert.That((stops["disk"].GetProperty("needs_bytes").GetInt64(), stops["disk"].GetProperty("has_bytes").GetInt64()), Is.EqualTo((150 * GiB, 125_000_000_000L)));
        }

        await _factory.Market.PublishAsync(new NodeReadings(Fleet, _fleetNodeId, "fleet-a1", "580.95", new JsonArray(a100.DeepClone()), DateTime.UtcNow,
            HostMemoryBytes: 109 * GiB, FreeDiskBytes: 230_000_000_000L, ImageBoundBytes: 25L << 30));
        var a100Vm = (await Read($"{Lane}/queries/get-fleet-node?node={_fleetNodeId}")).GetProperty("node").GetProperty("sizes").EnumerateArray().Single();
        Assert.That(a100Vm.GetProperty("sells_as").EnumerateArray().Select(s => s.GetString()), Is.EqualTo(new[] { "small", "medium", "large", "xlarge" }),
            "a single-A100 80GB VM of 117 GiB, its jobs sharing all but the startup script's 8 GiB, sells xlarge");
        Assert.That(a100Vm.GetProperty("next").ValueKind, Is.EqualTo(JsonValueKind.Null));
    }

    [Test]
    public async Task The_next_sizes_disk_stop_on_the_fleet_and_the_hosts_page_is_the_disk_an_administrator_set_for_it()
    {
        const long GiB = 1024L * 1024 * 1024;
        JsonObject Card(string id) => new()
        {
            ["id"] = id, ["memory"] = new JsonObject { ["total_bytes"] = 85_899_345_920L, ["free_bytes"] = 85_000_000_000L },
            ["compute"] = new JsonArray(new JsonObject { ["api"] = "cuda", ["version"] = "13.0" })
        };
        await _factory.Market.PublishAsync(new NodeReadings(Fleet, _fleetNodeId, "fleet-a1", "580.95", new JsonArray(Card("GPU-a")), DateTime.UtcNow, HostMemoryBytes: 40 * GiB, FreeDiskBytes: 125_000_000_000L));
        await _factory.Market.PublishAsync(new NodeReadings(_host, _hostNodeId, "host-b1", "580.95", new JsonArray(Card("GPU-b")), DateTime.UtcNow, HostMemoryBytes: 40 * GiB, FreeDiskBytes: 125_000_000_000L));
        using var host = _factory.WithSession(_host);

        async Task<IReadOnlyList<string>> Stops()
        {
            var listed = (await Read($"{Lane}/queries/get-fleet")).GetProperty("nodes").EnumerateArray().Single(n => n.GetProperty("name").GetString() == "fleet-a1");
            var fleetNode = (await Read($"{Lane}/queries/get-fleet-node?node={_fleetNodeId}")).GetProperty("node");
            var own = (await Testbed.Json(await host.GetAsync($"/api/best/tenants/{_host}/queries/get-node?node=host-b1"))).GetProperty("node");
            return [.. new[] { listed, fleetNode, own }.Select(n => string.Join(",", n.GetProperty("sizes").EnumerateArray().Single().GetProperty("next").GetProperty("stopped_by").EnumerateArray()
                .Select(st => st.GetProperty("floor").GetString())))];
        }

        Assert.That(await Stops(), Is.All.EqualTo("host_memory,disk"), "xlarge's 150 GiB of menu.json is more than 125 GB free");
        var set = await _admin.PostAsync($"{Lane}/commands", Testbed.Envelope("set-platform-setting", "SetPlatformSetting", new { Name = "size.xlarge.disk_bytes", Value = 100 * GiB }));
        Assert.That(set.StatusCode, Is.EqualTo(HttpStatusCode.Created), await set.Content.ReadAsStringAsync());
        Assert.That(await Stops(), Is.All.EqualTo("host_memory"), "100 GiB set for xlarge fits it, on the fleet's pages and the host's own");
    }

    [Test]
    public async Task No_answer_of_the_fleet_names_an_orders_args_an_email_or_a_keys_hash()
    {
        _factory.Market.Place(await Order(), Fleet, "fleet-a1", device: "MIG-0000-test");
        var all = (await Read($"{Lane}/queries/get-fleet")).GetRawText() + (await Read($"{Lane}/queries/get-fleet-node?node={_fleetNodeId}")).GetRawText();
        Assert.That(all, Does.Not.Contain("secret-flag").And.Not.Contain("\"args\"").And.Not.Contain("example.test").And.Not.Contain("email").And.Not.Contain(_fleetKeyHash));
    }

    [Test]
    public async Task A_platform_with_no_nodes_has_an_empty_fleet_and_a_store_that_cannot_answer_is_a_503()
    {
        var subject = Guid.NewGuid().ToString();
        using var empty = new WindletServerFactory();
        using var client = empty.WithAdminSession(subject);
        Assert.That((await Testbed.Json(await client.GetAsync($"{Lane}/queries/get-fleet"))).GetProperty("nodes").GetArrayLength(), Is.Zero);

        _factory.Market.Readable = false;
        foreach (var path in new[] { $"{Lane}/queries/get-fleet", $"{Lane}/queries/get-fleet-node?node={_fleetNodeId}", $"{Lane}/queries/get-fleet-node?node=fleet-a1" })
            Assert.That((await _admin.GetAsync(path)).StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable), path);
    }

    [Test]
    public async Task A_node_in_depth_lists_its_jobs_live_first_then_the_newest_ended_with_their_image_and_ending()
    {
        var ended = await Order(image: "ghcr.io/example/old:1");
        _factory.Market.Place(ended, Fleet, "fleet-a1", device: "MIG-0000-test");
        _factory.Market.End(ended, "lost", "the node that ran it was lost");
        await Task.Delay(20);
        var live = await Order(size: "medium", image: "ghcr.io/example/new:1");
        _factory.Market.Place(live, Fleet, "fleet-a1", device: "MIG-0000-test");

        var answer = await Read($"{Lane}/queries/get-fleet-node?node={_fleetNodeId}");
        var jobs = answer.GetProperty("jobs").EnumerateArray().ToList();
        Assert.That(jobs.Select(j => j.GetProperty("order").GetString()), Is.EqualTo(new[] { live, ended }), "live first");
        Assert.Multiple(() =>
        {
            Assert.That((jobs[0].GetProperty("image").GetString(), jobs[0].GetProperty("phase").GetString(), jobs[0].GetProperty("outcome").ValueKind), Is.EqualTo(("ghcr.io/example/new:1", "queued", JsonValueKind.Null)));
            Assert.That((jobs[1].GetProperty("phase").GetString(), jobs[1].GetProperty("outcome").GetString(), jobs[1].GetProperty("reason").GetString(), jobs[1].GetProperty("account").GetString()),
                Is.EqualTo(("ended", "lost", "the node that ran it was lost", _renter)));
            Assert.That(jobs[1].GetProperty("ended_at").ValueKind, Is.EqualTo(JsonValueKind.String));
            Assert.That(answer.GetProperty("node").GetProperty("devices")[0].GetProperty("utilisation_pct").GetInt32(), Is.EqualTo(12), "its devices with their readings");
            Assert.That(answer.GetProperty("node").GetProperty("orders").GetArrayLength(), Is.EqualTo(1));
            Assert.That(answer.GetProperty("orders").EnumerateArray().Select(o => o.GetProperty("order").GetString()), Is.EquivalentTo(new[] { live, ended }), "the orders it served before");
        });
    }

    [Test]
    public async Task An_order_by_an_offer_on_a_node_names_what_it_asked_for_and_no_size_in_both_fleet_views()
    {
        using var agent = _factory.WithKey(_renterKey ??= await Testbed.KeyFor(_factory, _renter));
        var id = Guid.NewGuid().ToString();
        var sent = await agent.PostAsync($"/api/best/tenants/{_renter}/commands",
            Testbed.Envelope("run-job", "RunJob", new { CorrelationId = id, TenantId = _renter, Offer = "rtx-3090", Image = "ghcr.io/example/render:1" }));
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), await sent.Content.ReadAsStringAsync());
        _factory.Market.Place(id, Fleet, "fleet-a1", device: "MIG-0000-test");

        var onFleet = (await Read($"{Lane}/queries/get-fleet")).GetProperty("nodes").EnumerateArray().Single(n => n.GetProperty("name").GetString() == "fleet-a1").GetProperty("orders").EnumerateArray().Single();
        var inDepth = await Read($"{Lane}/queries/get-fleet-node?node={_fleetNodeId}");
        var listed = inDepth.GetProperty("orders").EnumerateArray().Single(o => o.GetProperty("order").GetString() == id);
        var onNode = inDepth.GetProperty("node").GetProperty("orders").EnumerateArray().Single();
        Assert.Multiple(() =>
        {
            foreach (var (view, o) in new[] { ("get-fleet", onFleet), ("get-fleet-node's orders", listed), ("get-fleet-node's node", onNode) })
                Assert.That((o.GetProperty("asked").GetString(), o.GetProperty("size").ValueKind), Is.EqualTo(("rtx-3090", JsonValueKind.Null)), view);
        });
    }

    [Test]
    public async Task A_node_is_read_by_its_id_or_its_name_and_a_name_on_an_account_needs_that_account()
    {
        Assert.That((await Read($"{Lane}/queries/get-fleet-node?node=fleet-a1")).GetProperty("node").GetProperty("node_id").GetString(), Is.EqualTo(_fleetNodeId), "the fleet's by its name");
        Assert.That((await Read($"{Lane}/queries/get-fleet-node?node={_hostNodeId}")).GetProperty("node").GetProperty("name").GetString(), Is.EqualTo("host-b1"), "any account's by its id");
        Assert.That((await Read($"{Lane}/queries/get-fleet-node?node=host-b1&account={_host}")).GetProperty("node").GetProperty("node_id").GetString(), Is.EqualTo(_hostNodeId));
        Assert.That((await Read($"{Lane}/queries/get-fleet-node?node={_hostNodeId}&account={_host}")).GetProperty("node").GetProperty("name").GetString(), Is.EqualTo("host-b1"));
        Assert.That((await _admin.GetAsync($"{Lane}/queries/get-fleet-node?node=host-b1")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "the fleet has no such node");
        Assert.That((await _admin.GetAsync($"{Lane}/queries/get-fleet-node?node={_hostNodeId}&account={Fleet}")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "the id of another account's node");
    }

    [Test]
    public async Task A_nodes_key_shows_its_label_and_dates_and_when_it_was_revoked_and_a_node_that_never_held_one_has_none()
    {
        var key = (await Read($"{Lane}/queries/get-fleet-node?node={_fleetNodeId}")).GetProperty("key");
        Assert.Multiple(() =>
        {
            Assert.That(key.GetProperty("label").GetString(), Is.EqualTo("fleet-a1"));
            Assert.That(key.GetProperty("created_at").ValueKind, Is.EqualTo(JsonValueKind.String));
            Assert.That(key.GetProperty("last_used_at").ValueKind, Is.EqualTo(JsonValueKind.String), "heard since the key was issued");
            Assert.That(key.GetProperty("revoked_at").ValueKind, Is.EqualTo(JsonValueKind.Null));
        });

        using var person = _factory.WithSession(_host);
        var revoked = await person.PostAsync($"/api/best/tenants/{_host}/commands", Testbed.Envelope("revoke-node-key", "RevokeNodeKey", new { TenantId = _host, Node = "host-b1" }));
        Assert.That(revoked.StatusCode, Is.EqualTo(HttpStatusCode.Created), await revoked.Content.ReadAsStringAsync());
        var after = (await Read($"{Lane}/queries/get-fleet-node?node={_hostNodeId}")).GetProperty("key");
        Assert.That((after.GetProperty("label").GetString(), after.GetProperty("created_at").ValueKind, after.GetProperty("revoked_at").ValueKind), Is.EqualTo(("host-b1", JsonValueKind.String, JsonValueKind.String)));

        var sent = await _admin.PostAsync($"{Lane}/commands", Testbed.Envelope("onboard-node", "OnboardNode", new { Name = "fleet-c1" }));
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), await sent.Content.ReadAsStringAsync());
        Assert.That((await Read($"{Lane}/queries/get-fleet-node?node=fleet-c1")).GetProperty("key").ValueKind, Is.EqualTo(JsonValueKind.Null), "onboarding: no key held and none revoked");
    }

    private async Task<(JsonElement Answer, string First, string Last)> NodeWithOrders(int ended)
    {
        var first = await Order();
        _factory.Market.Place(first, Fleet, "fleet-a1", device: "MIG-0000-test");
        var last = first;
        for (var i = 0; i < ended; i++)
        {
            last = await Order();
            _factory.Market.Place(last, Fleet, "fleet-a1", device: "MIG-0000-test");
            _factory.Market.End(last, "finished", "done");
        }
        return (await Read($"{Lane}/queries/get-fleet-node?node={_fleetNodeId}"), first, last);
    }

    [Test]
    public async Task A_node_with_more_orders_than_the_window_says_its_jobs_are_truncated_and_lists_the_newest()
    {
        var (answer, first, last) = await NodeWithOrders(Services.Queries.FleetQueries.RecentJobs + 1);
        Assert.That(answer.GetProperty("jobs_truncated").GetBoolean(), Is.True);
        var jobs = answer.GetProperty("jobs").EnumerateArray().Select(j => j.GetProperty("order").GetString()).ToList();
        Assert.That(jobs[0], Is.EqualTo(first), "the one still live is always listed");
        Assert.That(jobs, Does.Contain(last));
        Assert.That(jobs, Has.Count.EqualTo(Services.Queries.FleetQueries.RecentJobs + 1));
    }

    [Test]
    public async Task A_node_whose_only_order_past_the_window_is_live_lists_every_order_and_is_not_truncated()
    {
        var (answer, first, _) = await NodeWithOrders(Services.Queries.FleetQueries.RecentJobs);
        Assert.That(answer.GetProperty("jobs_truncated").GetBoolean(), Is.False, "the 201st order is the live one, listed anyway: nothing is cut");
        var jobs = answer.GetProperty("jobs").EnumerateArray().Select(j => j.GetProperty("order").GetString()).ToList();
        Assert.That((jobs.Count, jobs[0]), Is.EqualTo((Services.Queries.FleetQueries.RecentJobs + 1, first)));
    }

    [Test]
    public async Task The_owner_reads_the_fleet_tenant_as_the_Synchroniser_reads_a_partition_trimmed_and_in_lower_case()
    {
        var subject = Guid.NewGuid().ToString();
        using var other = new WindletServerFactory();
        other.Settings["FleetTenantId"] = "Fleet-001 ";
        await Testbed.NodeKeyFor(other, Fleet, "fleet-a1");
        using var client = other.WithAdminSession(subject);
        var nodes = (await Testbed.Json(await client.GetAsync($"{Lane}/queries/get-fleet"))).GetProperty("nodes");
        Assert.That(nodes[0].GetProperty("owner").GetRawText(), Is.EqualTo("""{"kind":"fleet"}"""));
    }

    [Test]
    public async Task An_unknown_node_is_a_404_and_a_missing_or_unknown_parameter_a_400_that_names_it()
    {
        var unknown = await _admin.GetAsync($"{Lane}/queries/get-fleet-node?node={Guid.NewGuid()}");
        Assert.That(unknown.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That((await Testbed.Json(unknown)).GetProperty("error").GetProperty("code").GetString(), Is.EqualTo("NODE_NOT_FOUND"));
        var missing = await _admin.GetAsync($"{Lane}/queries/get-fleet-node");
        Assert.That(missing.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await missing.Content.ReadAsStringAsync(), Does.Contain("node"));
        var extra = await _admin.GetAsync($"{Lane}/queries/get-fleet?account={_renter}");
        Assert.That(extra.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await extra.Content.ReadAsStringAsync(), Does.Contain("account"));
    }
}
