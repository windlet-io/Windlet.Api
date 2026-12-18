using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Windlet.Contracts;
using Windlet.Services;

namespace Windlet.Tests;

/// <summary>
/// The telemetry on the events stream (Windlet.Ui#50, Windlet.Ui#57): the menu on every account's stream, as it stands when the
/// stream opens and each time it changes, so a page never shows a card taken or a node gone; every node's readings on the admin
/// lane's, at most once a second a node. Neither is a fact: no id, never in the log, never for a node's credential or a stream
/// filtered to one correlation.
/// </summary>
// Its tests run in parallel, each on an instance and a host of its own (Windlet.Ui#193): a watch reads until what it waits for is told and a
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

    /// <summary>The card the watching account's own node reports, what its orders name by Model and own_models lists (Windlet.Ui#234).</summary>
    private const string Model = "NVIDIA GeForce RTX 5090";

    /// <summary>The order's disk: less than the card's, market.own_disk_bytes, so what a placed order holds of a node's free disk is the test's to set.</summary>
    private const long OrderDisk = 20L * 1024 * 1024 * 1024;

    private static Task<HttpResponseMessage> Readings(HttpClient node, string account, string name, object? device = null, long? freeDisk = null) => node.PostAsync($"/api/best/tenants/{account}/commands",
        Testbed.Envelope("report-readings", "ReportReadings", new { TenantId = account, Node = name, Driver = "580.95", Contract = 2, Devices = new[] { device ?? Rtx }, HostMemoryBytes = 64L * 1024 * 1024 * 1024, FreeDiskBytes = freeDisk }));

    private Task<HttpResponseMessage> RunJob(HttpClient agent, string account, string id, long diskBytes = OrderDisk) => agent.PostAsync($"/api/best/tenants/{account}/commands",
        Testbed.Envelope("run-job", "RunJob", new { CorrelationId = id, TenantId = account, Model, DiskBytes = diskBytes, Image = "ghcr.io/example/x:1" }));

    /// <summary>An account watching its stream, a node of its own up with its card free, and the menu told so.</summary>
    private async Task<(Task<List<Testbed.SseEvent>> Watching, HttpClient Node, HttpClient Agent, string Account)> UpAsync(string name, Func<List<Testbed.SseEvent>, bool> until, TimeSpan? timeout = null)
    {
        var account = Guid.NewGuid().ToString();
        var agent = _factory.WithKey(await Testbed.KeyFor(_factory, account));
        var watching = await WatchAsync(agent, $"/api/best/tenants/{account}/events/stream", until, timeout);
        var (key, _, _) = await Testbed.NodeKeyFor(_factory, account, name);
        var node = _factory.WithKey(key);
        Assert.That((await Readings(node, account, name)).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        _factory.Market.Up(account, name);
        _factory.Events.Tell(AdminFeed.Tenant, "NodeStateChanged", new JsonObject { ["node"] = name, ["state"] = "up" }, name);
        await Task.Delay(500);
        return (watching, node, agent, account);
    }

    /// <summary>A node of the account's up with its card free, an order of the account queued for it, and the account's stream opened
    /// once the reading's own reads are past, so nothing but a fact moves the menu.</summary>
    private async Task<(Task<List<Testbed.SseEvent>> Watching, HttpClient Node, string Account, string Order)> OrderedAsync(string name, TimeSpan? watch = null)
    {
        var (_, node, agent, account) = await UpAsync(name, _ => false, TimeSpan.FromSeconds(1));
        var id = Guid.NewGuid().ToString();
        var ordered = await RunJob(agent, account, id);
        Assert.That(ordered.StatusCode, Is.EqualTo(HttpStatusCode.Created), await ordered.Content.ReadAsStringAsync());
        await Task.Delay(LiveTelemetryFeeder.Confirm + TimeSpan.FromMilliseconds(500));
        var watching = Testbed.ReadStreamAsync(agent, $"/api/best/tenants/{account}/events/stream",
            e => e.Count(x => x.Type() == LiveTelemetry.MenuType) >= 2, watch ?? TimeSpan.FromSeconds(6), telemetry: true);
        await Task.Delay(300);
        _factory.Market.Unrefreshed = true;
        return (watching, node, account, id);
    }

    private void Placed(string id, string account, string name)
    {
        _factory.Market.Place(id, account, name);
        _factory.Events.Tell(AdminFeed.Tenant, "JobPlaced", new JsonObject { ["order"] = id, ["account"] = account }, id);
    }

    /// <summary>A node of a new account's own with one card or two, its readings reported with this free disk, and up; Report sends the next.</summary>
    private async Task<(HttpClient Agent, Func<long, bool, Task<HttpResponseMessage>> Report, string Account)> OwnNodeAsync(string name, long freeDisk, bool two = false)
    {
        const long GiB = 1024L * 1024 * 1024;
        var account = Guid.NewGuid().ToString();
        var agent = _factory.WithKey(await Testbed.KeyFor(_factory, account));
        var (key, _, _) = await Testbed.NodeKeyFor(_factory, account, name);
        var node = _factory.WithKey(key);
        Task<HttpResponseMessage> Report(long free, bool draining) => node.PostAsync($"/api/best/tenants/{account}/commands",
            Testbed.Envelope("report-readings", "ReportReadings", new { TenantId = account, Node = name, Driver = "580.95", Contract = 2, Devices = two ? new[] { Rtx, Rtx1 } : new[] { Rtx }, HostMemoryBytes = 64 * GiB, FreeDiskBytes = free, Draining = draining }));
        Assert.That((await Report(freeDisk, false)).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        _factory.Market.Up(account, name);
        _factory.Events.Tell(AdminFeed.Tenant, "NodeStateChanged", new JsonObject { ["node"] = name, ["state"] = "up" }, name);
        return (agent, Report, account);
    }

    [Test]
    [NonParallelizable] // its timing is what it proves, so a busy machine must not stretch it
    public async Task A_fact_moves_the_menu_within_a_second_with_the_index_refreshed_before_the_read()
    {
        var (watching, node, account, id) = await OrderedAsync("lab-f");
        try
        {
            var told = System.Diagnostics.Stopwatch.StartNew();
            Placed(id, account, "lab-f");
            var menus = Menus(await watching).Select(Card).ToList();
            told.Stop();
            Assert.That(menus, Is.EqualTo(new[] { (1, 1), (1, 0) }),
                "the menu as the stream opens, then the card taken by the order: seen only because the index was refreshed before the read");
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
        var (watching, node, account, id) = await OrderedAsync("lab-g");
        try
        {
            _factory.Market.Refreshable = false;
            var before = _factory.Market.Refreshes;
            Placed(id, account, "lab-g");
            for (var waited = 0; _factory.Market.Refreshes == before && waited < 3000; waited += 20) await Task.Delay(20);
            Assert.That(_factory.Market.Refreshes, Is.GreaterThan(before), "the fact's refresh was tried, and failed");
            _factory.Market.Refreshable = true;
            var menus = Menus(await watching).Select(Card).ToList();
            Assert.That(menus, Is.EqualTo(new[] { (1, 1), (1, 0) }),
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
        var (watching, node, account, id) = await OrderedAsync("lab-h", (LiveTelemetryFeeder.RefreshTries + 3) * (LiveTelemetryFeeder.Reopen + LiveTelemetryFeeder.Gather) + TimeSpan.FromSeconds(1));
        try
        {
            _factory.Market.Refreshable = false;
            var before = _factory.Market.Refreshes;
            Placed(id, account, "lab-h");
            await Task.Delay((LiveTelemetryFeeder.RefreshTries + 3) * (LiveTelemetryFeeder.Reopen + LiveTelemetryFeeder.Gather));
            Assert.That(_factory.Market.Refreshes - before, Is.EqualTo(LiveTelemetryFeeder.RefreshTries),
                "each try a Reopen apart, then no more: a store that never refreshes is not read on a timer");
            var menus = Menus(await watching).Select(Card).ToList();
            Assert.That(menus, Is.EqualTo(new[] { (1, 1) }), "the index never showed the order, so the menu never moved");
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
        var (watching, node, _, account) = await UpAsync("lab-d", MenusTold(3));
        _factory.Market.Readable = false;
        // As the readings exchange carries them while the store cannot answer (the edge's own check of the node's key reads it too).
        await _factory.Market.PublishAsync(new NodeReadings(account, FakeMarket.NodeIdOf(account, "lab-d"), "lab-d", "580.95",
            (JsonArray)JsonSerializer.SerializeToNode(new[] { BusyRtx })!, DateTime.UtcNow, HostMemoryBytes: 64L * 1024 * 1024 * 1024, Contract: 2));
        await Task.Delay(1500);
        _factory.Market.Readable = true;

        var menus = Menus(await watching).Select(Card).ToList();
        node.Dispose();
        Assert.That(menus, Is.EqualTo(new[] { (0, 0), (1, 1), (1, 0) }),
            "a read that failed tells nobody that no card is free; the card its owner took is told once the store answers, with no other change");
    }

    [Test]
    [NonParallelizable] // its timing is what it proves, so a busy machine must not stretch it
    public async Task A_reading_that_moves_the_menu_is_read_again_once_the_index_shows_it()
    {
        var (watching, node, _, account) = await UpAsync("lab-e", MenusTold(3));
        _factory.Market.IndexLag = TimeSpan.FromMilliseconds(400);
        Assert.That((await Readings(node, account, "lab-e", BusyRtx)).StatusCode, Is.EqualTo(HttpStatusCode.Created));

        var menus = Menus(await watching).Select(Card).ToList();
        node.Dispose();
        Assert.That(menus, Is.EqualTo(new[] { (0, 0), (1, 1), (1, 0) }),
            "the read a moment after the reading saw the index before it; the second read tells the card taken by its owner");
    }

    [Test]
    public async Task A_reading_that_only_lowers_the_free_disk_below_the_cards_disk_moves_the_menu()
    {
        var (watching, node, _, account) = await UpAsync("lab-g", LastMenu(m => ShortOfCard(m) == "disk"));
        const long GiB = 1024L * 1024 * 1024;
        // Past the up reading's own second read, so only the next reading can move the menu.
        await Task.Delay(LiveTelemetryFeeder.Confirm + TimeSpan.FromMilliseconds(500));
        Assert.That((await Readings(node, account, "lab-g", freeDisk: 10 * GiB)).StatusCode, Is.EqualTo(HttpStatusCode.Created));

        var last = Menus(await watching).Last();
        node.Dispose();
        Assert.That((Card(last), ShortOfCard(last)), Is.EqualTo(((1, 0), "disk")),
            "the card is free, but 10 GiB no longer holds its 50 GiB disk (market.own_disk_bytes): what the menu is read from moved, though no card did");
    }

    [Test]
    public async Task A_reading_moves_the_menu_when_the_free_disk_less_what_the_nodes_orders_hold_crosses_the_cards_disk()
    {
        const long GiB = 1024L * 1024 * 1024;
        var (agent, report, account) = await OwnNodeAsync("lab-h", 60 * GiB, two: true);
        var id = Guid.NewGuid().ToString();
        var ordered = await RunJob(agent, account, id);
        Assert.That(ordered.StatusCode, Is.EqualTo(HttpStatusCode.Created), await ordered.Content.ReadAsStringAsync());
        Placed(id, account, "lab-h");
        await Task.Delay(LiveTelemetryFeeder.Confirm + TimeSpan.FromMilliseconds(500));

        var watching = await WatchAsync(agent, $"/api/best/tenants/{account}/events/stream", LastMenu(m => Card(m) == (2, 1)));
        Assert.That((await report(95 * GiB, false)).StatusCode, Is.EqualTo(HttpStatusCode.Created));

        var menus = Menus(await watching).Select(Card).ToList();
        Assert.That(menus.First(), Is.EqualTo((2, 0)), "60 GiB less the order's 20 held leaves 40, short of the card's 50");
        Assert.That(menus.Last(), Is.EqualTo((2, 1)),
            "95 GiB less 20 holds the other card's 50: the free disk less what is held moved, though 60 and 95 each hold 50 alone");
    }

    [Test]
    [NonParallelizable] // its timing is what it proves, so a busy machine must not stretch it
    public async Task The_most_disk_a_card_can_get_moves_on_the_stream_to_the_byte_and_says_short_of_disk_once_the_cards_disk_does_not_fit()
    {
        const long GiB = 1024L * 1024 * 1024;
        var (agent, report, account) = await OwnNodeAsync("lab-m", 200 * GiB);
        await Task.Delay(LiveTelemetryFeeder.Confirm + TimeSpan.FromMilliseconds(500));

        var watching = await WatchAsync(agent, $"/api/best/tenants/{account}/events/stream", MenusTold(4));
        Assert.That((await report(197 * GiB, false)).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        await Task.Delay(LiveTelemetryFeeder.Settle + TimeSpan.FromMilliseconds(500));
        Assert.That((await report(153 * GiB, false)).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        await Task.Delay(LiveTelemetryFeeder.Settle + TimeSpan.FromMilliseconds(500));
        Assert.That((await report(10 * GiB, false)).StatusCode, Is.EqualTo(HttpStatusCode.Created));

        var menus = Menus(await watching);
        Assert.That(menus.Select(DiskMost), Is.EqualTo(new long?[] { 200 * GiB, 197 * GiB, 153 * GiB, 10 * GiB }),
            "told when the stream opens and each time a reading moves it, to the byte (Windlet.Ui#217): 197 is never read as 195");
        Assert.That((Card(menus.Last()), ShortOfCard(menus.Last())), Is.EqualTo(((1, 0), "disk")), "10 GiB no longer holds the card's 50");
        Assert.That(ShortOfCard(menus.First()), Is.Empty);
    }

    [Test]
    public async Task A_free_disk_crossing_the_cards_disk_with_an_order_holding_all_of_it_still_moves_short_of()
    {
        const long GiB = 1024L * 1024 * 1024;
        var (agent, report, account) = await OwnNodeAsync("lab-s", 45 * GiB);
        var id = Guid.NewGuid().ToString();
        var ordered = await RunJob(agent, account, id, 60 * GiB);
        Assert.That(ordered.StatusCode, Is.EqualTo(HttpStatusCode.Created), await ordered.Content.ReadAsStringAsync());
        Placed(id, account, "lab-s");
        await Task.Delay(LiveTelemetryFeeder.Confirm + TimeSpan.FromMilliseconds(500));

        var watching = await WatchAsync(agent, $"/api/best/tenants/{account}/events/stream", LastMenu(m => ShortOfCard(m) == "booked"));
        Assert.That((await report(55 * GiB, false)).StatusCode, Is.EqualTo(HttpStatusCode.Created));

        var menus = Menus(await watching);
        Assert.That(ShortOfCard(menus.First()), Is.EqualTo("booked,disk"), "45 GiB does not hold the card's 50, with or without the order");
        Assert.That(ShortOfCard(menus.Last()), Is.EqualTo("booked"), "55 does, less the 60 the order holds leaves nothing: only the reason moved");
        Assert.That(menus.Select(DiskMost).Distinct(), Is.EqualTo(new long?[] { 0 }), "the order holds all of it either way");
    }

    [Test]
    public async Task A_node_starting_to_drain_is_told_on_the_stream_as_its_card_short_of_draining()
    {
        const long GiB = 1024L * 1024 * 1024;
        var (agent, report, account) = await OwnNodeAsync("lab-d", 500 * GiB);
        await Task.Delay(LiveTelemetryFeeder.Confirm + TimeSpan.FromMilliseconds(500));

        var watching = await WatchAsync(agent, $"/api/best/tenants/{account}/events/stream", LastMenu(m => ShortOfCard(m) == "draining"));
        Assert.That((await report(500 * GiB, true)).StatusCode, Is.EqualTo(HttpStatusCode.Created));

        var menus = Menus(await watching);
        Assert.That((Card(menus.First()), DiskMost(menus.First())), Is.EqualTo(((1, 1), (long?)500 * GiB)));
        Assert.That((Card(menus.Last()), DiskMost(menus.Last())), Is.EqualTo(((1, 0), (long?)null)), "the node that was the only one can no longer take an order");
    }

    [Test]
    public async Task At_a_menu_step_of_0_get_menu_and_the_stream_tell_a_cards_most_disk_as_it_moves_within_what_was_one_step()
    {
        const long GiB = 1024L * 1024 * 1024;
        _factory.Accounting.HoldPlatformSetting(Windlet.Services.Platform.PlatformSettings.MarketMenuStepBytes, "0");
        var (agent, report, account) = await OwnNodeAsync("lab-x", 73 * GiB + GiB / 2);
        await Task.Delay(LiveTelemetryFeeder.Confirm + TimeSpan.FromMilliseconds(500));

        var menu = await Testbed.Json(await agent.GetAsync($"/api/best/tenants/{account}/queries/get-menu"));
        var card = menu.GetProperty("own_models").EnumerateArray().Single(m => m.GetProperty("model").GetString() == Model);
        Assert.That(card.GetProperty("disk_most_bytes").GetInt64(), Is.EqualTo(73 * GiB + GiB / 2), "the free disk as it is");

        var watching = await WatchAsync(agent, $"/api/best/tenants/{account}/events/stream", LastMenu(m => DiskMost(m) == 74 * GiB));
        Assert.That((await report(74 * GiB, false)).StatusCode, Is.EqualTo(HttpStatusCode.Created));

        var told = Menus(await watching).Select(DiskMost).ToList();
        Assert.That(told.First(), Is.EqualTo(73 * GiB + GiB / 2));
        Assert.That(told.Last(), Is.EqualTo(74 * GiB), "a free disk that moves within what was one 5 GiB step is read again and told");
    }

    /// <summary>The card's entry in the told menu's own_models; null while no node of the account reports it.</summary>
    private static JsonElement? OwnCard(Testbed.SseEvent menu) =>
        menu.Data.GetProperty("data").GetProperty("own_models") is { ValueKind: JsonValueKind.Array } models
            ? models.EnumerateArray().Where(m => m.GetProperty("model").GetString() == Model).Select(m => (JsonElement?)m).FirstOrDefault()
            : null;

    /// <summary>How many of the card are up on the account's nodes and how many could start an order now; none while it is not listed.</summary>
    private static (int Devices, int Free) Card(Testbed.SseEvent menu) =>
        OwnCard(menu) is { } card ? (card.GetProperty("devices").GetInt32(), card.GetProperty("devices_free").GetInt32()) : (0, 0);

    private static string ShortOfCard(Testbed.SseEvent menu) =>
        OwnCard(menu) is { } card ? string.Join(",", card.GetProperty("short_of").EnumerateArray().Select(r => r.GetString())) : "";

    private static long? DiskMost(Testbed.SseEvent menu) =>
        OwnCard(menu) is { } card && card.GetProperty("disk_most_bytes") is { ValueKind: JsonValueKind.Number } most ? most.GetInt64() : null;

    [Test]
    [NonParallelizable] // its timing is what it proves, so a busy machine must not stretch it
    public async Task An_accounts_stream_opens_with_the_menu_and_follows_it_as_a_node_comes_up_and_an_order_takes_its_device()
    {
        var account = Guid.NewGuid().ToString();
        using var agent = _factory.WithKey(await Testbed.KeyFor(_factory, account));
        var watching = Testbed.ReadStreamAsync(agent, $"/api/best/tenants/{account}/events/stream",
            e => e.Count(x => x.Type() == LiveTelemetry.MenuType) >= 3, TimeSpan.FromSeconds(15), telemetry: true);
        await Task.Delay(300);

        var (key, _, _) = await Testbed.NodeKeyFor(_factory, account, "lab-a");
        using var node = _factory.WithKey(key);
        Assert.That((await Readings(node, account, "lab-a")).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        _factory.Market.Up(account, "lab-a");
        // As the Synchroniser tells the admin feed what moved the market.
        _factory.Events.Tell(AdminFeed.Tenant, "NodeStateChanged", new JsonObject { ["node"] = "lab-a", ["state"] = "up" }, "lab-a");
        await Task.Delay(500);

        var id = Guid.NewGuid().ToString();
        var ordered = await RunJob(agent, account, id);
        Assert.That(ordered.StatusCode, Is.EqualTo(HttpStatusCode.Created), await ordered.Content.ReadAsStringAsync());
        _factory.Market.Place(id, account, "lab-a");
        _factory.Events.Tell(AdminFeed.Tenant, "JobPlaced", new JsonObject { ["order"] = id, ["account"] = account }, id);

        var menus = Menus(await watching);
        Assert.That(menus[0].Data.GetProperty("data").GetProperty("own_models").GetArrayLength(), Is.EqualTo(0), "no card of the account's at first");
        Assert.That(menus.Select(Card), Is.EqualTo(new[] { (0, 0), (1, 1), (1, 0) }),
            "no card at first, then the node's card free once it is up, then taken by the order: each change once, with no read again by the page");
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
        Assert.That(own, Has.Count.EqualTo(1), "its host hears its own node's readings, at most once a second (Windlet.Ui#160)");
        var mine = own[0].Data.GetProperty("data");
        Assert.Multiple(() =>
        {
            Assert.That(own[0].Id, Is.Null, "telemetry, no id");
            Assert.That(mine.GetProperty("node").GetString(), Is.EqualTo("lab-b"));
            Assert.That(mine.GetProperty("driver").GetString(), Is.EqualTo("580.95"));
            Assert.That(mine.GetProperty("devices")[0].GetProperty("name").GetString(), Is.EqualTo("NVIDIA GeForce RTX 5090"));
            Assert.That(mine.EnumerateObject().Select(p => p.Name), Has.None.AnyOf("node_id", "account", "state", "status", "sizes", "floors"),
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
        Assert.That(BestEvents.Types, Does.Contain(LiveTelemetry.ReadingsType), "an account's own nodes' readings are on its stream (Windlet.Ui#160)");
    }

    private const string O = "o-1";
    private const string N = "n-1";
    private const string Mine = "acct";
    private static readonly DateTime Now = new(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);

    private static NodeReadings Of(string step, JsonObject entry)
    {
        entry["account"] = Mine;
        entry["order"] = O;
        entry["attempt"] = 1;
        JsonArray one = [entry];
        return new NodeReadings(Mine, N, "lab-a", "580", [new JsonObject { ["id"] = "gpu-0", ["utilisation_pct"] = 5 }], Now,
            Fetching: step == LiveTelemetry.FetchingType ? one : null, Pulling: step == LiveTelemetry.PullProgressType ? one : null, Starting: step == LiveTelemetry.StartingType ? one : null);
    }

    /// <summary>Each type of telemetry about one order or one node, told as the feeder tells it, and the one it is about.</summary>
    private static IEnumerable<TestCaseData> AboutOne()
    {
        TestCaseData Case(string type, string about, Action<LiveTelemetry> tell) => new TestCaseData(type, about, tell).SetArgDisplayNames(type);
        yield return Case(LiveTelemetry.FetchingType, O, l => l.TellFetching(Of(LiveTelemetry.FetchingType, new JsonObject { ["objects"] = 1 }), Now));
        yield return Case(LiveTelemetry.PullProgressType, O, l => l.TellPulling(Of(LiveTelemetry.PullProgressType, new JsonObject { ["bytes"] = 1, ["total_bytes"] = 2, ["total_final"] = true }), Now));
        yield return Case(LiveTelemetry.StartingType, O, l => l.TellStarting(Of(LiveTelemetry.StartingType, new JsonObject { ["step"] = "container", ["seconds"] = 40 }), Now));
        yield return Case(LiveTelemetry.WaitingType, O, l => l.TellWaiting(Mine, [(O, 2, ["image"], Now)], Now));
        yield return Case(LiveTelemetry.OrderReadingsType, O, l => l.TellOrderReadings(Of("", []), [new Windlet.Contracts.Model.Platform.Order { Id = O, AccountId = Mine, Size = "own", Image = "x", PricePerSecond = 0, QueuedAt = Now, Phase = "running", NodeId = N, Device = "gpu-0" }], Now));
        yield return Case(LiveTelemetry.OrderLogsType, O, l => l.TellOrderLogs(new JobLogs(Mine, O, [new LogChunk(0, "out", Now, "a line", 0, false)]), Now));
        yield return Case(LiveTelemetry.ReadingsType, N, l => l.TellNodeReadings(Mine, N, new JsonObject { ["node"] = "lab-a" }, Now, Now));
    }

    [TestCaseSource(nameof(AboutOne))]
    public async Task Telemetry_about_one_order_or_node_reaches_the_stream_filtered_to_it_and_no_other(string type, string about, Action<LiveTelemetry> tell)
    {
        var account = Mine;
        using var agent = _factory.WithKey(await Testbed.KeyFor(_factory, account));
        var live = _factory.Services.GetRequiredService<LiveTelemetry>();
        Task<List<Testbed.SseEvent>> Watch(string correlation, TimeSpan longest) => Testbed.ReadStreamAsync(agent,
            $"/api/best/tenants/{account}/events/stream?correlationId={correlation}", e => e.Any(x => x.Type() == type), longest, telemetry: true);
        var its = Watch(about, Patience);
        var another = Watch("another", TimeSpan.FromSeconds(3));
        await Testbed.Until(() => live.Listening(account) == 2);
        tell(live);

        var told = await its;
        Assert.That(told.Select(e => e.Type()), Is.EqualTo(new[] { type }), "on the stream of the one it is about, and nothing beside it");
        Assert.That((told[0].Id, told[0].Data.GetProperty("correlationid").GetString()), Is.EqualTo(((string?)null, about)), "telemetry: no id, and what it is about");
        Assert.That(await another, Is.Empty);
    }

    [Test]
    public void Every_type_of_telemetry_on_an_accounts_stream_is_about_one_order_or_node_or_named_here_as_about_neither()
    {
        string[] neither = [LiveTelemetry.MenuType, LiveTelemetry.WorkspacesType, LiveTelemetry.KeyUsedType];
        var all = typeof(LiveTelemetry).GetFields().Where(f => f.IsLiteral && f.Name.EndsWith("Type", StringComparison.Ordinal)).Select(f => (string)f.GetRawConstantValue()!);
        Assert.That(AboutOne().Select(c => (string)c.Arguments[0]!).Concat(neither).Append(LiveTelemetry.PlatformLogsType), Is.EquivalentTo(all),
            "a new type is proven to reach its filtered stream, or said here to be about neither");
    }

    [Test]
    public void An_orders_wait_is_told_when_it_changes_and_once_per_attempt_and_never_for_one_that_waits_for_nothing()
    {
        var live = new LiveTelemetry();
        using var mine = live.Listen(admin: false, account: Mine);
        using var other = live.Listen(admin: false, account: "other");
        using var admin = live.Listen(admin: true);
        List<(int Attempt, string Waits)> Heard(ILiveListener l)
        {
            var heard = new List<(int, string)>();
            while (l.Envelopes.TryRead(out var e)) heard.Add((e["data"]!["attempt"]!.GetValue<int>(), string.Join(",", e["data"]!["waits_for"]!.AsArray().Select(w => w!.GetValue<string>()))));
            return heard;
        }

        live.TellWaiting(Mine, [(O, 1, [], Now)], Now);
        Assert.That(Heard(mine), Is.Empty, "a node could take it now: it is placed within moments");
        live.TellWaiting(Mine, [(O, 2, ["image"], Now)], Now);
        live.TellWaiting(Mine, [(O, 2, ["image"], Now)], Now);
        Assert.That(Heard(mine), Is.EqualTo(new[] { (2, "image") }), "given back: its new wait, once");
        live.TellWaiting(Mine, [(O, 2, ["booked"], Now)], Now);
        live.TellWaiting(Mine, [(O, 2, [], Now)], Now);
        live.TellWaiting(Mine, [], Now);
        live.TellWaiting(Mine, [(O, 3, ["booked"], Now)], Now);
        Assert.That(Heard(mine), Is.EqualTo(new[] { (2, "booked"), (2, ""), (3, "booked") }));
        Assert.That(Heard(other).Concat(Heard(admin)), Is.Empty, "its account's alone");

        mine.Dispose();
        live.TellWaiting(Mine, [(O, 3, ["image"], Now)], Now);
        using var later = live.Listen(admin: false, account: Mine);
        live.TellWaiting(Mine, [(O, 3, ["image"], Now)], Now);
        Assert.That(Heard(later), Is.EqualTo(new[] { (3, "image") }), "what came while nobody listened is not kept as told");
    }

    [Test]
    public async Task The_waits_of_an_account_are_read_again_for_its_own_facts_and_readings_and_never_for_anothers()
    {
        var (_, _, agent, account) = await UpAsync("lab-q", _ => false, TimeSpan.FromSeconds(1));
        var live = _factory.Services.GetRequiredService<LiveTelemetry>();
        await Testbed.Until(() => live.Listening(account) == 0);
        await Task.Delay(LiveTelemetryFeeder.Confirm);
        _ = Testbed.ReadStreamAsync(agent, $"/api/best/tenants/{account}/events/stream", _ => false, Patience, telemetry: true);
        await Testbed.Until(() => live.Listening(account) == 1);
        int Reads() => _factory.Market.QueuedRead.Count(a => a == account);
        var before = Reads();
        _factory.Events.Tell(AdminFeed.Tenant, "JobQueued", new JsonObject { ["order"] = O, ["account"] = "another" }, O);
        await Task.Delay(LiveTelemetryFeeder.Gather * 4);
        Assert.That(Reads(), Is.EqualTo(before), "another account's fact moves nothing of this one's orders");
        _factory.Events.Tell(AdminFeed.Tenant, "JobQueued", new JsonObject { ["order"] = O, ["account"] = account }, O);
        await Testbed.Until(() => Reads() > before);
    }

    [Test]
    public async Task An_order_its_node_gave_back_is_told_queued_again_and_then_what_it_waits_for_as_get_order_says_it()
    {
        var (_, _, agent, account) = await UpAsync("lab-w", _ => false, TimeSpan.FromSeconds(1));
        var id = Guid.NewGuid().ToString();
        Assert.That((await RunJob(agent, account, id)).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        _factory.Market.Place(id, account, "lab-w");
        var live = _factory.Services.GetRequiredService<LiveTelemetry>();
        await Testbed.Until(() => live.Listening(account) == 0);
        var watching = Testbed.ReadStreamAsync(agent, $"/api/best/tenants/{account}/events/stream?correlationId={id}", e => e.Any(x => x.Type() == LiveTelemetry.WaitingType), Patience, telemetry: true);
        await Testbed.Until(() => live.Listening(account) == 1);
        _factory.Market.Requeue(id, "its image is larger than the node allows");
        _factory.Events.Tell(AdminFeed.Tenant, "JobQueued", new JsonObject { ["order"] = id, ["account"] = account }, id);

        var told = (await watching).Single(e => e.Type() == LiveTelemetry.WaitingType).Data.GetProperty("data");
        var read = (await Testbed.Json(await agent.GetAsync($"/api/best/tenants/{account}/queries/get-order?order={id}"))).GetProperty("order");
        Assert.That(told.GetProperty("attempt").GetInt32(), Is.EqualTo(2));
        Assert.That(told.GetProperty("waits_for").GetRawText(), Is.EqualTo(read.GetProperty("waits_for").GetRawText()).And.Not.EqualTo("[]"));
        Assert.That(told.GetProperty("gives_up_at").GetDateTime(), Is.EqualTo(read.GetProperty("gives_up_at").GetDateTime()).Within(TimeSpan.FromMilliseconds(1)));
    }

    [Test]
    public void The_menu_is_told_only_when_it_changes_and_a_nodes_readings_at_most_once_per_interval()
    {
        var live = new LiveTelemetry();
        using var listener = live.Listen(admin: true);
        var at = DateTime.UtcNow;
        var free = new { own_models = new[] { new { model = Model, devices_free = 1 } } };
        var taken = new { own_models = new[] { new { model = Model, devices_free = 0 } } };
        Assert.That(live.TellMenu(free, at), Is.True);
        Assert.That(live.TellMenu(free, at.AddSeconds(1)), Is.False, "the same menu is not told again");
        Assert.That(live.TellMenu(taken, at.AddSeconds(2)), Is.True);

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
        Assert.That(first!["data"]!.ToJsonString(), Does.Contain("\"devices_free\":0"));
        Assert.That(late.Envelopes.TryRead(out _), Is.False, "and no fleet readings: get-fleet-node's shape is the admin lane's");
    }

    [Test]
    public void A_nodes_readings_go_to_its_own_account_alone_at_most_once_a_second_and_never_older_than_the_last_told()
    {
        var live = new LiveTelemetry();
        using var mine = live.Listen(admin: false, account: "host");
        using var other = live.Listen(admin: false, account: "other");
        using var admin = live.Listen(admin: true);
        var at = DateTime.UtcNow;
        JsonObject View(int use) => new()
        {
            ["node"] = "lab-a", ["observed_at"] = at.AddSeconds(use).ToString("O"),
            ["devices"] = new JsonArray(new JsonObject { ["utilisation_pct"] = use })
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
            Assert.That(Heard(other).Concat(Heard(admin)), Is.Empty, "another account and the admin lane hear none of it");
            Assert.That(BestEvents.Described, Does.Contain(LiveTelemetry.NodeReadingsDescribed));
        });

        var later = at + LiveTelemetry.ReadingsEvery * 2;
        Assert.That(live.TellNodeReadings("host", "n-1", View(1), at.AddSeconds(1), later), Is.False, "the same readings tell nothing");
        Assert.That(live.TellNodeReadings("host", "n-1", View(0), at, later), Is.False, "never readings older than the last told");
        Assert.That(live.TellNodeReadings("host", "n-1", View(4), at.AddSeconds(4), later), Is.True, "past its second, new readings are told");
        Assert.That(Heard(mine).Select(e => e["data"]!["devices"]![0]!["utilisation_pct"]!.GetValue<int>()), Is.EqualTo(new[] { 4 }));

        live.ForgetNode("n-1");
        Assert.That(live.TellNodeReadings("host", "n-1", View(4), at.AddSeconds(4), later), Is.True, "a node forgotten is told afresh");
    }

    [Test]
    public void A_nodes_readings_view_is_get_nodes_node_with_those_readings_joined_in()
    {
        const long GiB = 1024L * 1024 * 1024;
        var at = new DateTime(2026, 11, 7, 12, 0, 0, DateTimeKind.Utc);
        JsonArray devices = [new JsonObject
        {
            ["id"] = "gpu-0", ["name"] = "NVIDIA A100 80GB PCIe", ["memory"] = new JsonObject { ["total_bytes"] = 80 * GiB, ["free_bytes"] = 75 * GiB },
            ["compute"] = new JsonArray(new JsonObject { ["api"] = "cuda", ["version"] = "12.4" }), ["utilisation_pct"] = 40
        }];
        var r = new NodeReadings("host", "n-1", "lab-a", "580.95", devices, at, HostMemoryBytes: 64 * GiB, Build: "abc1234", FreeDiskBytes: 900 * GiB,
            Draining: true, Contract: 1, FailedBuild: "def5678", JobNetwork: true, JobPort: true, WantedBuild: "f00d");
        var view = Windlet.Services.Platform.Views.NodeReadingsView(r);
        var record = new Windlet.Contracts.Model.Platform.NodeRecord
        {
            Id = "n-1", Name = "lab-a", AccountId = "host", State = "up", Driver = r.Driver, ObservedAt = at, Devices = (JsonArray)devices.DeepClone(),
            HostMemoryBytes = r.HostMemoryBytes, Build = r.Build, FreeDiskBytes = r.FreeDiskBytes, Draining = true, JobNetwork = true, JobPort = true, Contract = 1, FailedBuild = "def5678"
        };
        var node = JsonSerializer.SerializeToNode(Windlet.Services.Platform.Views.Node(record, "f00d"))!.AsObject();
        Assert.That(view["node"]!.GetValue<string>(), Is.EqualTo(node["name"]!.GetValue<string>()));
        foreach (var (key, value) in view.Where(p => p.Key != "node"))
            Assert.That(value?.ToJsonString(), Is.EqualTo(node[key]?.ToJsonString()), $"{key} as get-node shows it");
        Assert.That(view.Select(p => p.Key), Is.EquivalentTo(new[] { "settings_said", "wanted_build", "node", "driver", "build", "observed_at", "devices", "host_memory_bytes", "draining", "job_network", "job_port", "job_land", "contract", "held", "failed_build", "image_bound_bytes", "image_room_bytes", "free_disk_bytes", "download_bytes_per_second", "download_measured_at" }), "no sizes or floors: every card is the account's own (Windlet.Ui#234)");
    }

    [Test]
    public void A_started_orders_device_readings_go_to_its_account_alone_naming_the_order_never_the_node_or_the_device_at_most_once_a_second()
    {
        var live = new LiveTelemetry();
        using var mine = live.Listen(admin: false, account: "acct");
        using var other = live.Listen(admin: false, account: "other");
        using var admin = live.Listen(admin: true);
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
            Assert.That(other.Envelopes.TryRead(out _) || admin.Envelopes.TryRead(out _), Is.False, "another account and the admin lane hear nothing of it");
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
    public void Each_account_hears_the_menu_of_its_own_nodes_and_the_admin_lane_the_whole()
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
        Assert.That(live.TellMenu(whole, at, Mine), Is.True);
        Assert.That((Devices(a), Devices(b), Devices(admin)), Is.EqualTo(((int?)2, (int?)0, (int?)3)), "each account its own nodes alone (Windlet.Ui#170), the admin lane every node");

        free["acct-a"] = 1;
        Assert.That(live.TellMenu(whole, at.AddSeconds(1), Mine), Is.True);
        Assert.That((Devices(a), Devices(b), Devices(admin)), Is.EqualTo(((int?)1, (int?)null, (int?)null)), "only the account whose menu moved is told");

        using var late = live.Listen(admin: false, account: "acct-c");
        Assert.That(Devices(late), Is.EqualTo(0), "a stream opened later is told its own account's menu at once, never the whole");

        Assert.That(live.TellMenu(whole, at.AddSeconds(2)), Is.True, "told with no account's own");
        Assert.That((Devices(a), Devices(b), Devices(late)), Is.EqualTo(((int?)3, (int?)3, (int?)3)), "every signed-in stream hears the one menu told");
    }

    [Test]
    public async Task The_public_surface_has_no_events_and_no_stream_since_the_menu_is_an_accounts_own()
    {
        using var anonymous = _factory.CreateClient();
        Assert.That((await anonymous.GetAsync("/api/best/public/events/stream")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That((await anonymous.GetAsync("/api/best/public/events")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That(Api.Middleware.RequestLoggingMiddleware.IsEventStream(new Microsoft.AspNetCore.Http.PathString("/api/best/public/events/stream")), Is.False);
        Assert.That(LiveTelemetry.MenuDescribed, Does.Contain("own_models").And.Not.Contain("public"));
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
        Assert.That(BestEvents.Passes(change, BestEvents.Types.ToHashSet(StringComparer.Ordinal), null), Is.True, "Windlet.Ui#136");
        Assert.That(BestEvents.Described, Does.Contain("AccountChanged (the account itself changed").And.Contain("get-settings and get-registry for TenantSettingSet").And.Contain("AccountClosed or TenantForgotten end the account").And.Contain("get-model-keys for ModelProviderKeySet"));
        Assert.That(BestEvents.Types.Distinct().Count(), Is.EqualTo(BestEvents.Types.Length));
        Assert.That(BestEvents.AdminTypes, Does.Not.Contain(BestEvents.AccountChanged), "the admin feed is never told it, so its lane does not offer it");
        Assert.That(BestEvents.Types, Does.Contain(BestEvents.NodeChanged), "a type filter may name a node's change too");
        Assert.That(BestEvents.AdminTypes, Does.Not.Contain(BestEvents.NodeChanged), "the admin feed has NodeRegistered and NodeStatusChanged instead");
        Assert.That(BestEvents.Described, Does.Contain("NodeChanged (one of its nodes changed but its state").And.Contain("get-node with that node reads it again"));
        Assert.That((BestEvents.Types.Contains(BestEvents.WorkspaceChanged), BestEvents.AdminTypes.Contains(BestEvents.WorkspaceChanged)), Is.EqualTo((true, false)), "a workspace's people are told on the accounts' streams alone");
        foreach (var told in new[] { BestEvents.OrderChanged, BestEvents.RegistrationChanged, BestEvents.StorageChanged, BestEvents.MemoryChanged })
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
