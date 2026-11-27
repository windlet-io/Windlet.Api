using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Windlet.Api.Middleware;
using Windlet.Contracts.Model.Platform;
using Windlet.Services.Platform;

namespace Windlet.Tests;

/// <summary>What the review of 2026-10-23 found, each pinned: a node is the platform's by id, the bill is the platform's clock, a node's facts are idempotent, a query's parameters are held to its schema.</summary>
[TestFixture]
public class ReviewTests
{
    private WindletServerFactory _factory = null!;

    [SetUp]
    public void SetUp() => _factory = new WindletServerFactory();

    [TearDown]
    public void TearDown() => _factory.Dispose();

    private const string Card = "NVIDIA GeForce RTX 5090";

    private static readonly object Rtx = new
    {
        id = "gpu-0", vendor = "nvidia", name = Card,
        memory = new { total_bytes = 32L * 1024 * 1024 * 1024, free_bytes = 32L * 1024 * 1024 * 1024 },
        compute = new[] { new { api = "cuda", version = "13.0" } }, temperature_c = 36, power_w = 24, utilisation_pct = 0, availability = new { state = "free" }
    };

    private static object Fact(string type, string order, string node, object data, string? id = null, DateTime? time = null) => new
    {
        specversion = "1.0", id = id ?? Guid.NewGuid().ToString(), source = $"best-peer/{node}", type, time = (time ?? DateTime.UtcNow).ToString("O"), datacontenttype = "application/json",
        correlationid = order, data
    };

    private static Task<HttpResponseMessage> Readings(HttpClient node, string account, string name) => node.PostAsync($"/api/best/tenants/{account}/commands",
        Testbed.Envelope("report-readings", "ReportReadings", new { TenantId = account, Node = name, Driver = "580.95", Contract = 2, Devices = new[] { Rtx }, HostMemoryBytes = 64L * 1024 * 1024 * 1024 }));

    private static Task<HttpResponseMessage> Facts(HttpClient node, string account, string name, params object[] facts) => node.PostAsync($"/api/best/tenants/{account}/commands",
        Testbed.Envelope("report-facts", "ReportFacts", new { TenantId = account, Node = name, Facts = facts }));

    private static async Task<string> Order(HttpClient agent, string account, object? deadline = null)
    {
        var id = Guid.NewGuid().ToString();
        var sent = await agent.PostAsync($"/api/best/tenants/{account}/commands",
            Testbed.Envelope("run-job", "RunJob", new { CorrelationId = id, TenantId = account, Model = Card, Image = "ghcr.io/example/x:1", DeadlineSeconds = deadline }));
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), await sent.Content.ReadAsStringAsync());
        return id;
    }

    private async Task<JsonElement> OrderView(HttpClient agent, string account, string id) =>
        (await Testbed.Json(await agent.GetAsync($"/api/best/tenants/{account}/queries/get-orders"))).GetProperty("orders").EnumerateArray().Single(o => o.GetProperty("order").GetString() == id);

    /// <summary>A's order placed on A's node (B's node is kept down so placement is A's).</summary>
    private async Task<(string Account, HttpClient Agent, HttpClient Node, string OrderId)> PlacedOnOwnNode(string nodeName)
    {
        var account = Guid.NewGuid().ToString();
        var agent = _factory.WithKey(await Testbed.KeyFor(_factory, account));
        var (key, _, _) = await Testbed.NodeKeyFor(_factory, account, nodeName);
        var node = _factory.WithKey(key);
        Assert.That((await Readings(node, account, nodeName)).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        var orderId = await Order(agent, account);
        _factory.Market.Place(orderId, account, nodeName);
        return (account, agent, node, orderId);
    }

    [Test]
    public async Task A_node_is_the_platforms_by_id_so_another_accounts_node_of_the_same_name_cannot_touch_the_order()
    {
        var (a, agentA, _, orderId) = await PlacedOnOwnNode("lab-a");
        var b = Guid.NewGuid().ToString();
        var (keyB, _, _) = await Testbed.NodeKeyFor(_factory, b, "lab-a");
        using var nodeB = _factory.WithKey(keyB);
        var forged = await Facts(nodeB, b, "lab-a", Fact("JobFailed", orderId, "lab-a", new { job = orderId, peer = "lab-a", reason = "forged" }));
        Assert.That(forged.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), await forged.Content.ReadAsStringAsync());
        Assert.That((await OrderView(agentA, a, orderId)).GetProperty("phase").GetString(), Is.Not.EqualTo("ended"));
        using var agentB = _factory.WithKey(await Testbed.KeyFor(_factory, b));
        var theirs = await Testbed.Json(await agentB.GetAsync($"/api/best/tenants/{b}/queries/get-node?node=lab-a"));
        Assert.That(theirs.GetProperty("workloads").GetArrayLength(), Is.EqualTo(0), "A's order is on A's lab-a, not B's");
        Assert.That(_factory.Market.SentOf("report-facts"), Is.Empty, "a refused batch is never sent to the market");
        agentA.Dispose();
    }

    [Test]
    public async Task A_stop_of_an_order_placed_on_a_node_asks_the_node_and_waits_for_its_word()
    {
        var (a, agent, node, orderId) = await PlacedOnOwnNode("lab-a");
        var stopped = await agent.PostAsync($"/api/best/tenants/{a}/commands", Testbed.Envelope("stop-job", "StopJob", new { CorrelationId = orderId, TenantId = a }));
        Assert.That(stopped.StatusCode, Is.EqualTo(HttpStatusCode.Created));
        var asked = await Testbed.ReadStreamAsync(node, $"/api/best/tenants/{a}/events/stream", events => events.Any(e => e.Type() == "JobStopping"), TimeSpan.FromSeconds(3), lastEventId: "0");
        Assert.That(asked.Select(e => e.Type()), Does.Contain("JobStopping"), "the node is told, before ImagePulling or not");
        Assert.That((await OrderView(agent, a, orderId)).GetProperty("phase").GetString(), Is.Not.EqualTo("ended"), "the order waits for the node's JobStopped");
        var confirmed = await Facts(node, a, "lab-a", Fact("JobStopped", orderId, "lab-a", new { job = orderId, peer = "lab-a", reason = "stopped by its client" }));
        Assert.That(confirmed.StatusCode, Is.EqualTo(HttpStatusCode.Created));
        var view = await OrderView(agent, a, orderId);
        Assert.That(view.GetProperty("outcome").GetString(), Is.EqualTo("stopped"));
        agent.Dispose(); node.Dispose();
    }

    [Test]
    public async Task A_fact_told_twice_is_re_told_once_and_a_fact_after_the_end_is_accepted_and_dropped()
    {
        var (a, agent, node, orderId) = await PlacedOnOwnNode("lab-a");
        var started = Fact("JobStarted", orderId, "lab-a", new { job = "j-1", order = orderId, peer = "lab-a", device = "gpu-0" }, id: "fact-1");
        Assert.That((await Facts(node, a, "lab-a", started)).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        Assert.That((await Facts(node, a, "lab-a", started)).StatusCode, Is.EqualTo(HttpStatusCode.Created), "a redelivery is accepted");
        Assert.That((await Facts(node, a, "lab-a", Fact("JobFinished", orderId, "lab-a", new { job = "j-1", order = orderId, peer = "lab-a", exit_code = 0 }))).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        var late = await Facts(node, a, "lab-a", Fact("JobStarted", orderId, "lab-a", new { job = "j-1", order = orderId, peer = "lab-a" }, id: "fact-9"));
        Assert.That(late.StatusCode, Is.EqualTo(HttpStatusCode.Created), "accepted: the node cannot know the order ended");
        var events = _factory.Events.All(a).Select(e => e.Envelope["type"]!.GetValue<string>()).Where(t => t is "JobStarted" or "JobFinished").ToList();
        Assert.That(events, Is.EqualTo(new[] { "JobStarted", "JobFinished" }), "once each, nothing after the end");
        agent.Dispose(); node.Dispose();
    }

    [Test]
    public void A_size_is_placed_only_where_its_floors_are_met()
    {
        var medium = new Size("medium", null, 24L * 1024 * 1024 * 1024, new Compute("cuda", "12.8"), null, 1, 0.0001, null);
        JsonObject Device(string api, string version, long gib) => new()
        {
            ["id"] = "gpu-0", ["memory"] = new JsonObject { ["total_bytes"] = gib * 1024 * 1024 * 1024, ["free_bytes"] = gib * 1024 * 1024 * 1024 },
            ["compute"] = new JsonArray(new JsonObject { ["api"] = api, ["version"] = version })
        };
        Assert.That(Placement.Fits(Device("cuda", "13.0", 32), medium), Is.True);
        Assert.That(Placement.Fits(Device("cuda", "12.8", 32), medium), Is.True);
        Assert.That(Placement.Fits(Device("cuda", "11.0", 32), medium), Is.False, "the compute version is a floor");
        Assert.That(Placement.Fits(Device("cuda", "12.10", 32), medium), Is.True, "dotted numbers, not text");
        Assert.That(Placement.Fits(Device("rocm", "6.0", 32), medium), Is.False);
        Assert.That(Placement.Fits(Device("cuda", "13.0", 16), medium), Is.False, "the memory is a floor");
        JsonObject Reports(long bytes) { var d = Device("cuda", "13.0", 0); d["memory"]!["total_bytes"] = bytes; return d; }
        var large = medium with { Name = "large", MemoryBytes = 32L * 1024 * 1024 * 1024 };
        Assert.That(Placement.Fits(Reports(34190917632L), large), Is.True, "an RTX 5090 reports 31.84 GiB: what the driver keeps never takes a card off its size");
        Assert.That(Placement.Fits(Reports(25757220864L), medium), Is.True, "nor does it a 24 GB card's, at 23.99 GiB");
        Assert.That(Placement.Fits(Reports(26039500800L), large), Is.False, "a 24 GB card is not a large one");
        Assert.That(Placement.Fits(Reports(24L * 1024 * 1024 * 1024 * 97 / 100 - 1), medium), Is.False, "3% short is the most a device may be");
        var node = new NodeRecord { Id = "n-1", Name = "lab-a", AccountId = "t-1" };
        Assert.That(Placement.Gives(node, medium), Is.True, "medium here has no host floor");
        large = large with { HostMemoryBytes = 64L * 1024 * 1024 * 1024 };
        Assert.That(Placement.Gives(node, large), Is.False, "a node that did not say gives no more than small's");
        node.HostMemoryBytes = 31586676736L;
        Assert.That(Placement.Gives(node, large), Is.False, "29.4 GiB is under 64");
        node.HostMemoryBytes = 64L * 1024 * 1024 * 1024;
        Assert.That(Placement.Gives(node, large), Is.True);
        Assert.That(Placement.VersionAtLeast("12", "12.8"), Is.False);
        Assert.That(Placement.VersionAtLeast(null, null), Is.True);
    }

    [Test]
    public void A_size_is_available_now_only_where_the_host_memory_the_nodes_jobs_share_still_holds_its_floor_after_its_live_orders()
    {
        const long GiB = 1024L * 1024 * 1024;
        var small = new Size("small", null, 8 * GiB, new Compute("cuda", "12"), 16 * GiB, 1, 0.00004, null);
        var medium = new Size("medium", null, 24 * GiB, new Compute("cuda", "12.8"), 32 * GiB, 1, 0.00011, null);
        JsonObject Device(string id) => new()
        {
            ["id"] = id, ["memory"] = new JsonObject { ["total_bytes"] = 40 * GiB, ["free_bytes"] = 40 * GiB },
            ["compute"] = new JsonArray(new JsonObject { ["api"] = "cuda", ["version"] = "12.8" })
        };
        var node = new NodeRecord { Id = "n-1", Name = "lab-a", AccountId = "t-1", State = NodeStates.Up, HostMemoryBytes = 48 * GiB, Devices = [Device("gpu-0"), Device("gpu-1"), Device("gpu-2")] };
        Order Live(string device, long? floor, string nodeId = "n-1") => new() { Id = Guid.NewGuid().ToString(), AccountId = "t-2", Size = "x", NodeId = nodeId, Device = device, HostMemoryBytes = floor };
        var menu = new Menu { Sizes = [small, medium] };

        Assert.That(Placement.Room(medium, menu, [node], []), Is.EqualTo((true, true)));
        Assert.That(Placement.Room(medium, menu, [node], [Live("gpu-0", 32 * GiB)]), Is.EqualTo((true, false)), "16 GiB left of 48, two devices free");
        Assert.That(Placement.Room(small, menu, [node], [Live("gpu-0", 32 * GiB)]), Is.EqualTo((true, true)), "small's 16 GiB still fits");
        Assert.That(Placement.Room(small, menu, [node], [Live("gpu-0", 32 * GiB), Live("gpu-1", 16 * GiB)]), Is.EqualTo((true, false)), "the pool is all held, a device still free");
        Assert.That(Placement.Room(small, menu, [node], [Live("gpu-0", 32 * GiB), Live("gpu-1", null)]), Is.EqualTo((true, true)), "an order queued before the floors holds none");
        var other = new NodeRecord { Id = "n-2", Name = "lab-b", AccountId = "t-1", State = NodeStates.Up, HostMemoryBytes = 32 * GiB, Devices = [Device("gpu-0")] };
        Assert.That(Placement.Room(medium, menu, [node, other], [Live("gpu-0", 32 * GiB)]), Is.EqualTo((true, true)), "another node's pool is its own");
        var silent = new NodeRecord { Id = "n-3", Name = "lab-c", AccountId = "t-1", State = NodeStates.Up, Devices = [Device("gpu-0"), Device("gpu-1")] };
        Assert.That(Placement.Room(small, menu, [silent], []), Is.EqualTo((false, false)),
            "a node whose readings name no host memory gives no size with a floor: a build from before it said, held anyway");
        Assert.That(Placement.Room(small with { HostMemoryBytes = null }, menu, [silent], []), Is.EqualTo((true, true)), "a size with no floor asks nothing of it");
    }

    [Test]
    public void A_sizes_room_counts_every_device_that_serves_it_so_a_card_booked_for_small_leaves_medium_and_large_too()
    {
        const long GiB = 1024L * 1024 * 1024;
        var small = new Size("small", null, 8 * GiB, new Compute("cuda", "12"), 16 * GiB, 1, 0.00004, null);
        var medium = new Size("medium", null, 24 * GiB, new Compute("cuda", "12.8"), 24 * GiB, 1, 0.00011, null);
        var large = new Size("large", null, 32 * GiB, new Compute("cuda", "12.8"), 28 * GiB, 1, 0.00019, null);
        var xlarge = new Size("xlarge", null, 80 * GiB, new Compute("cuda", "12"), 128 * GiB, 1, 0.0006, null);
        var menu = new Menu { Sizes = [small, medium, large, xlarge] };
        JsonObject Device(string id, long bytes, string state = "free") => new()
        {
            ["id"] = id, ["memory"] = new JsonObject { ["total_bytes"] = bytes, ["free_bytes"] = bytes },
            ["compute"] = new JsonArray(new JsonObject { ["api"] = "cuda", ["version"] = "13.0" }),
            ["availability"] = new JsonObject { ["state"] = state }
        };
        Order Live(string node, string device, long floor) => new() { Id = Guid.NewGuid().ToString(), AccountId = "t-2", Size = "x", NodeId = node, Device = device, HostMemoryBytes = floor };
        var cam = new NodeRecord { Id = "n-1", Name = "cam-01", AccountId = "t-1", State = NodeStates.Up, HostMemoryBytes = 30 * GiB, Devices = [Device("gpu-0", 34190917632L)] };
        var lab = new NodeRecord { Id = "n-2", Name = "lab-a", AccountId = "t-1", State = NodeStates.Up, HostMemoryBytes = 40 * GiB, Devices = [Device("gpu-0", 24 * GiB), Device("gpu-1", 24 * GiB)] };
        (int, int)[] Counts(IReadOnlyList<NodeRecord> nodes, IReadOnlyList<Order> live) => menu.Sizes.Select(s => Placement.Count(s, menu, nodes, live)).ToArray();

        Assert.That(Counts([cam, lab], []), Is.EqualTo(new[] { (3, 3), (3, 2), (1, 1), (0, 0) }),
            "the 5090 serves small, medium and large; lab-a's two 24 GB cards serve small and medium, but its 40 GiB hold one medium job at a time");
        Assert.That(Counts([cam, lab], [Live("n-1", "gpu-0", 16 * GiB)]), Is.EqualTo(new[] { (3, 2), (3, 1), (1, 0), (0, 0) }),
            "the 5090 booked for small is gone from medium and large too");
        Assert.That(Counts([cam, lab], [Live("n-2", "gpu-0", 24 * GiB)]), Is.EqualTo(new[] { (3, 2), (3, 1), (1, 1), (0, 0) }),
            "lab-a's 16 GiB left hold one more small job, not medium");
        Assert.That(Placement.Room(medium, menu, [lab], [Live("n-2", "gpu-0", 24 * GiB)]).AvailableNow, Is.False, "and get-menu's available_now says the same");

        cam.Devices = [Device("gpu-0", 34190917632L, "busy")];
        Assert.That(Placement.Count(large, menu, [cam], []), Is.EqualTo((1, 0)), "a card its owner is using serves large, and is not free");
        cam.State = NodeStates.Lost;
        Assert.That(Placement.Count(large, menu, [cam], []), Is.EqualTo((0, 0)), "a node that is not up serves nothing now");
        Assert.That(Placement.Room(large, menu, [cam], []), Is.EqualTo((true, false)), "though its size is still offered");
    }

    [Test]
    public void A_node_sells_every_size_it_meets_and_its_owner_reads_what_each_device_sells_as_and_what_stops_the_next()
    {
        const long GiB = 1024L * 1024 * 1024;
        var small = new Size("small", null, 8 * GiB, new Compute("cuda", "12"), 16 * GiB, 1, 0.00004, null);
        var medium = new Size("medium", null, 24 * GiB, new Compute("cuda", "12.8"), 24 * GiB, 1, 0.00011, null);
        var large = new Size("large", null, 32 * GiB, new Compute("cuda", "12.8"), 28 * GiB, 1, 0.00019, null);
        var xlarge = new Size("xlarge", null, 80 * GiB, new Compute("cuda", "12"), 128 * GiB, 1, 0.0006, null);
        var menu = new Menu { Sizes = [small, medium, large, xlarge] };
        JsonObject Device(string id, long bytes, string version = "13.0") => new()
        {
            ["id"] = id, ["memory"] = new JsonObject { ["total_bytes"] = bytes, ["free_bytes"] = bytes },
            ["compute"] = new JsonArray(new JsonObject { ["api"] = "cuda", ["version"] = version })
        };
        var cam = new NodeRecord { Id = "n-1", Name = "cam-01", AccountId = "t-1", State = NodeStates.Up, HostMemoryBytes = 16 * GiB, Devices = [Device("gpu-0", 34190917632L)] };

        var held = Placement.Sizes(cam, menu).Single();
        Assert.That(held.SellsAs, Is.EqualTo(new[] { "small" }), "16 GiB of host memory holds the RTX 5090 to small");
        Assert.That(held.Next!.Size, Is.EqualTo("medium"));
        Assert.That(held.Next.StoppedBy.Single(), Is.EqualTo(new Stop("host_memory", NeedsBytes: 24 * GiB, HasBytes: 16 * GiB)), "its card meets medium; its host memory does not");

        cam.HostMemoryBytes = 30 * GiB;
        var raised = Placement.Sizes(cam, menu).Single();
        Assert.That(raised.SellsAs, Is.EqualTo(new[] { "small", "medium", "large" }), "with the 30 GiB a 32 GB host gives, it is a large card, 0.5% short of 32 GiB");
        Assert.That(raised.Next!.Size, Is.EqualTo("xlarge"));
        Assert.That(raised.Next.StoppedBy.Select(st => st.Floor), Is.EqualTo(new[] { "device_memory", "host_memory" }));
        Assert.That(raised.Next.StoppedBy[0].NeedsBytes, Is.EqualTo((80 * GiB * 97 + 99) / 100), "the floor less what a driver keeps, rounded up");

        var disked = new Menu { Sizes = [small, medium, large with { DiskBytes = 100 * GiB }, xlarge with { DiskBytes = 200 * GiB }] };
        cam.FreeDiskBytes = 60 * GiB;
        var short_ = Placement.Sizes(cam, disked).Single();
        Assert.That(short_.SellsAs, Is.EqualTo(new[] { "small", "medium", "large" }), "sold as get-menu offers it, by the floors that stand: a free disk comes and goes with the jobs");
        Assert.That(Placement.Room(large with { DiskBytes = 100 * GiB }, disked, [cam], []).Offered, Is.True);
        Assert.That(short_.Next!.StoppedBy.Select(st => st.Floor), Is.EqualTo(new[] { "device_memory", "host_memory", "disk" }));
        Assert.That(short_.Next.StoppedBy[2], Is.EqualTo(new Stop("disk", NeedsBytes: 200 * GiB, HasBytes: 60 * GiB)), "the next size's disk against the node's latest free disk");
        cam.FreeDiskBytes = null;
        Assert.That(Placement.Sizes(cam, disked).Single().Next!.StoppedBy.Select(st => st.Floor), Is.EqualTo(new[] { "device_memory", "host_memory" }), "a node that says no free disk is not held to it");

        Assert.That(Placement.Room(small, menu, [cam], []), Is.EqualTo((true, true)), "small is sold on the large card: no card is kept for a larger size");

        var old = new NodeRecord { Id = "n-2", Name = "old", AccountId = "t-1", State = NodeStates.Up, HostMemoryBytes = 64 * GiB, Devices = [Device("gpu-0", 24 * GiB, "12.4")] };
        var stopped = Placement.Sizes(old, menu).Single();
        Assert.That(stopped.SellsAs, Is.EqualTo(new[] { "small" }));
        Assert.That(stopped.Next!.StoppedBy.Single(), Is.EqualTo(new Stop("compute", NeedsCompute: "cuda 12.8", HasCompute: "cuda 12.4")), "medium's memory it has; its CUDA is too old");
    }

    [Test]
    public async Task The_bill_runs_on_the_platforms_clock_not_the_nodes()
    {
        var (a, agent, node, orderId) = await PlacedOnOwnNode("lab-a");
        var longAgo = DateTime.UtcNow.AddHours(-10);
        Assert.That((await Facts(node, a, "lab-a", Fact("JobStarted", orderId, "lab-a", new { job = orderId, order = orderId, peer = "lab-a" }, time: longAgo))).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        var usage = await Testbed.Json(await agent.GetAsync($"/api/best/tenants/{a}/queries/get-usage"));
        var job = usage.GetProperty("jobs").EnumerateArray().Single(j => j.GetProperty("order").GetString() == orderId);
        Assert.That(job.GetProperty("seconds").GetDouble(), Is.LessThan(60), "a node's clock is its own");
        var retold = _factory.Events.All(a).Single(e => e.Envelope["type"]!.GetValue<string>() == "JobStarted").Envelope;
        Assert.That(retold["time"]!.GetValue<string>(), Is.EqualTo(longAgo.ToString("O")), "the fact itself is re-told as the node told it");

        var future = await Testbed.Json(await agent.GetAsync($"/api/best/tenants/{a}/queries/get-usage?to={Uri.EscapeDataString(DateTime.UtcNow.AddHours(5).ToString("O"))}"));
        Assert.That(future.GetProperty("jobs").EnumerateArray().Single().GetProperty("seconds").GetDouble(), Is.LessThan(60), "a window into the future bills nothing that has not happened");
        agent.Dispose(); node.Dispose();
    }

    [Test]
    public async Task A_querys_parameters_are_held_to_its_schema()
    {
        var a = Guid.NewGuid().ToString();
        using var agent = _factory.WithKey(await Testbed.KeyFor(_factory, a));
        foreach (var query in new[] { "get-orders?limit=9999", "get-orders?limit=0", "get-orders?limit=abc", "get-orders?bogus=1", "get-usage?between=now", "get-node?node=x&extra=1" })
        {
            var response = await agent.GetAsync($"/api/best/tenants/{a}/queries/{query}");
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), query);
            var error = (await Testbed.Json(response)).GetProperty("error");
            Assert.That(error.GetProperty("code").GetString(), Is.EqualTo("INVALID_PARAMETER"), query);
            Assert.That(error.GetProperty("message").GetString(), Does.Contain("GET /queries/"), query);
        }
        Assert.That((await agent.GetAsync($"/api/best/tenants/{a}/queries/get-orders?limit=5&phase=ended")).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        using var anyone = _factory.CreateClient();
        Assert.That((await anyone.GetAsync("/api/best/public/queries/get-onboarding-info?cloud=x")).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
    }

    [Test]
    public async Task Wrong_codes_looked_up_count_against_the_person_and_the_code_is_never_logged()
    {
        var a = Guid.NewGuid().ToString();
        using var person = _factory.WithSession(a);
        for (var i = 0; i < 5; i++)
            Assert.That((await person.GetAsync($"/api/best/tenants/{a}/queries/get-registration?userCode=CDFG-HJK{i + 3}")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        var refused = await person.GetAsync($"/api/best/tenants/{a}/queries/get-registration?userCode=CDFG-HJKM");
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.TooManyRequests));
        Assert.That(refused.Headers.RetryAfter, Is.Not.Null);
        var decision = await person.PostAsync($"/api/best/tenants/{a}/commands",
            Testbed.Envelope("approve-registration", "ApproveRegistration", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = a, UserCode = "CDFG-HJKM" }));
        Assert.That(decision.StatusCode, Is.EqualTo(HttpStatusCode.TooManyRequests), "the lookups and the decisions share the count");

        Assert.That(RequestLoggingMiddleware.SafeQuery("?userCode=CDFG-HJKM&x=1"), Is.EqualTo("?userCode=[REDACTED]&x=1"));
        Assert.That(RequestLoggingMiddleware.SafeQuery("?access_token=bt1.abc"), Does.Not.Contain("bt1.abc"));
        Assert.That(RequestLoggingMiddleware.SafeBody("{\"answer\":{\"access_token\":\"k-1\"}}"), Does.Not.Contain("k-1"));
    }

    [Test]
    public void A_logged_body_is_cut_at_LoggedBodyLength_after_its_secrets_are_redacted_and_says_how_much_was_left_out()
    {
        // best-validate's 1 MB probe logged whole held CI's runner for half an hour on one line, and any caller could put such a line in the logs.
        var cut = RequestLoggingMiddleware.LoggedBodyLength;
        var big = "{\"data\":\"" + new string('x', 1_048_576) + "\"}";
        var secretAtTheCut = "{\"data\":\"" + new string('x', cut - 30) + "\",\"ProviderKey\":\"sk-a-model-key-of-forty-characters-long\"}";
        Assert.Multiple(() =>
        {
            Assert.That(RequestLoggingMiddleware.LoggedBody("{\"a\":1}"), Is.EqualTo("{\"a\":1}"));
            Assert.That(RequestLoggingMiddleware.LoggedBody(big), Is.EqualTo(big[..cut] + $"… ({big.Length - cut} more characters not logged)"));
            Assert.That(RequestLoggingMiddleware.LoggedBody(secretAtTheCut), Does.Not.Contain("sk-"));
            Assert.That(char.IsHighSurrogate(RequestLoggingMiddleware.LoggedBody(new string('x', cut - 1) + "😀")[cut - 1]), Is.False, "a surrogate pair is never split");
        });
    }

    [Test]
    public async Task The_events_source_filter_applies_and_a_deadline_written_as_a_whole_number_holds()
    {
        var (a, agent, node, orderId) = await PlacedOnOwnNode("lab-a");
        Assert.That((await Facts(node, a, "lab-a", Fact("JobStarted", orderId, "lab-a", new { job = orderId, order = orderId, peer = "lab-a" }))).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        var platformOnly = await Testbed.Json(await agent.GetAsync($"/api/best/tenants/{a}/events?source=io.windlet.platform"));
        Assert.That(platformOnly.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("source").GetString()).Distinct().Single(), Is.EqualTo("io.windlet.platform"));
        var nodeOnly = await Testbed.Json(await agent.GetAsync($"/api/best/tenants/{a}/events?source=best-peer/lab-a"));
        Assert.That(nodeOnly.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("type").GetString()), Is.EqualTo(new[] { "JobStarted" }));
        var streamed = await Testbed.ReadStreamAsync(agent, $"/api/best/tenants/{a}/events/stream?source=best-peer/lab-a", events => events.Count >= 1, TimeSpan.FromSeconds(2), lastEventId: "0");
        Assert.That(streamed.Select(e => e.Type()), Is.EqualTo(new[] { "JobStarted" }));

        var bounded = await Order(agent, a, deadline: 60.0);
        Assert.That(_factory.Market.Order(bounded)!.DeadlineSeconds, Is.EqualTo(60));
        var sentDeadline = _factory.Market.SentOf("run-job").Single(p => p["CorrelationId"]!.GetValue<string>() == bounded)["DeadlineSeconds"]!.ToJsonString();
        Assert.That(sentDeadline, Is.EqualTo("60"), "sent on as the integer its schema declares");
        agent.Dispose(); node.Dispose();
    }

    [Test]
    public async Task A_placement_reaches_the_node_it_names_by_id_and_another_accounts_order_stays_hidden_from_the_nodes_account()
    {
        // A and B each have a node called lab-a; only B's is up, so A's order goes to B's.
        var a = Guid.NewGuid().ToString();
        using var agentA = _factory.WithKey(await Testbed.KeyFor(_factory, a));
        var (keyA, _, _) = await Testbed.NodeKeyFor(_factory, a, "lab-a");
        using var nodeA = _factory.WithKey(keyA);
        Assert.That((await Readings(nodeA, a, "lab-a")).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        var b = Guid.NewGuid().ToString();
        var (keyB, _, _) = await Testbed.NodeKeyFor(_factory, b, "lab-a");
        using var nodeB = _factory.WithKey(keyB);
        Assert.That((await Readings(nodeB, b, "lab-a")).StatusCode, Is.EqualTo(HttpStatusCode.Created));

        var orderId = await Order(agentA, a);
        _factory.Market.Place(orderId, b, "lab-a");

        var heardByA = await Testbed.ReadStreamAsync(nodeA, $"/api/best/tenants/{a}/events/stream", events => events.Any(e => e.Type() == "JobPlaced"), TimeSpan.FromSeconds(1), lastEventId: "0");
        Assert.That(heardByA.Select(e => e.Type()), Does.Not.Contain("JobPlaced"), "A's own lab-a is not the node the order went to");
        var heardByB = await Testbed.ReadStreamAsync(nodeB, $"/api/best/tenants/{b}/events/stream", events => events.Any(e => e.Type() == "JobPlaced"), TimeSpan.FromSeconds(3), lastEventId: "0");
        Assert.That(heardByB.Select(e => e.Type()), Does.Contain("JobPlaced"));

        using var personB = _factory.WithSession(b);
        var bSees = await Testbed.Json(await personB.GetAsync($"/api/best/tenants/{b}/events?limit=200"));
        Assert.That(bSees.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("type").GetString()), Does.Not.Contain("JobPlaced"),
            "the node's account's person never reads another account's order, its image or its arguments");
        var bStream = await Testbed.ReadStreamAsync(personB, $"/api/best/tenants/{b}/events/stream", events => events.Any(e => e.Type() == "JobPlaced"), TimeSpan.FromSeconds(1), lastEventId: "0");
        Assert.That(bStream.Select(e => e.Type()), Does.Not.Contain("JobPlaced"));
    }

    [Test]
    public async Task A_node_cannot_tell_a_fact_as_the_platform_and_two_facts_without_a_shared_id_are_both_told()
    {
        var (a, agent, node, orderId) = await PlacedOnOwnNode("lab-a");
        var forged = await Facts(node, a, "lab-a", new
        {
            specversion = "1.0", id = Guid.NewGuid().ToString(), source = "io.windlet.platform", type = "ImagePulling", datacontenttype = "application/json",
            correlationid = orderId, data = new { job = orderId, peer = "lab-a", progress_pct = 10 }
        });
        Assert.That(forged.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), await forged.Content.ReadAsStringAsync());
        Assert.That((await Testbed.Json(forged)).GetProperty("error").GetProperty("message").GetString(), Does.Contain("source"));

        var noId = await Facts(node, a, "lab-a", new { specversion = "1.0", source = "best-peer/lab-a", type = "ImagePulling", correlationid = orderId, data = new { job = orderId } });
        Assert.That(noId.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "a CloudEvent carries its id: the schema says so");

        Assert.That((await Facts(node, a, "lab-a", Fact("ImagePulling", orderId, "lab-a", new { job = orderId, peer = "lab-a", progress_pct = 0 }))).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        Assert.That((await Facts(node, a, "lab-a", Fact("ImagePulling", orderId, "lab-a", new { job = orderId, peer = "lab-a", progress_pct = 50 }))).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        var pulling = _factory.Events.All(a).Where(e => e.Envelope["type"]!.GetValue<string>() == "ImagePulling").ToList();
        Assert.That(pulling, Has.Count.EqualTo(2), "two facts, two ids, both re-told");
        agent.Dispose(); node.Dispose();
    }

    [Test]
    public async Task The_node_that_ran_an_order_hears_its_end_when_the_platform_ends_it()
    {
        var (a, agent, node, orderId) = await PlacedOnOwnNode("lab-a");
        Assert.That((await Facts(node, a, "lab-a", Fact("JobStarted", orderId, "lab-a", new { job = orderId, order = orderId, peer = "lab-a" }))).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        // Silent past the bound: the market ends the order as lost, and the node, back, reads that end on its stream.
        _factory.Market.End(orderId, "lost", "the node that ran it was lost");
        var heard = await Testbed.ReadStreamAsync(node, $"/api/best/tenants/{a}/events/stream", events => events.Any(e => e.Type() == "JobFailed"), TimeSpan.FromSeconds(6), lastEventId: "0");
        var failed = heard.SingleOrDefault(e => e.Type() == "JobFailed");
        Assert.That(failed, Is.Not.Null, string.Join(",", heard.Select(e => e.Type())));
        Assert.That(failed!.Data.GetProperty("correlationid").GetString(), Is.EqualTo(orderId));
        agent.Dispose(); node.Dispose();
    }

    [Test]
    public async Task A_fact_with_an_empty_id_or_source_is_refused()
    {
        var (a, agent, node, orderId) = await PlacedOnOwnNode("lab-a");
        foreach (var (id, source) in new[] { ("", "best-peer/lab-a"), (Guid.NewGuid().ToString(), "") })
        {
            var refused = await Facts(node, a, "lab-a", new { specversion = "1.0", id, source, type = "JobStarted", correlationid = orderId, data = new { job = orderId } });
            Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), $"id '{id}', source '{source}'");
        }
        Assert.That(_factory.Market.SentOf("report-facts"), Is.Empty, "nothing of a refused batch is sent");
        Assert.That(_factory.Market.Order(orderId)!.Phase, Is.Not.EqualTo("running"));
        agent.Dispose(); node.Dispose();
    }

    [Test]
    public async Task A_public_query_ignores_the_token_a_client_carries()
    {
        using var anyone = _factory.CreateClient();
        Assert.That((await anyone.GetAsync("/api/best/public/queries/get-onboarding-info?access_token=abc")).StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    [Test]
    public async Task Another_accounts_order_placed_on_a_node_reaches_that_nodes_stream_and_a_revoked_node_takes_nothing()
    {
        var a = Guid.NewGuid().ToString();
        var (keyA, _, _) = await Testbed.NodeKeyFor(_factory, a, "lab-a");
        using var nodeA = _factory.WithKey(keyA);
        Assert.That((await Readings(nodeA, a, "lab-a")).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        var b = Guid.NewGuid().ToString();
        using var agentB = _factory.WithKey(await Testbed.KeyFor(_factory, b));
        var listening = Testbed.ReadStreamAsync(nodeA, $"/api/best/tenants/{a}/events/stream", events => events.Any(e => e.Type() == "JobPlaced"), TimeSpan.FromSeconds(5));
        await Task.Delay(150);
        await Testbed.OwnCardFor(_factory, b, "lab-b", model: Card);
        var orderId = await Order(agentB, b);
        _factory.Market.Place(orderId, a, "lab-a");
        var heard = await listening;
        var placed = heard.Single(e => e.Type() == "JobPlaced").Data;
        Assert.That(placed.GetProperty("correlationid").GetString(), Is.EqualTo(orderId), "the node's account's stream carries the placement it must act on");
        Assert.That(placed.GetProperty("data").GetProperty("peer").GetString(), Is.EqualTo("lab-a"));
        Assert.That((await Facts(nodeA, a, "lab-a", Fact("JobFinished", orderId, "lab-a", new { job = orderId, order = orderId, peer = "lab-a", exit_code = 0 }))).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        Assert.That((await OrderView(agentB, b, orderId)).GetProperty("outcome").GetString(), Is.EqualTo("finished"));

        using var person = _factory.WithSession(a);
        Assert.That((await person.PostAsync($"/api/best/tenants/{a}/commands", Testbed.Envelope("revoke-node-key", "RevokeNodeKey", new { TenantId = a, Node = "lab-a" }))).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        var shut = await nodeA.GetAsync($"/api/best/tenants/{a}/events/stream");
        Assert.That(shut.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), "a node without a key cannot read its stream");
        Assert.That(_factory.Market.Node(a, "lab-a")!.KeyHash, Is.Null, "and the market holds it keyless, so it places nothing there");
    }
}
