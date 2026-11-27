using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Windlet.Contracts;
using Windlet.Services;

namespace Windlet.Tests;

/// <summary>
/// The telemetry on the events stream (behavioralstate/spec#151, #158): the menu on every account's stream, as it stands when the
/// stream opens and each time it changes, so a page never shows a size taken or a node gone; every node's readings on the admin
/// lane's, at most once a second a node. Neither is a fact: no id, never in the log, never for a node's credential or a stream
/// filtered to one correlation.
/// </summary>
// Its tests run in parallel, each on an instance and a host of its own (spec#320): a watch reads until what it waits for is told and a
// quiet tail after it (Tail), so a busy machine only makes it longer. A test whose timing is what it proves runs alone ([NonParallelizable]).
[TestFixture]
[FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
[Parallelizable(ParallelScope.Children)]
public class LiveStreamTests
{
    private const string Lane = "/api/best/tenants/platform-001";
    private WindletServerFactory _factory = null!;

    private static readonly object Rtx = new
    {
        id = "gpu-0", vendor = "nvidia", name = "NVIDIA GeForce RTX 5090",
        memory = new { total_bytes = 32L * 1024 * 1024 * 1024, free_bytes = 32L * 1024 * 1024 * 1024 },
        compute = new[] { new { api = "cuda", version = "13.0" } }, utilisation_pct = 0, availability = new { state = "free" }
    };

    [SetUp]
    public void SetUp() => _factory = new WindletServerFactory();

    /// <summary>How long a watch reads on once what it waits for is told: past the feeder's second read, which would tell anything more.</summary>
    private static TimeSpan Tail => LiveTelemetryFeeder.Confirm + TimeSpan.FromMilliseconds(300);

    /// <summary>The longest a watch waits for what it waits for; a watch that is told it returns a Tail later.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(15);

    /// <summary>A stream watched until what it waits for is told and a Tail after it, returned once the stream has told the menu it
    /// opens with, so what the test does next is told after it whatever the machine's load.</summary>
    private static async Task<Task<List<Testbed.SseEvent>>> WatchAsync(HttpClient client, string url, Func<List<Testbed.SseEvent>, bool> until, TimeSpan? timeout = null)
    {
        var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Opened by its first menu, never by a fact told before it (the account's own key, say): a node registered before that menu
        // would be in it, and the menu it opens with never told.
        var watching = Testbed.ReadStreamAsync(client, url, until, timeout ?? Patience, telemetry: true, quiet: Tail, opened: opened, opensOn: e => e.Type() == LiveTelemetry.MenuType);
        await Task.WhenAny(opened.Task, watching, Task.Delay(Patience));
        return watching;
    }

    private static List<Testbed.SseEvent> Menus(List<Testbed.SseEvent> events) => events.Where(e => e.Type() == LiveTelemetry.MenuType).ToList();

    /// <summary>Until the stream has told this many menus.</summary>
    private static Func<List<Testbed.SseEvent>, bool> MenusTold(int count) => e => Menus(e).Count >= count;

    /// <summary>Until the last menu told is this one.</summary>
    private static Func<List<Testbed.SseEvent>, bool> LastMenu(Func<Testbed.SseEvent, bool> holds) => e => Menus(e) is { Count: > 0 } m && holds(m[^1]);

    [TearDown]
    public void TearDown() => _factory.Dispose();

    private static readonly object Rtx1 = new
    {
        id = "gpu-1", vendor = "nvidia", name = "NVIDIA GeForce RTX 5090",
        memory = new { total_bytes = 32L * 1024 * 1024 * 1024, free_bytes = 32L * 1024 * 1024 * 1024 },
        compute = new[] { new { api = "cuda", version = "13.0" } }, utilisation_pct = 0, availability = new { state = "free" }
    };

    private static readonly object BusyRtx = new
    {
        id = "gpu-0", vendor = "nvidia", name = "NVIDIA GeForce RTX 5090",
        memory = new { total_bytes = 32L * 1024 * 1024 * 1024, free_bytes = 32L * 1024 * 1024 * 1024 },
        compute = new[] { new { api = "cuda", version = "13.0" } }, utilisation_pct = 90, availability = new { state = "busy" }
    };

    /// <summary>The card an order of the watching account names (spec#373): too small for any size, offer or filter and never up, so it moves
    /// no menu; the fake market places the order on the host's node, whose card the menu counts.</summary>
    private const string OwnCard = "NVIDIA T400 4GB";

    /// <summary>The order's disk: small's, so what a placed order holds of a node's free disk is what it always was.</summary>
    private const long OrderDisk = 20L * 1024 * 1024 * 1024;

    private Task OwnCardOf(string account) => Testbed.OwnCardFor(_factory, account, "own-card", model: OwnCard, memoryBytes: 4L * 1024 * 1024 * 1024, up: false);

    private static Task<HttpResponseMessage> Readings(HttpClient node, string account, string name, object? device = null, long? freeDisk = null, bool? jobLand = null, bool? jobPort = null) => node.PostAsync($"/api/best/tenants/{account}/commands",
        Testbed.Envelope("report-readings", "ReportReadings", new { TenantId = account, Node = name, JobLand = jobLand, JobPort = jobPort, Driver = "580.95", Contract = 2, Devices = new[] { device ?? Rtx }, HostMemoryBytes = 64L * 1024 * 1024 * 1024, FreeDiskBytes = freeDisk }));

    /// <summary>An account watching its stream, a node of another account up with its card free, and the menu told so.</summary>
    private async Task<(Task<List<Testbed.SseEvent>> Watching, HttpClient Node, string Host, HttpClient Agent, string Account)> UpAsync(string name, Func<List<Testbed.SseEvent>, bool> until, TimeSpan? timeout = null)
    {
        var account = Guid.NewGuid().ToString();
        var agent = _factory.WithKey(await Testbed.KeyFor(_factory, account));
        await OwnCardOf(account);
        var watching = await WatchAsync(agent, $"/api/best/tenants/{account}/events/stream", until, timeout);
        var host = Guid.NewGuid().ToString();
        var (key, _, _) = await Testbed.NodeKeyFor(_factory, host, name);
        var node = _factory.WithKey(key);
        Assert.That((await Readings(node, host, name)).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        _factory.Market.Up(host, name);
        _factory.Events.Tell(AdminFeed.Tenant, "NodeStateChanged", new JsonObject { ["node"] = name, ["state"] = "up" }, name);
        await Task.Delay(500);
        return (watching, node, host, agent, account);
    }

    /// <summary>A node up with its card free, an order of the watching account queued for it, and the account's stream opened
    /// once the reading's own reads are past, so nothing but a fact moves the menu.</summary>
    private async Task<(Task<List<Testbed.SseEvent>> Watching, HttpClient Node, string Host, string Account, string Order)> OrderedAsync(string name, TimeSpan? watch = null)
    {
        var (_, node, host, agent, account) = await UpAsync(name, _ => false, TimeSpan.FromSeconds(1));
        var id = Guid.NewGuid().ToString();
        var ordered = await agent.PostAsync($"/api/best/tenants/{account}/commands",
            Testbed.Envelope("run-job", "RunJob", new { CorrelationId = id, TenantId = account, Model = OwnCard, DiskBytes = OrderDisk, Image = "ghcr.io/example/x:1" }));
        Assert.That(ordered.StatusCode, Is.EqualTo(HttpStatusCode.Created), await ordered.Content.ReadAsStringAsync());
        await Task.Delay(LiveTelemetryFeeder.Confirm + TimeSpan.FromMilliseconds(500));
        var watching = Testbed.ReadStreamAsync(agent, $"/api/best/tenants/{account}/events/stream",
            e => e.Count(x => x.Type() == LiveTelemetry.MenuType) >= 2, watch ?? TimeSpan.FromSeconds(6), telemetry: true);
        await Task.Delay(300);
        _factory.Market.Unrefreshed = true;
        return (watching, node, host, account, id);
    }

    private void Placed(string id, string host, string name, string account)
    {
        _factory.Market.Place(id, host, name);
        _factory.Events.Tell(AdminFeed.Tenant, "JobPlaced", new JsonObject { ["order"] = id, ["account"] = account }, id);
    }

    [Test]
    [NonParallelizable] // its timing is what it proves, so a busy machine must not stretch it
    public async Task A_fact_moves_the_menu_within_a_second_with_the_index_refreshed_before_the_read()
    {
        var (watching, node, host, account, id) = await OrderedAsync("lab-f");
        try
        {
            var told = System.Diagnostics.Stopwatch.StartNew();
            Placed(id, host, "lab-f", account);
            var toldMenus = (await watching).Where(e => e.Type() == LiveTelemetry.MenuType).ToList();
            var menus = toldMenus.Select(Small).ToList();
            told.Stop();
            Assert.That(menus, Is.EqualTo(new[] { (true, true), (true, false) }),
                "the menu as the stream opens, then small taken by the order: seen only because the index was refreshed before the read");
            Assert.That(toldMenus.Select(Room), Is.EqualTo(new[] { (1.0, 1, 1), (0.0, 1, 0) }), "its room with it: a stream is signed in, so it counts the devices");
            Assert.That(told.Elapsed, Is.LessThan(TimeSpan.FromSeconds(1)), "a fact is read at once");
        }
        finally
        {
            _factory.Market.Unrefreshed = false;
            node.Dispose();
        }
    }

    [Test]
    [NonParallelizable] // its timing is what it proves, so a busy machine must not stretch it
    public async Task A_refresh_that_failed_is_asked_for_again_so_the_fact_still_moves_the_menu()
    {
        var (watching, node, host, account, id) = await OrderedAsync("lab-g");
        try
        {
            _factory.Market.Refreshable = false;
            var before = _factory.Market.Refreshes;
            Placed(id, host, "lab-g", account);
            for (var waited = 0; _factory.Market.Refreshes == before && waited < 3000; waited += 20) await Task.Delay(20);
            Assert.That(_factory.Market.Refreshes, Is.GreaterThan(before), "the fact's refresh was tried, and failed");
            _factory.Market.Refreshable = true;
            var menus = (await watching).Where(e => e.Type() == LiveTelemetry.MenuType).Select(Small).ToList();
            Assert.That(menus, Is.EqualTo(new[] { (true, true), (true, false) }),
                "the read after the failed refresh missed the order; the retry refreshes and tells it, with no other change");
            Assert.That(_factory.Market.Refreshes - before, Is.GreaterThanOrEqualTo(2), "the retry refreshed again");
        }
        finally
        {
            _factory.Market.Refreshable = true;
            _factory.Market.Unrefreshed = false;
            node.Dispose();
        }
    }

    [Test]
    [NonParallelizable] // its timing is what it proves, so a busy machine must not stretch it
    public async Task A_refresh_that_never_answers_is_given_up_after_a_few_tries_and_reads_nothing_more()
    {
        var (watching, node, host, account, id) = await OrderedAsync("lab-h", (LiveTelemetryFeeder.RefreshTries + 3) * (LiveTelemetryFeeder.Reopen + LiveTelemetryFeeder.Gather) + TimeSpan.FromSeconds(1));
        try
        {
            _factory.Market.Refreshable = false;
            var before = _factory.Market.Refreshes;
            Placed(id, host, "lab-h", account);
            await Task.Delay((LiveTelemetryFeeder.RefreshTries + 3) * (LiveTelemetryFeeder.Reopen + LiveTelemetryFeeder.Gather));
            Assert.That(_factory.Market.Refreshes - before, Is.EqualTo(LiveTelemetryFeeder.RefreshTries),
                "each try a Reopen apart, then no more: a store that never refreshes is not read on a timer");
            var menus = (await watching).Where(e => e.Type() == LiveTelemetry.MenuType).Select(Small).ToList();
            Assert.That(menus, Is.EqualTo(new[] { (true, true) }), "the index never showed the order, so the menu never moved");
        }
        finally
        {
            _factory.Market.Refreshable = true;
            _factory.Market.Unrefreshed = false;
            node.Dispose();
        }
    }

    [Test]
    [NonParallelizable] // its timing is what it proves, so a busy machine must not stretch it
    public async Task A_menu_the_store_could_not_answer_is_never_told_and_is_read_again_until_it_answers()
    {
        var (watching, node, host, _, _) = await UpAsync("lab-d", MenusTold(3));
        _factory.Market.Readable = false;
        // As the readings exchange carries them while the store cannot answer (the edge's own check of the node's key reads it too).
        await _factory.Market.PublishAsync(new NodeReadings(host, FakeMarket.NodeIdOf(host, "lab-d"), "lab-d", "580.95",
            (JsonArray)JsonSerializer.SerializeToNode(new[] { BusyRtx })!, DateTime.UtcNow, HostMemoryBytes: 64L * 1024 * 1024 * 1024, Contract: 2));
        await Task.Delay(1500);
        _factory.Market.Readable = true;

        var menus = (await watching).Where(e => e.Type() == LiveTelemetry.MenuType).Select(Small).ToList();
        node.Dispose();
        Assert.That(menus, Is.EqualTo(new[] { (false, false), (true, true), (true, false) }),
            "a read that failed tells nobody that nothing is offered; the card its owner took is told once the store answers, with no other change");
    }

    [Test]
    [NonParallelizable] // its timing is what it proves, so a busy machine must not stretch it
    public async Task A_reading_that_moves_the_menu_is_read_again_once_the_index_shows_it()
    {
        var (watching, node, host, _, _) = await UpAsync("lab-e", MenusTold(3));
        _factory.Market.IndexLag = TimeSpan.FromMilliseconds(400);
        Assert.That((await Readings(node, host, "lab-e", BusyRtx)).StatusCode, Is.EqualTo(HttpStatusCode.Created));

        var menus = (await watching).Where(e => e.Type() == LiveTelemetry.MenuType).Select(Small).ToList();
        node.Dispose();
        Assert.That(menus, Is.EqualTo(new[] { (false, false), (true, true), (true, false) }),
            "the read a moment after the reading saw the index before it; the second read tells the card taken by its owner");
    }

    [Test]
    public async Task A_reading_that_only_says_a_node_now_lands_moves_the_menu()
    {
        var (watching, node, host, _, _) = await UpAsync("lab-l", LastMenu(m => m.Data.GetProperty("data").GetProperty("job_land").GetProperty("sizes").GetArrayLength() > 0));
        await Task.Delay(LiveTelemetryFeeder.Confirm + TimeSpan.FromMilliseconds(500));
        Assert.That((await Readings(node, host, "lab-l", jobLand: true)).StatusCode, Is.EqualTo(HttpStatusCode.Created));

        var last = (await watching).Last(e => e.Type() == LiveTelemetry.MenuType);
        node.Dispose();
        Assert.That(last.Data.GetProperty("data").GetProperty("job_land").GetProperty("sizes").GetArrayLength(), Is.GreaterThan(0));
    }

    [Test]
    public async Task A_reading_that_only_says_a_nodes_tunnel_is_up_moves_the_menu()
    {
        var (watching, node, host, _, _) = await UpAsync("lab-p", LastMenu(m => m.Data.GetProperty("data").GetProperty("job_port").GetProperty("sizes").GetArrayLength() > 0));
        await Task.Delay(LiveTelemetryFeeder.Confirm + TimeSpan.FromMilliseconds(500));
        Assert.That((await Readings(node, host, "lab-p", jobPort: true)).StatusCode, Is.EqualTo(HttpStatusCode.Created));

        var last = (await watching).Last(e => e.Type() == LiveTelemetry.MenuType);
        node.Dispose();
        Assert.That(last.Data.GetProperty("data").GetProperty("job_port").GetProperty("sizes").GetArrayLength(), Is.GreaterThan(0));
    }

    [Test]
    public async Task A_reading_that_only_lowers_the_free_disk_below_a_sizes_disk_moves_the_menu()
    {
        var (watching, node, host, _, _) = await UpAsync("lab-g", LastMenu(m => Small(m) == (true, false)));
        const long GiB = 1024L * 1024 * 1024;
        // Past the up reading's own second read, so only the next reading can move the menu.
        await Task.Delay(LiveTelemetryFeeder.Confirm + TimeSpan.FromMilliseconds(500));
        Assert.That((await Readings(node, host, "lab-g", freeDisk: 10 * GiB)).StatusCode, Is.EqualTo(HttpStatusCode.Created));

        var menus = (await watching).Where(e => e.Type() == LiveTelemetry.MenuType).Select(Small).ToList();
        node.Dispose();
        Assert.That(menus.Last(), Is.EqualTo((true, false)),
            "the card is free, but 10 GiB no longer holds small's 20 GiB disk: what the menu is read from moved, though no card did");
    }

    [Test]
    public async Task A_reading_moves_the_menu_when_the_free_disk_less_what_the_nodes_orders_hold_crosses_a_sizes_disk()
    {
        const long GiB = 1024L * 1024 * 1024;
        var account = Guid.NewGuid().ToString();
        using var agent = _factory.WithKey(await Testbed.KeyFor(_factory, account));
        await OwnCardOf(account);
        var host = Guid.NewGuid().ToString();
        var (key, _, _) = await Testbed.NodeKeyFor(_factory, host, "lab-h");
        using var node = _factory.WithKey(key);
        Task<HttpResponseMessage> Report(long freeDisk) => node.PostAsync($"/api/best/tenants/{host}/commands",
            Testbed.Envelope("report-readings", "ReportReadings", new { TenantId = host, Node = "lab-h", Driver = "580.95", Contract = 2, Devices = new[] { Rtx, Rtx1 }, HostMemoryBytes = 64 * GiB, FreeDiskBytes = freeDisk }));
        Assert.That((await Report(60 * GiB)).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        _factory.Market.Up(host, "lab-h");
        _factory.Events.Tell(AdminFeed.Tenant, "NodeStateChanged", new JsonObject { ["node"] = "lab-h", ["state"] = "up" }, "lab-h");
        var id = Guid.NewGuid().ToString();
        var ordered = await agent.PostAsync($"/api/best/tenants/{account}/commands",
            Testbed.Envelope("run-job", "RunJob", new { CorrelationId = id, TenantId = account, Model = OwnCard, DiskBytes = OrderDisk, Image = "ghcr.io/example/x:1" }));
        Assert.That(ordered.StatusCode, Is.EqualTo(HttpStatusCode.Created), await ordered.Content.ReadAsStringAsync());
        Placed(id, host, "lab-h", account);
        await Task.Delay(LiveTelemetryFeeder.Confirm + TimeSpan.FromMilliseconds(500));

        var watching = await WatchAsync(agent, $"/api/best/tenants/{account}/events/stream", LastMenu(m => Of(m, "medium") == (true, true)));
        Assert.That((await Report(95 * GiB)).StatusCode, Is.EqualTo(HttpStatusCode.Created));

        var menus = (await watching).Where(e => e.Type() == LiveTelemetry.MenuType).Select(m => Of(m, "medium")).ToList();
        Assert.That(menus.First(), Is.EqualTo((true, false)), "60 GiB less small's 20 held leaves 40, short of medium's 50");
        Assert.That(menus.Last(), Is.EqualTo((true, true)),
            "95 GiB less 20 holds one medium: a step of the free disk less what is held, though 60 and 95 hold one medium's disk each");
    }

    [Test]
    [NonParallelizable] // its timing is what it proves, so a busy machine must not stretch it
    public async Task A_nodes_room_for_images_moving_a_step_is_told_on_the_stream_and_moving_within_one_reads_nothing_again()
    {
        const long GiB = 1024L * 1024 * 1024;
        var account = Guid.NewGuid().ToString();
        using var agent = _factory.WithKey(await Testbed.KeyFor(_factory, account));
        var host = Guid.NewGuid().ToString();
        var (key, _, _) = await Testbed.NodeKeyFor(_factory, host, "lab-r");
        using var node = _factory.WithKey(key);
        Task<HttpResponseMessage> Report(long room) => node.PostAsync($"/api/best/tenants/{host}/commands",
            Testbed.Envelope("report-readings", "ReportReadings", new { TenantId = host, Node = "lab-r", Driver = "580.95", Contract = 2, Devices = new[] { Rtx }, HostMemoryBytes = 64 * GiB, FreeDiskBytes = 500 * GiB, ImageRoomBytes = room }));
        Assert.That((await Report(32 * GiB)).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        _factory.Market.Up(host, "lab-r");
        _factory.Events.Tell(AdminFeed.Tenant, "NodeStateChanged", new JsonObject { ["node"] = "lab-r", ["state"] = "up" }, "lab-r");
        await Task.Delay(LiveTelemetryFeeder.Confirm + TimeSpan.FromMilliseconds(500));

        var watching = await WatchAsync(agent, $"/api/best/tenants/{account}/events/stream", e => Menus(e).Count >= 2 && SmallImageMost(Menus(e)[^1]) == 10L * 1024 * 1024 * 1024);
        Assert.That((await Report(31 * GiB)).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        await Task.Delay(LiveTelemetryFeeder.Gather + TimeSpan.FromMilliseconds(500));
        Assert.That((await Report(12 * GiB)).StatusCode, Is.EqualTo(HttpStatusCode.Created));

        var told = (await watching).Where(e => e.Type() == LiveTelemetry.MenuType).Select(m => SmallImageMost(m)).ToList();
        Assert.That(told, Is.EqualTo(new[] { 30 * GiB, 10 * GiB }), "told when the stream opens and when it moves a step; 32 to 31 GiB moves none");
    }

    [Test]
    [NonParallelizable] // its timing is what it proves, so a busy machine must not stretch it
    public async Task The_most_disk_a_size_can_get_moves_on_the_stream_in_steps_and_says_short_of_disk_once_the_size_does_not_fit()
    {
        const long GiB = 1024L * 1024 * 1024;
        var account = Guid.NewGuid().ToString();
        using var agent = _factory.WithKey(await Testbed.KeyFor(_factory, account));
        var host = Guid.NewGuid().ToString();
        var (key, _, _) = await Testbed.NodeKeyFor(_factory, host, "lab-m");
        using var node = _factory.WithKey(key);
        Task<HttpResponseMessage> Report(long freeDisk) => node.PostAsync($"/api/best/tenants/{host}/commands",
            Testbed.Envelope("report-readings", "ReportReadings", new { TenantId = host, Node = "lab-m", Driver = "580.95", Contract = 2, Devices = new[] { Rtx }, HostMemoryBytes = 64 * GiB, FreeDiskBytes = freeDisk }));
        Assert.That((await Report(200 * GiB)).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        _factory.Market.Up(host, "lab-m");
        _factory.Events.Tell(AdminFeed.Tenant, "NodeStateChanged", new JsonObject { ["node"] = "lab-m", ["state"] = "up" }, "lab-m");
        await Task.Delay(LiveTelemetryFeeder.Confirm + TimeSpan.FromMilliseconds(500));

        var watching = await WatchAsync(agent, $"/api/best/tenants/{account}/events/stream", MenusTold(4));
        Assert.That((await Report(199 * GiB)).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        await Task.Delay(LiveTelemetryFeeder.Settle + TimeSpan.FromMilliseconds(500));
        Assert.That((await Report(153 * GiB)).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        await Task.Delay(LiveTelemetryFeeder.Settle + TimeSpan.FromMilliseconds(500));
        Assert.That((await Report(10 * GiB)).StatusCode, Is.EqualTo(HttpStatusCode.Created));

        var small = (await watching).Where(e => e.Type() == LiveTelemetry.MenuType)
            .Select(m => m.Data.GetProperty("data").GetProperty("sizes").EnumerateArray().First(s => s.GetProperty("name").GetString() == "small")).ToList();
        Assert.That(small.Select(s => s.GetProperty("disk_most_bytes").GetInt64()), Is.EqualTo(new[] { 200 * GiB, 195 * GiB, 150 * GiB, 10 * GiB }),
            "told when the stream opens and when it moves a step, rounded down; 199 and 153 are read off a whole step");
        Assert.That(small.Last().GetProperty("short_of").EnumerateArray().Select(r => r.GetString()), Is.EqualTo(new[] { "disk" }), "10 GiB no longer holds small's 20");
        Assert.That(small.First().GetProperty("short_of").GetArrayLength(), Is.EqualTo(0));
    }

    [Test]
    public async Task A_free_disk_crossing_a_sizes_disk_with_an_order_holding_all_of_it_still_moves_short_of()
    {
        const long GiB = 1024L * 1024 * 1024;
        var account = Guid.NewGuid().ToString();
        using var agent = _factory.WithKey(await Testbed.KeyFor(_factory, account));
        await OwnCardOf(account);
        var host = Guid.NewGuid().ToString();
        var (key, _, _) = await Testbed.NodeKeyFor(_factory, host, "lab-s");
        using var node = _factory.WithKey(key);
        Task<HttpResponseMessage> Report(long freeDisk) => node.PostAsync($"/api/best/tenants/{host}/commands",
            Testbed.Envelope("report-readings", "ReportReadings", new { TenantId = host, Node = "lab-s", Driver = "580.95", Contract = 2, Devices = new[] { Rtx }, HostMemoryBytes = 64 * GiB, FreeDiskBytes = freeDisk }));
        Assert.That((await Report(15 * GiB)).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        _factory.Market.Up(host, "lab-s");
        _factory.Events.Tell(AdminFeed.Tenant, "NodeStateChanged", new JsonObject { ["node"] = "lab-s", ["state"] = "up" }, "lab-s");
        var id = Guid.NewGuid().ToString();
        var ordered = await agent.PostAsync($"/api/best/tenants/{account}/commands",
            Testbed.Envelope("run-job", "RunJob", new { CorrelationId = id, TenantId = account, Model = OwnCard, DiskBytes = OrderDisk, Image = "ghcr.io/example/x:1" }));
        Assert.That(ordered.StatusCode, Is.EqualTo(HttpStatusCode.Created), await ordered.Content.ReadAsStringAsync());
        Placed(id, host, "lab-s", account);
        await Task.Delay(LiveTelemetryFeeder.Confirm + TimeSpan.FromMilliseconds(500));

        var watching = await WatchAsync(agent, $"/api/best/tenants/{account}/events/stream", LastMenu(m => ShortOfSmall(m) == "booked"));
        Assert.That((await Report(21 * GiB)).StatusCode, Is.EqualTo(HttpStatusCode.Created));

        var told = (await watching).Where(e => e.Type() == LiveTelemetry.MenuType).Select(ShortOfSmall).ToList();
        Assert.That(told.First(), Is.EqualTo("booked,disk"), "15 GiB does not hold small's 20, with or without the order");
        Assert.That(told.Last(), Is.EqualTo("booked"), "21 does, less the 20 the order holds leaves no step and no job: only the reason moved");
    }

    [Test]
    public async Task A_node_starting_to_drain_is_told_on_the_stream_as_a_size_no_longer_held_to_its_room()
    {
        const long GiB = 1024L * 1024 * 1024;
        var account = Guid.NewGuid().ToString();
        using var agent = _factory.WithKey(await Testbed.KeyFor(_factory, account));
        var host = Guid.NewGuid().ToString();
        var (key, _, _) = await Testbed.NodeKeyFor(_factory, host, "lab-d");
        using var node = _factory.WithKey(key);
        Task<HttpResponseMessage> Report(bool draining) => node.PostAsync($"/api/best/tenants/{host}/commands",
            Testbed.Envelope("report-readings", "ReportReadings", new { TenantId = host, Node = "lab-d", Driver = "580.95", Contract = 2, Devices = new[] { Rtx }, HostMemoryBytes = 64 * GiB, FreeDiskBytes = 500 * GiB, ImageRoomBytes = 32 * GiB, Draining = draining }));
        Assert.That((await Report(false)).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        _factory.Market.Up(host, "lab-d");
        _factory.Events.Tell(AdminFeed.Tenant, "NodeStateChanged", new JsonObject { ["node"] = "lab-d", ["state"] = "up" }, "lab-d");
        await Task.Delay(LiveTelemetryFeeder.Confirm + TimeSpan.FromMilliseconds(500));

        var watching = await WatchAsync(agent, $"/api/best/tenants/{account}/events/stream", LastMenu(m => SmallImageMostOrNull(m) is null));
        Assert.That((await Report(true)).StatusCode, Is.EqualTo(HttpStatusCode.Created));

        var told = (await watching).Where(e => e.Type() == LiveTelemetry.MenuType).Select(SmallImageMostOrNull).ToList();
        Assert.That(told.First(), Is.EqualTo(30 * GiB));
        Assert.That(told.Last(), Is.Null, "the node that was the only one can no longer take an order");
    }

    [Test]
    public async Task A_reading_whose_link_crosses_a_sizes_floor_is_told_on_the_stream_as_the_size_offered()
    {
        const long GiB = 1024L * 1024 * 1024;
        _factory.Accounting.HoldPlatformSetting("size.small.download_bytes_per_second", "15000000");
        var account = Guid.NewGuid().ToString();
        using var agent = _factory.WithKey(await Testbed.KeyFor(_factory, account));
        var host = Guid.NewGuid().ToString();
        var (key, _, _) = await Testbed.NodeKeyFor(_factory, host, "lab-l");
        using var node = _factory.WithKey(key);
        Task<HttpResponseMessage> Report(long rate) => node.PostAsync($"/api/best/tenants/{host}/commands",
            Testbed.Envelope("report-readings", "ReportReadings", new { TenantId = host, Node = "lab-l", Driver = "580.95", Contract = 2, Devices = new[] { Rtx }, HostMemoryBytes = 64 * GiB, FreeDiskBytes = 500 * GiB, ImageRoomBytes = 32 * GiB, DownloadBytesPerSecond = rate, DownloadMeasuredAt = DateTime.UtcNow }));
        Assert.That((await Report(10_000_000)).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        _factory.Market.Up(host, "lab-l");
        _factory.Events.Tell(AdminFeed.Tenant, "NodeStateChanged", new JsonObject { ["node"] = "lab-l", ["state"] = "up" }, "lab-l");
        await Task.Delay(LiveTelemetryFeeder.Confirm + TimeSpan.FromMilliseconds(500));

        var watching = await WatchAsync(agent, $"/api/best/tenants/{account}/events/stream", LastMenu(m => Small(m).Offered));
        Assert.That((await Report(20_000_000)).StatusCode, Is.EqualTo(HttpStatusCode.Created));

        var told = (await watching).Where(e => e.Type() == LiveTelemetry.MenuType).Select(Small).ToList();
        Assert.That(told.First().Offered, Is.False, "a 10 MB/s link is under small's 15");
        Assert.That(told.Last().Offered, Is.True, "a 20 MB/s link meets it, though no step of its room or disk moved");
    }

    [Test]
    public async Task At_a_menu_step_of_0_get_menu_and_the_stream_tell_a_nodes_disk_and_image_exactly()
    {
        const long GiB = 1024L * 1024 * 1024;
        _factory.Accounting.HoldPlatformSetting(Windlet.Services.Platform.PlatformSettings.MarketMenuStepBytes, "0");
        var account = Guid.NewGuid().ToString();
        using var agent = _factory.WithKey(await Testbed.KeyFor(_factory, account));
        var host = Guid.NewGuid().ToString();
        var (key, _, _) = await Testbed.NodeKeyFor(_factory, host, "lab-x");
        using var node = _factory.WithKey(key);
        Task<HttpResponseMessage> Report(long bound) => node.PostAsync($"/api/best/tenants/{host}/commands",
            Testbed.Envelope("report-readings", "ReportReadings", new { TenantId = host, Node = "lab-x", Driver = "580.95", Contract = 2, Devices = new[] { Rtx }, HostMemoryBytes = 64 * GiB, FreeDiskBytes = 73 * GiB + GiB / 2, ImageBoundBytes = bound, ImageRoomBytes = 32 * GiB }));
        Assert.That((await Report(8 * GiB)).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        _factory.Market.Up(host, "lab-x");
        _factory.Events.Tell(AdminFeed.Tenant, "NodeStateChanged", new JsonObject { ["node"] = "lab-x", ["state"] = "up" }, "lab-x");
        await Task.Delay(LiveTelemetryFeeder.Confirm + TimeSpan.FromMilliseconds(500));

        var menu = await Testbed.Json(await agent.GetAsync($"/api/best/tenants/{account}/queries/get-menu"));
        var small = menu.GetProperty("sizes").EnumerateArray().Single(s => s.GetProperty("name").GetString() == "small");
        Assert.That(small.GetProperty("image_most_bytes").GetInt64(), Is.EqualTo(8 * GiB), "an 8 GiB bound reads 8 GiB, not a 5 GiB step");
        Assert.That(small.GetProperty("disk_most_bytes").GetInt64(), Is.EqualTo(73 * GiB + GiB / 2), "the free disk as it is");

        var watching = await WatchAsync(agent, $"/api/best/tenants/{account}/events/stream", LastMenu(m => SmallImageMost(m) == 9L * 1024 * 1024 * 1024));
        Assert.That((await Report(9 * GiB)).StatusCode, Is.EqualTo(HttpStatusCode.Created));

        var told = (await watching).Where(e => e.Type() == LiveTelemetry.MenuType).Select(SmallImageMost).ToList();
        Assert.That(told.First(), Is.EqualTo(8 * GiB));
        Assert.That(told.Last(), Is.EqualTo(9 * GiB), "a bound that moves within what was one step is told");
    }

    private static string ShortOfSmall(Testbed.SseEvent menu) =>
        string.Join(",", menu.Data.GetProperty("data").GetProperty("sizes").EnumerateArray().First(s => s.GetProperty("name").GetString() == "small").GetProperty("short_of").EnumerateArray().Select(r => r.GetString()));

    private static long? SmallImageMostOrNull(Testbed.SseEvent menu) =>
        menu.Data.GetProperty("data").GetProperty("sizes").EnumerateArray().First(s => s.GetProperty("name").GetString() == "small").GetProperty("image_most_bytes") is { ValueKind: JsonValueKind.Number } most ? most.GetInt64() : null;

    private static long SmallImageMost(Testbed.SseEvent menu) =>
        menu.Data.GetProperty("data").GetProperty("sizes").EnumerateArray().First(s => s.GetProperty("name").GetString() == "small").GetProperty("image_most_bytes").GetInt64();

    private static (double Share, int Devices, int Free) Room(Testbed.SseEvent menu)
    {
        var small = menu.Data.GetProperty("data").GetProperty("sizes").EnumerateArray().First(s => s.GetProperty("name").GetString() == "small");
        return (small.GetProperty("free_share").GetDouble(), small.GetProperty("devices").GetInt32(), small.GetProperty("devices_free").GetInt32());
    }

    private static (bool Offered, bool Now) Small(Testbed.SseEvent menu) => Of(menu, "small");

    private static (bool Offered, bool Now) Of(Testbed.SseEvent menu, string name)
    {
        var size = menu.Data.GetProperty("data").GetProperty("sizes").EnumerateArray().First(s => s.GetProperty("name").GetString() == name);
        return (size.GetProperty("offered").GetBoolean(), size.GetProperty("available_now").GetBoolean());
    }

    [Test]
    [NonParallelizable] // its timing is what it proves, so a busy machine must not stretch it
    public async Task An_accounts_stream_opens_with_the_menu_and_follows_it_as_a_node_comes_up_and_an_order_takes_its_device()
    {
        var account = Guid.NewGuid().ToString();
        using var agent = _factory.WithKey(await Testbed.KeyFor(_factory, account));
        await OwnCardOf(account);
        var watching = Testbed.ReadStreamAsync(agent, $"/api/best/tenants/{account}/events/stream",
            e => e.Count(x => x.Type() == LiveTelemetry.MenuType) >= 3, TimeSpan.FromSeconds(15), telemetry: true);
        await Task.Delay(300);

        var host = Guid.NewGuid().ToString();
        var (key, _, _) = await Testbed.NodeKeyFor(_factory, host, "lab-a");
        using var node = _factory.WithKey(key);
        Assert.That((await Readings(node, host, "lab-a")).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        _factory.Market.Up(host, "lab-a");
        // As the Synchroniser tells the admin feed what moved the market.
        _factory.Events.Tell(AdminFeed.Tenant, "NodeStateChanged", new JsonObject { ["node"] = "lab-a", ["state"] = "up" }, "lab-a");
        await Task.Delay(500);

        var id = Guid.NewGuid().ToString();
        var ordered = await agent.PostAsync($"/api/best/tenants/{account}/commands",
            Testbed.Envelope("run-job", "RunJob", new { CorrelationId = id, TenantId = account, Model = OwnCard, DiskBytes = OrderDisk, Image = "ghcr.io/example/x:1" }));
        Assert.That(ordered.StatusCode, Is.EqualTo(HttpStatusCode.Created), await ordered.Content.ReadAsStringAsync());
        _factory.Market.Place(id, host, "lab-a");
        _factory.Events.Tell(AdminFeed.Tenant, "JobPlaced", new JsonObject { ["order"] = id, ["account"] = account }, id);

        var menus = (await watching).Where(e => e.Type() == LiveTelemetry.MenuType).ToList();
        Assert.That(menus.Select(Small), Is.EqualTo(new[] { (false, false), (true, true), (true, false) }),
            "nothing offered at first, then small free once the node is up, then taken by the order: each change once, with no read again by the page");
        Assert.That(menus.All(m => m.Id is null), Is.True, "the menu is telemetry: no id, so a reconnect resumes from the facts' place");
        Assert.That(menus.All(m => m.Data.GetProperty("source").GetString() == BestEvents.Source), Is.True);

        var log = await Testbed.Json(await agent.GetAsync($"/api/best/tenants/{account}/events"));
        Assert.That(log.GetRawText(), Does.Not.Contain(LiveTelemetry.MenuType), "never in the log");
    }

    [Test]
    [NonParallelizable] // its timing is what it proves, so a busy machine must not stretch it
    public async Task The_admin_lane_gets_every_nodes_readings_and_its_hosts_stream_its_own_as_get_node_shows_them_and_another_account_none()
    {
        var host = Guid.NewGuid().ToString();
        var (key, _, _) = await Testbed.NodeKeyFor(_factory, host, "lab-b");
        var nodeId = FakeMarket.NodeIdOf(host, "lab-b");
        using var node = _factory.WithKey(key);
        using var admin = _factory.WithAdminSession(Guid.NewGuid().ToString());
        using var hosts = _factory.WithKey(await Testbed.KeyFor(_factory, host));
        var watching = Testbed.ReadStreamAsync(admin, $"{Lane}/events/stream", e => e.Any(x => x.Type() == LiveTelemetry.ReadingsType), TimeSpan.FromSeconds(8), telemetry: true);
        var theirs = Testbed.ReadStreamAsync(hosts, $"/api/best/tenants/{host}/events/stream", _ => false, TimeSpan.FromSeconds(3), telemetry: true);
        var stranger = Guid.NewGuid().ToString();
        using var strangers = _factory.WithKey(await Testbed.KeyFor(_factory, stranger));
        var others = Testbed.ReadStreamAsync(strangers, $"/api/best/tenants/{stranger}/events/stream", _ => false, TimeSpan.FromSeconds(3), telemetry: true);
        await Task.Delay(300);

        Assert.That((await Readings(node, host, "lab-b")).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        Assert.That((await Readings(node, host, "lab-b")).StatusCode, Is.EqualTo(HttpStatusCode.Created));

        var seen = await watching;
        var readings = seen.Single(e => e.Type() == LiveTelemetry.ReadingsType);
        Assert.That(readings.Id, Is.Null, "telemetry, no id");
        var data = readings.Data.GetProperty("data");
        Assert.That(data.GetProperty("node_id").GetString(), Is.EqualTo(nodeId));
        Assert.That(data.GetProperty("node").GetString(), Is.EqualTo("lab-b"));
        Assert.That(data.GetProperty("driver").GetString(), Is.EqualTo("580.95"));
        Assert.That(data.GetProperty("devices")[0].GetProperty("name").GetString(), Is.EqualTo("NVIDIA GeForce RTX 5090"));
        Assert.That(data.TryGetProperty("observed_at", out _), Is.True);
        var own = (await theirs).Where(e => e.Type() == LiveTelemetry.ReadingsType).ToList();
        Assert.That(own, Has.Count.EqualTo(1), "its host hears its own node's readings, at most once a second (spec#280)");
        var mine = own[0].Data.GetProperty("data");
        Assert.Multiple(() =>
        {
            Assert.That(own[0].Id, Is.Null, "telemetry, no id");
            Assert.That(mine.GetProperty("node").GetString(), Is.EqualTo("lab-b"));
            Assert.That(mine.GetProperty("driver").GetString(), Is.EqualTo("580.95"));
            Assert.That(mine.GetProperty("devices")[0].GetProperty("name").GetString(), Is.EqualTo("NVIDIA GeForce RTX 5090"));
            Assert.That(mine.GetProperty("sizes").GetArrayLength(), Is.EqualTo(mine.GetProperty("devices").GetArrayLength()), "what each device sells as, as get-node shows it");
            Assert.That(mine.EnumerateObject().Select(p => p.Name), Has.None.AnyOf("node_id", "account", "state", "status"),
                "get-node's shape, never the fleet's, and nothing a fact moves");
        });
        Assert.That((await others).Select(e => e.Type()), Has.None.EqualTo(LiveTelemetry.ReadingsType), "another account hears nothing of the node");
    }

    [Test]
    public async Task A_nodes_credential_and_a_stream_filtered_to_one_correlation_get_no_menu_and_a_type_filter_names_it()
    {
        var account = Guid.NewGuid().ToString();
        using var agent = _factory.WithKey(await Testbed.KeyFor(_factory, account));
        var (key, _, _) = await Testbed.NodeKeyFor(_factory, account, "lab-c");
        using var node = _factory.WithKey(key);

        var menuOnly = await Testbed.ReadStreamAsync(agent, $"/api/best/tenants/{account}/events/stream?type=Menu", e => e.Count >= 1, TimeSpan.FromSeconds(5), telemetry: true);
        Assert.That(menuOnly.Select(e => e.Type()), Is.EqualTo(new[] { LiveTelemetry.MenuType }));
        // Both silences watched over the same two seconds.
        var correlating = Testbed.ReadStreamAsync(agent, $"/api/best/tenants/{account}/events/stream?correlationId={Guid.NewGuid()}", _ => false, TimeSpan.FromSeconds(2), telemetry: true);
        var nodesReading = Testbed.ReadStreamAsync(node, $"/api/best/tenants/{account}/events/stream", _ => false, TimeSpan.FromSeconds(2), telemetry: true);
        Assert.That(await correlating, Is.Empty, "a stream about one order carries nothing else");
        Assert.That(await nodesReading, Is.Empty, "a node reads what concerns it, never the menu");

        var refused = await agent.GetAsync($"/api/best/tenants/{account}/events/stream?type=NodeRegistered");
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "a type of the admin lane's alone");
        Assert.That(BestEvents.Types, Does.Contain(LiveTelemetry.ReadingsType), "an account's own nodes' readings are on its stream (spec#280)");
    }

    [Test]
    public void The_menu_is_told_only_when_it_changes_and_a_nodes_readings_at_most_once_per_interval()
    {
        var live = new LiveTelemetry();
        using var listener = live.Listen(admin: true);
        var at = DateTime.UtcNow;
        var free = new { sizes = new[] { new { name = "small", available_now = true } } };
        var taken = new { sizes = new[] { new { name = "small", available_now = false } } };
        Assert.That(live.TellMenu(free, free, at), Is.True);
        Assert.That(live.TellMenu(free, free, at.AddSeconds(1)), Is.False, "the same menu is not told again");
        Assert.That(live.TellMenu(taken, taken, at.AddSeconds(2)), Is.True);

        var readings = new NodeReadings("acct", "n-1", "lab-a", "580", [], at, DownloadBytesPerSecond: 12_500_000, DownloadMeasuredAt: at.AddMinutes(-1), LinkMbps: 1000);
        Assert.That(live.TellReadings(readings, at), Is.True);
        System.Text.Json.Nodes.JsonObject? told;
        while (listener.Envelopes.TryRead(out told) && told["type"]!.GetValue<string>() != LiveTelemetry.ReadingsType) { }
        Assert.That((told!["data"]!["download_bytes_per_second"]!.GetValue<long>(), told["data"]!["link_mbps"]!.GetValue<long>()), Is.EqualTo((12_500_000L, 1000L)),
            "the node's link, to the admin lane as get-fleet-node shows it");
        Assert.That(LiveTelemetry.ReadingsDescribed, Does.Contain("download_bytes_per_second").And.Contain("link_mbps"));
        Assert.That(BestEvents.AdminDescribed, Does.Contain("InputsFetching"));
        Assert.That(live.TellReadings(readings, at + LiveTelemetry.ReadingsEvery / 2), Is.False);
        Assert.That(live.TellReadings(readings, at + LiveTelemetry.ReadingsEvery), Is.True);

        using var late = live.Listen(admin: false);
        Assert.That(late.Envelopes.TryRead(out var first), Is.True, "a stream opened later gets the menu as it stands");
        Assert.That(first!["data"]!.ToJsonString(), Does.Contain("false"));
        Assert.That(late.Envelopes.TryRead(out _), Is.False, "and no fleet readings: get-fleet-node's shape is the admin lane's");
    }

    [Test]
    public void A_nodes_readings_go_to_its_own_account_alone_at_most_once_a_second_and_again_only_when_a_menu_moves_them()
    {
        var live = new LiveTelemetry();
        using var mine = live.Listen(admin: false, account: "host");
        using var other = live.Listen(admin: false, account: "other");
        using var admin = live.Listen(admin: true);
        using var open = live.ListenOpen();
        var at = DateTime.UtcNow;
        JsonObject View(int use, string sells = "small") => new()
        {
            ["node"] = "lab-a", ["observed_at"] = at.AddSeconds(use).ToString("O"),
            ["devices"] = new JsonArray(new JsonObject { ["utilisation_pct"] = use }), ["sizes"] = new JsonArray(new JsonObject { ["sells_as"] = sells })
        };
        List<JsonObject> Heard(ILiveListener l)
        {
            var heard = new List<JsonObject>();
            while (l.Envelopes.TryRead(out var e)) if (e["type"]!.GetValue<string>() == LiveTelemetry.ReadingsType) heard.Add(e);
            return heard;
        }

        Assert.That(live.TellNodeReadings("host", "n-1", View(1), at.AddSeconds(1), at), Is.True);
        Assert.That(live.TellNodeReadings("host", "n-1", View(2), at.AddSeconds(2), at + LiveTelemetry.ReadingsEvery / 2), Is.False, "at most once a second a node");
        Assert.That(live.TellNodeReadings("host", "n-2", View(3), at.AddSeconds(3), at + LiveTelemetry.ReadingsEvery / 2), Is.True, "another node of the account has its own second");
        var heard = Heard(mine);
        Assert.Multiple(() =>
        {
            Assert.That(heard.Select(e => e["data"]!["devices"]![0]!["utilisation_pct"]!.GetValue<int>()), Is.EqualTo(new[] { 1, 3 }));
            Assert.That(heard[0]["id"], Is.Null, "telemetry, no id");
            Assert.That(Heard(other).Concat(Heard(admin)).Concat(Heard(open)), Is.Empty, "another account, the admin lane and the public stream hear none of it");
            Assert.That(BestEvents.Described, Does.Contain(LiveTelemetry.NodeReadingsDescribed));
        });

        var later = at + LiveTelemetry.ReadingsEvery / 4;
        Assert.That(live.TellNodeReadings("host", "n-1", View(1), at.AddSeconds(1), later, menuMoved: true), Is.False, "a menu that moves nothing of it tells nothing");
        Assert.That(live.TellNodeReadings("host", "n-1", View(2), at.AddSeconds(2), later, menuMoved: true), Is.False, "nor one that moves only readings within the second: the readings keep their pace");
        Assert.That(live.TellNodeReadings("host", "n-1", View(1, "medium"), at.AddSeconds(1), later, menuMoved: true), Is.True, "a menu that moves its sizes tells it at once");
        Assert.That(live.TellNodeReadings("host", "n-1", View(0, "large"), at, later + LiveTelemetry.ReadingsEvery, menuMoved: true), Is.False, "never readings older than the last told");
        Assert.That(Heard(mine).Select(e => e["data"]!["sizes"]![0]!["sells_as"]!.GetValue<string>()), Is.EqualTo(new[] { "medium" }));

        live.ForgetNode("n-1");
        Assert.That(live.TellNodeReadings("host", "n-1", View(1, "medium"), at.AddSeconds(1), later, menuMoved: true), Is.True, "a node forgotten is told afresh");
    }

    [Test]
    public void A_nodes_readings_view_is_get_nodes_node_with_those_readings_joined_in_and_its_sizes_by_the_menu()
    {
        const long GiB = 1024L * 1024 * 1024;
        var at = new DateTime(2026, 11, 7, 12, 0, 0, DateTimeKind.Utc);
        JsonArray devices = [new JsonObject
        {
            ["id"] = "gpu-0", ["name"] = "NVIDIA A100 80GB PCIe", ["memory"] = new JsonObject { ["total_bytes"] = 80 * GiB, ["free_bytes"] = 75 * GiB },
            ["compute"] = new JsonArray(new JsonObject { ["api"] = "cuda", ["version"] = "12.4" }), ["utilisation_pct"] = 40
        }];
        var menu = new Windlet.Services.Platform.Menu
        {
            Sizes =
            [
                new Windlet.Services.Platform.Size("small", null, 8 * GiB, new Windlet.Services.Platform.Compute("cuda", "12"), 16 * GiB, 1, 0.00004, null),
                new Windlet.Services.Platform.Size("xlarge", null, 80 * GiB, new Windlet.Services.Platform.Compute("cuda", "12"), 128 * GiB, 1, 0.0006, null)
            ]
        };
        var r = new NodeReadings("host", "n-1", "lab-a", "580.95", devices, at, HostMemoryBytes: 64 * GiB, Build: "abc1234", FreeDiskBytes: 900 * GiB,
            Draining: true, Contract: 1, FailedBuild: "def5678", JobNetwork: true, JobPort: true);
        var view = Windlet.Services.Platform.Views.NodeReadingsView(r, menu);
        var record = new Windlet.Contracts.Model.Platform.NodeRecord
        {
            Id = "n-1", Name = "lab-a", AccountId = "host", State = "up", Driver = r.Driver, ObservedAt = at, Devices = (JsonArray)devices.DeepClone(),
            HostMemoryBytes = r.HostMemoryBytes, Build = r.Build, FreeDiskBytes = r.FreeDiskBytes, Draining = true, JobNetwork = true, JobPort = true, Contract = 1, FailedBuild = "def5678"
        };
        var node = JsonSerializer.SerializeToNode(Windlet.Services.Platform.Views.Node(record, menu))!.AsObject();
        Assert.That(view["node"]!.GetValue<string>(), Is.EqualTo(node["name"]!.GetValue<string>()));
        foreach (var (key, value) in view.Where(p => p.Key != "node"))
            Assert.That(value?.ToJsonString(), Is.EqualTo(node[key]?.ToJsonString()), $"{key} as get-node shows it");
        Assert.That(view.Select(p => p.Key), Is.EquivalentTo(new[] { "settings_said", "node", "driver", "build", "observed_at", "devices", "host_memory_bytes", "draining", "job_network", "job_port", "job_land", "contract", "held", "failed_build", "image_bound_bytes", "image_room_bytes", "free_disk_bytes", "download_bytes_per_second", "download_measured_at", "sizes", "floors" }));
        Assert.That(view["sizes"]![0]!["sells_as"]!.ToJsonString(), Does.Contain("small").And.Not.Contain("xlarge"), "by the menu given: 64 GiB of host memory is short of xlarge's");
    }

    [Test]
    public void A_started_orders_device_readings_go_to_its_account_alone_naming_the_order_never_the_node_or_the_device_at_most_once_a_second()
    {
        var live = new LiveTelemetry();
        using var mine = live.Listen(admin: false, account: "acct");
        using var other = live.Listen(admin: false, account: "other");
        using var admin = live.Listen(admin: true);
        using var open = live.ListenOpen();
        var at = DateTime.UtcNow;
        var running = new Windlet.Contracts.Model.Platform.Order
        {
            Id = "o-1", AccountId = "acct", Size = "small", Image = "x", PricePerSecond = 0.001, QueuedAt = at, StartedAt = at,
            Phase = Windlet.Contracts.Model.Platform.OrderPhases.Running, NodeId = "n-1", Device = "MIG-1"
        };
        JsonArray Devices(double use) =>
        [
            new JsonObject { ["id"] = "gpu-0", ["name"] = "A100", ["utilisation_pct"] = 5 },
            new JsonObject { ["id"] = "MIG-1", ["name"] = "A100", ["memory"] = new JsonObject { ["total_bytes"] = 10_000_000_000L, ["free_bytes"] = 4_000_000_000L }, ["utilisation_pct"] = use, ["power_w"] = null, ["temperature_c"] = 61 }
        ];
        live.TellOrderReadings(new NodeReadings("host", "n-1", "lab-a", "580", Devices(92), at), [running], at);
        live.TellOrderReadings(new NodeReadings("host", "n-1", "lab-a", "580", Devices(93), at), [running], at + LiveTelemetry.ReadingsEvery / 2);
        live.TellOrderReadings(new NodeReadings("host", "n-2", "lab-b", "580", Devices(94), at), [running], at + LiveTelemetry.ReadingsEvery);

        var heard = new List<JsonObject>();
        while (mine.Envelopes.TryRead(out var e)) if (e["type"]!.GetValue<string>() == LiveTelemetry.OrderReadingsType) heard.Add(e);
        Assert.That(heard, Has.Count.EqualTo(1), "once a second an order, and never another node's device");
        var data = heard[0]["data"]!.AsObject();
        Assert.Multiple(() =>
        {
            Assert.That(heard[0]["id"], Is.Null, "telemetry, no id");
            Assert.That(data.Select(p => p.Key), Is.EquivalentTo(new[] { "order", "at", "utilisation_pct", "memory_used_bytes", "memory_total_bytes", "power_w", "temperature_c" }),
                "the order and its device's point, never the node, the host or the device");
            Assert.That((data["order"]!.GetValue<string>(), data["utilisation_pct"]!.GetValue<double>(), data["memory_used_bytes"]!.GetValue<long>(), data["power_w"], data["temperature_c"]!.GetValue<double>()),
                Is.EqualTo(("o-1", 92d, 6_000_000_000L, (JsonNode?)null, 61d)));
            Assert.That(other.Envelopes.TryRead(out _) || admin.Envelopes.TryRead(out _) || open.Envelopes.TryRead(out _), Is.False, "another account, the admin lane and the public stream hear nothing of it");
            Assert.That(BestEvents.Described, Does.Contain(LiveTelemetry.OrderReadingsType));
            Assert.That(BestEvents.Types, Does.Contain(LiveTelemetry.OrderReadingsType), "a ?type= filter on an account's stream can name it");
            Assert.That(BestEvents.AdminTypes, Does.Not.Contain(LiveTelemetry.OrderReadingsType), "the admin lane never carries it");
        });

        live.TellOrderReadings(new NodeReadings("host", "n-1", "lab-a", "580", Devices(95), at), [running], at + LiveTelemetry.ReadingsEvery);
        Assert.That(mine.Envelopes.TryRead(out var next) && next!["data"]!["utilisation_pct"]!.GetValue<double>() == 95, Is.True, "a second later the next reading is told");

        var later = at;
        foreach (var (total, told) in new[] { ("9223372036854775808", (long?)null), ("1e10", null), ("10000000000.0", null), ("-1", null), ("9007199254740993", 9007199254740993L) })
        {
            later += LiveTelemetry.ReadingsEvery * 10;
            JsonArray odd = [JsonNode.Parse("{ \"id\": \"MIG-1\", \"memory\": { \"total_bytes\": " + total + ", \"free_bytes\": 0 }, \"utilisation_pct\": 1 }")!];
            live.TellOrderReadings(new NodeReadings("host", "n-1", "lab-a", "580", odd, later), [running], later);
            Assert.That(mine.Envelopes.TryRead(out var heardOdd), Is.True);
            Assert.That(heardOdd!["data"]!["memory_total_bytes"]?.GetValue<long>(), Is.EqualTo(told),
                $"total_bytes {total} is told as Windlet.Telemetry keeps it: an exact int64 or null, never clamped");
        }
    }

    [Test]
    public void The_orders_whose_readings_are_told_are_the_started_ones_not_yet_ended_by_the_node_they_run_on()
    {
        var at = DateTime.UtcNow;
        Windlet.Contracts.Model.Platform.Order Of(string id, string? node, DateTime? started, DateTime? ended = null) => new()
        {
            Id = id, AccountId = "acct", Size = "small", Image = "x", PricePerSecond = 0.001, QueuedAt = at, StartedAt = started, EndedAt = ended, NodeId = node, Device = node is null ? null : "gpu-0",
            Phase = ended is null ? Windlet.Contracts.Model.Platform.OrderPhases.Running : Windlet.Contracts.Model.Platform.OrderPhases.Ended
        };
        var running = LiveTelemetryFeeder.Running([Of("a", "n-1", at), Of("b", "n-1", null), Of("c", "n-2", at, at), Of("d", null, at), Of("e", "n-2", at)]);
        Assert.That(running.ToDictionary(e => e.Key, e => e.Value.Select(o => o.Id).ToArray()), Is.EquivalentTo(new Dictionary<string, string[]> { ["n-1"] = ["a"], ["n-2"] = ["e"] }));
    }

    [Test]
    public void While_own_nodes_only_holds_each_account_hears_the_menu_of_its_own_nodes_and_the_admin_lane_the_whole()
    {
        var live = new LiveTelemetry();
        using var a = live.Listen(admin: false, account: "acct-a");
        using var b = live.Listen(admin: false, account: "acct-b");
        using var admin = live.Listen(admin: true, account: "platform-001");
        var at = DateTime.UtcNow;
        var whole = new { devices = 3 };
        var free = new Dictionary<string, int> { ["acct-a"] = 2, ["acct-b"] = 0 };
        object Mine(string account) => new { devices = free.GetValueOrDefault(account) };
        static int? Devices(ILiveListener l) => l.Envelopes.TryRead(out var told) ? told!["data"]!["devices"]!.GetValue<int>() : null;
        Assert.That(live.TellMenu(whole, whole, at, Mine), Is.True);
        Assert.That((Devices(a), Devices(b), Devices(admin)), Is.EqualTo(((int?)2, (int?)0, (int?)3)), "each account its own nodes alone (spec#290), the admin lane every node");

        free["acct-a"] = 1;
        Assert.That(live.TellMenu(whole, whole, at.AddSeconds(1), Mine), Is.True);
        Assert.That((Devices(a), Devices(b), Devices(admin)), Is.EqualTo(((int?)1, (int?)null, (int?)null)), "only the account whose menu moved is told");

        using var late = live.Listen(admin: false, account: "acct-c");
        Assert.That(Devices(late), Is.EqualTo(0), "a stream opened later is told its own account's menu at once, never the whole");

        Assert.That(live.TellMenu(whole, whole, at.AddSeconds(2)), Is.True, "the setting off");
        Assert.That((Devices(a), Devices(b), Devices(late)), Is.EqualTo(((int?)3, (int?)3, (int?)3)), "every signed-in stream hears the whole menu again");
    }

    [Test]
    public void The_public_menu_goes_to_the_open_streams_alone_without_counts_and_only_when_it_changes_and_nothing_else_does()
    {
        var live = new LiveTelemetry();
        using var signedIn = live.Listen(admin: false, account: "acct");
        using var open = live.ListenOpen();
        var at = DateTime.UtcNow;
        var bare = new { sizes = new[] { new { name = "small", available_now = true } } };
        Assert.That(live.TellMenu(new { sizes = new[] { new { name = "small", available_now = true, devices_free = 2 } } }, bare, at), Is.True);
        Assert.That(live.TellMenu(new { sizes = new[] { new { name = "small", available_now = true, devices_free = 1 } } }, bare, at.AddSeconds(1)), Is.True,
            "the counts moved, which the signed-in streams hear");

        var heard = new List<JsonObject>();
        while (signedIn.Envelopes.TryRead(out var told)) heard.Add(told);
        Assert.That(heard.Select(e => e["data"]!["sizes"]![0]!["devices_free"]!.GetValue<int>()), Is.EqualTo(new[] { 2, 1 }));
        Assert.That(open.Envelopes.TryRead(out var first), Is.True);
        Assert.That((first!["type"]!.GetValue<string>(), first["id"], first["data"]!["sizes"]![0]!["devices_free"]), Is.EqualTo((LiveTelemetry.MenuType, (JsonNode?)null, (JsonNode?)null)),
            "the menu with no counts and no id");
        Assert.That(open.Envelopes.TryRead(out _), Is.False, "the counts alone moving tells the public streams nothing");

        live.TellReadings(new NodeReadings("acct", "n-1", "lab-a", "580", [], at), at);
        live.TellFetching(new NodeReadings("acct", "n-1", "lab-a", "580", [], at, Fetching: [new JsonObject { ["account"] = "acct", ["order"] = "o-1" }]), at);
        Assert.That(open.Envelopes.TryRead(out _), Is.False, "never a node's readings nor an order's inputs");

        Assert.That(live.TellMenu(new { sizes = new[] { new { name = "small", available_now = false, devices_free = 0 } } }, new { sizes = new[] { new { name = "small", available_now = false } } }, at.AddSeconds(2)), Is.True);
        Assert.That(open.Envelopes.TryRead(out var takenOpen) && !takenOpen!["data"]!["sizes"]![0]!["available_now"]!.GetValue<bool>(), Is.True, "the size taken is told");
        using var late = live.ListenOpen();
        Assert.That(late.Envelopes.TryRead(out var asItStands) && asItStands!["data"]!["sizes"]![0]!["devices_free"] is null, Is.True, "a public stream opened later gets the public menu as it stands");
    }

    [Test]
    [NonParallelizable] // its timing is what it proves, so a busy machine must not stretch it
    public async Task A_signed_out_viewers_public_stream_opens_with_the_menu_without_counts_and_follows_it_as_an_order_takes_the_device()
    {
        var account = Guid.NewGuid().ToString();
        using var agent = _factory.WithKey(await Testbed.KeyFor(_factory, account));
        await OwnCardOf(account);
        using var anonymous = _factory.CreateClient();
        var watching = Testbed.ReadStreamAsync(anonymous, "/api/best/public/events/stream",
            e => e.Count(x => x.Type() == LiveTelemetry.MenuType) >= 3, TimeSpan.FromSeconds(15), telemetry: true);
        await Task.Delay(300);

        var host = Guid.NewGuid().ToString();
        var (key, _, _) = await Testbed.NodeKeyFor(_factory, host, "lab-p");
        using var node = _factory.WithKey(key);
        Assert.That((await Readings(node, host, "lab-p")).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        _factory.Market.Up(host, "lab-p");
        _factory.Events.Tell(AdminFeed.Tenant, "NodeStateChanged", new JsonObject { ["node"] = "lab-p", ["state"] = "up" }, "lab-p");
        await Task.Delay(500);

        var id = Guid.NewGuid().ToString();
        var ordered = await agent.PostAsync($"/api/best/tenants/{account}/commands",
            Testbed.Envelope("run-job", "RunJob", new { CorrelationId = id, TenantId = account, Model = OwnCard, DiskBytes = OrderDisk, Image = "ghcr.io/example/x:1" }));
        Assert.That(ordered.StatusCode, Is.EqualTo(HttpStatusCode.Created), await ordered.Content.ReadAsStringAsync());
        _factory.Market.Place(id, host, "lab-p");
        _factory.Events.Tell(AdminFeed.Tenant, "JobPlaced", new JsonObject { ["order"] = id, ["account"] = account }, id);

        var seen = await watching;
        Assert.That(seen.Select(e => e.Type()), Is.All.EqualTo(LiveTelemetry.MenuType), "the menu and nothing else: no fact of any account");
        Assert.That(seen.Select(Small), Is.EqualTo(new[] { (false, false), (true, true), (true, false) }),
            "nothing offered at first, then small free once the node is up, then taken by another account's order, with no reload");
        Assert.That(seen.All(m => m.Id is null), Is.True, "telemetry: no id");
        var sizes = seen.SelectMany(m => m.Data.GetProperty("data").GetProperty("sizes").EnumerateArray()).ToList();
        Assert.That(sizes.Any(s => s.TryGetProperty("devices", out _) || s.TryGetProperty("devices_free", out _) || s.TryGetProperty("disk_most_bytes", out _) || s.TryGetProperty("image_most_bytes", out _)), Is.False,
            "as get-menu answers a caller with no credential: never the counts");
    }

    [Test]
    public async Task An_address_holds_a_few_public_streams_at_once_and_the_next_is_refused_naming_the_bound_until_one_closes()
    {
        using var anonymous = _factory.CreateClient();
        var held = new List<HttpResponseMessage>();
        try
        {
            for (var i = 0; i < Api.Controllers.EventStreams.PublicPerAddress; i++)
            {
                var opened = await anonymous.SendAsync(new HttpRequestMessage(HttpMethod.Get, "/api/best/public/events/stream"), HttpCompletionOption.ResponseHeadersRead);
                Assert.That(opened.StatusCode, Is.EqualTo(HttpStatusCode.OK));
                Assert.That(opened.Content.Headers.ContentType!.MediaType, Is.EqualTo("text/event-stream"));
                held.Add(opened);
            }
            var refused = await anonymous.GetAsync("/api/best/public/events/stream");
            Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.TooManyRequests));
            Assert.That(await refused.Content.ReadAsStringAsync(), Does.Contain("TOO_MANY_STREAMS").And.Contain($"At most {Api.Controllers.EventStreams.PublicPerAddress} public streams"));

            held[0].Dispose();
            held.RemoveAt(0);
            HttpResponseMessage? again = null;
            for (var waited = 0; waited < 3000; waited += 100)
            {
                again = await anonymous.SendAsync(new HttpRequestMessage(HttpMethod.Get, "/api/best/public/events/stream"), HttpCompletionOption.ResponseHeadersRead);
                if (again.StatusCode == HttpStatusCode.OK) break;
                again.Dispose();
                await Task.Delay(100);
            }
            Assert.That(again!.StatusCode, Is.EqualTo(HttpStatusCode.OK), "a closed stream gives its place back");
            held.Add(again);
        }
        finally
        {
            foreach (var h in held) h.Dispose();
        }
    }

    [Test]
    public async Task The_public_event_log_answers_with_no_credential_and_holds_nothing()
    {
        using var anonymous = _factory.CreateClient();
        var log = await Testbed.Json(await anonymous.GetAsync("/api/best/public/events"));
        Assert.That(log.GetProperty("events").GetArrayLength(), Is.Zero, "no fact is told here, and telemetry is never kept");
    }

    [Test]
    public void A_public_streams_address_is_an_ipv4_address_whole_and_an_ipv6_one_by_its_64_so_minted_addresses_share_one_bound()
    {
        static string Of(string address) => Api.Controllers.EventStreams.AddressOf(System.Net.IPAddress.Parse(address));
        Assert.That(Of("203.0.113.7"), Is.EqualTo("203.0.113.7"));
        Assert.That(Of("::ffff:203.0.113.7"), Is.EqualTo("203.0.113.7"), "an IPv4 client on a dual-stack socket is its IPv4 address");
        Assert.That(Of("2001:db8:1:2:aaaa:bbbb:cccc:dddd"), Is.EqualTo(Of("2001:db8:1:2::1")), "one /64, one bound");
        Assert.That(Of("2001:db8:1:2::1"), Is.EqualTo("2001:db8:1:2::/64"));
        Assert.That(Of("2001:db8:1:3::1"), Is.Not.EqualTo(Of("2001:db8:1:2::1")));
        Assert.That(Api.Controllers.EventStreams.AddressOf(null), Is.EqualTo("unknown"));
    }

    [Test]
    public void The_public_stream_is_passed_through_as_an_event_stream_and_get_menu_points_a_watcher_to_it()
    {
        Assert.That(Api.Middleware.RequestLoggingMiddleware.IsEventStream(new Microsoft.AspNetCore.Http.PathString("/api/best/public/events/stream")), Is.True, "never held until it closes");
        Assert.That(Api.Middleware.RequestLoggingMiddleware.IsEventStream(new Microsoft.AspNetCore.Http.PathString("/api/best/public/queries")), Is.False);
        Assert.That(LiveTelemetry.MenuDescribed, Does.Contain("the public surface's stream, with no credential, never does"));
    }

    [Test]
    public void Inputs_being_fetched_are_told_to_the_orders_account_and_the_admin_lane_alone_with_no_id()
    {
        var live = new LiveTelemetry();
        using var mine = live.Listen(admin: false, account: "acct");
        using var other = live.Listen(admin: false, account: "another");
        using var admin = live.Listen(admin: true, account: "platform");
        var at = DateTime.UtcNow;
        var readings = new NodeReadings("host", "n-1", "lab-a", "580", [], at, Fetching:
        [
            new System.Text.Json.Nodes.JsonObject
            {
                ["account"] = "acct", ["order"] = "o-1", ["objects"] = 7, ["objects_fetched"] = 2, ["bytes"] = 1024L, ["total_bytes"] = 4096L
            }
        ]);
        live.TellFetching(readings, at);
        Assert.That(mine.Envelopes.TryRead(out var told), Is.True);
        Assert.That(told!["type"]!.GetValue<string>(), Is.EqualTo(LiveTelemetry.FetchingType));
        Assert.That(told["id"], Is.Null, "telemetry: a Last-Event-ID stays the facts' place");
        Assert.That((told["data"]!["order"]!.GetValue<string>(), told["data"]!["bytes"]!.GetValue<long>(), told["data"]!["total_bytes"]!.GetValue<long>()), Is.EqualTo(("o-1", 1024L, 4096L)));
        Assert.That(told["data"]!["account"], Is.Null);
        Assert.That(admin.Envelopes.TryRead(out _), Is.True);
        Assert.That(other.Envelopes.TryRead(out _), Is.False, "another account hears nothing of it");
        Assert.That(BestEvents.Types, Does.Contain(LiveTelemetry.FetchingType));
        Assert.That(BestEvents.Described, Does.Contain(LiveTelemetry.FetchingType));
    }

    [Test]
    public void An_accounts_stream_carries_and_describes_its_own_change_so_a_type_filter_may_name_it()
    {
        var change = new JsonObject { ["type"] = "AccountChanged", ["correlationid"] = "t-1", ["data"] = new JsonObject { ["event"] = "ApiKeyGenerated" } };
        Assert.That(BestEvents.Passes(change, BestEvents.Types.ToHashSet(StringComparer.Ordinal), null), Is.True, "spec#246");
        Assert.That(BestEvents.Described, Does.Contain("AccountChanged (the account itself changed").And.Contain("get-settings and get-registry for TenantSettingSet").And.Contain("AccountClosed or TenantForgotten end the account").And.Contain("get-model-keys for ModelProviderKeySet"));
        Assert.That(BestEvents.Types.Distinct().Count(), Is.EqualTo(BestEvents.Types.Length));
        Assert.That(BestEvents.AdminTypes, Does.Not.Contain(BestEvents.AccountChanged), "the admin feed is never told it, so its lane does not offer it");
        Assert.That(BestEvents.Types, Does.Contain(BestEvents.NodeChanged), "a type filter may name a node's change too");
        Assert.That(BestEvents.AdminTypes, Does.Not.Contain(BestEvents.NodeChanged), "the admin feed has NodeRegistered and NodeStatusChanged instead");
        Assert.That(BestEvents.Described, Does.Contain("NodeChanged (one of its nodes changed but its state").And.Contain("get-node with that node reads it again"));
        Assert.That((BestEvents.Types.Contains(BestEvents.WorkspaceChanged), BestEvents.AdminTypes.Contains(BestEvents.WorkspaceChanged)), Is.EqualTo((true, false)), "a workspace's people are told on the accounts' streams alone");
        foreach (var told in new[] { BestEvents.OrderChanged, BestEvents.RegistrationChanged, BestEvents.StorageChanged })
            Assert.That((BestEvents.Types.Contains(told), BestEvents.AdminTypes.Contains(told)), Is.EqualTo((true, false)), $"{told} is told on the account's stream alone, and a type filter may name it");
        Assert.That(BestEvents.Described, Does.Contain("get-order with that order reads it again").And.Contain("get-storage reads it again").And.Contain("never its id nor its code; get-account lists the key it took").And.Contain("that order's moving on it"));
        Assert.That(BestEvents.Described, Does.Contain("WorkspaceChanged (a workspace's people moved").And.Contain("where list-workspace-members reads it again on the workspace's route").And.Contain("list-invitations read it again on that account's route").And.Not.Contain("not told on it yet"));
        var moved = new JsonObject { ["type"] = BestEvents.NodeChanged, ["correlationid"] = "n-1", ["data"] = new JsonObject { ["node"] = "lab-a", ["event"] = "NodeKeyRevoked" } };
        var state = new JsonObject { ["type"] = "NodeStateChanged", ["correlationid"] = "n-1", ["data"] = new JsonObject { ["node"] = "lab-a", ["state"] = "up" } };
        Assert.That((BestEvents.Concerns(moved, "n-1"), BestEvents.Concerns(state, "n-1")), Is.EqualTo((false, true)),
            "a node's own key reads its state, never its account's NodeChanged, though both are correlated by its id");
        Assert.That(BestEvents.AdminTypes, Does.Contain("JobQueued"));
    }
}
