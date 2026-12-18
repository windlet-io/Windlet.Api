using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Windlet.Services;

namespace Windlet.Tests;

/// <summary>
/// The authenticated space: the account's commands sent to the components and its queries answered from the index, an order
/// advancing through its phases as the market and a node tell them, and the event stream telling them with ids a reader resumes from.
/// </summary>
[TestFixture]
public class AccountSurfaceTests
{
    private WindletServerFactory _factory = null!;
    private string _account = null!;
    private HttpClient _agent = null!;
    private Testbed.OwnCard _card = null!;

    [SetUp]
    public async Task SetUp()
    {
        _factory = new WindletServerFactory();
        _account = Guid.NewGuid().ToString();
        _agent = _factory.WithKey(await Testbed.KeyFor(_factory, _account));
        _card = await Testbed.OwnCardFor(_factory, _account, "lab-s");
    }

    [TearDown]
    public void TearDown()
    {
        _agent.Dispose();
        _factory.Dispose();
    }

    private string Surface => $"/api/best/tenants/{_account}";

    private async Task<string> Order(int? deadline = null, string image = "ghcr.io/example/train:1")
    {
        var id = Guid.NewGuid().ToString();
        var sent = await _agent.PostAsync($"{Surface}/commands",
            Testbed.Envelope("run-job", "RunJob", new { CorrelationId = id, TenantId = _account, Model = _card.Model, Image = image, Args = new[] { "--epochs", "1" }, DeadlineSeconds = deadline }));
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), await sent.Content.ReadAsStringAsync());
        Assert.That((await Testbed.Json(sent)).GetProperty("correlationId").GetString(), Is.EqualTo(id));
        return id;
    }

    private async Task<JsonElement> OrderView(string id) =>
        (await Testbed.Json(await _agent.GetAsync($"{Surface}/queries/get-orders"))).GetProperty("orders").EnumerateArray().Single(o => o.GetProperty("order").GetString() == id);

    [Test]
    public async Task The_six_reads_answer_an_empty_account_in_the_shapes_the_page_reads()
    {
        foreach (var query in new[] { "get-account", "get-orders", "get-workloads", "get-usage", "get-nodes", "get-menu" })
        {
            var response = await _agent.GetAsync($"{Surface}/queries/{query}");
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"{query}: {await response.Content.ReadAsStringAsync()}");
        }
        var catalogue = (await Testbed.Json(await _agent.GetAsync($"{Surface}/queries"))).GetProperty("queries").EnumerateArray().Select(q => q.GetProperty("schema").GetString()).ToList();
        Assert.That(catalogue, Is.SupersetOf(new[] { "get-account", "get-orders", "get-workloads", "get-usage", "get-nodes", "get-node", "get-menu", "get-registration" }));

        var orders = await Testbed.Json(await _agent.GetAsync($"{Surface}/queries/get-orders"));
        Assert.That(orders.GetProperty("orders").GetArrayLength(), Is.EqualTo(0));
        var usage = await Testbed.Json(await _agent.GetAsync($"{Surface}/queries/get-usage"));
        Assert.That(usage.GetProperty("cap").GetProperty("amount").GetDouble(), Is.EqualTo(50));
        Assert.That(usage.GetProperty("cap").GetProperty("currency").GetString(), Is.EqualTo("EUR"));
        Assert.That(usage.GetProperty("totals").EnumerateArray().Single().GetProperty("cost").GetDouble(), Is.EqualTo(0));
        Assert.That(usage.GetProperty("to").GetString(), Is.Not.Null);
        var missing = await _agent.GetAsync($"{Surface}/queries/get-node?node=nowhere");
        Assert.That(missing.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        var noParam = await _agent.GetAsync($"{Surface}/queries/get-node");
        Assert.That(noParam.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
    }

    [Test]
    public async Task A_reading_tells_the_inputs_being_fetched_of_an_order_placed_on_its_node_and_leaves_out_any_other()
    {
        var placed = await Order();
        var elsewhere = Guid.NewGuid().ToString();
        var (key, node, _) = _card;
        using var peer = _factory.WithKey(key);
        _factory.Market.Place(placed, _account, node);
        var sent = await peer.PostAsync($"/api/best/tenants/{_account}/commands", Testbed.Envelope("report-readings", "ReportReadings", new
        {
            TenantId = _account, Node = node, Devices = Array.Empty<object>(),
            Fetching = new[]
            {
                (object)new { Order = placed, Objects = 7, ObjectsFetched = 2, Bytes = 1024L, TotalBytes = 4096L },
                new Dictionary<string, object?> { ["Order"] = elsewhere, ["Objects"] = 1, ["ObjectsFetched"] = 0, ["Bytes"] = 0L, ["TotalBytes"] = null }
            }
        }));
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), await sent.Content.ReadAsStringAsync());

        var message = Windlet.Bus.RabbitMq.RabbitMqReadingsBus.Message(_factory.Market.Published.Last());
        var delivered = Windlet.Bus.RabbitMq.RabbitMqReadingsFeed.Read(new RabbitMQ.Client.Events.BasicDeliverEventArgs("c", 1, false, "", "windlet-readings", message.Properties, message.Body));
        var told = delivered!.Fetching!.Single()!.AsObject();
        Assert.That(told["attempt"]!.GetValue<int>(), Is.EqualTo(1));
        Assert.That((told["account"]!.GetValue<string>(), told["order"]!.GetValue<string>(), told["objects_fetched"]!.GetValue<long>(), told["total_bytes"]!.GetValue<long>()),
            Is.EqualTo((_account, placed, 2L, 4096L)), "read back off the exchange as the stream tells it");

        var unsized = await peer.PostAsync($"/api/best/tenants/{_account}/commands", Testbed.Envelope("report-readings", "ReportReadings", new
        {
            TenantId = _account, Node = node, Devices = Array.Empty<object>(),
            Fetching = new[] { new Dictionary<string, object?> { ["Order"] = placed, ["Objects"] = 2, ["ObjectsFetched"] = 1, ["Bytes"] = 2048L, ["TotalBytes"] = null } }
        }));
        Assert.That(unsized.StatusCode, Is.EqualTo(HttpStatusCode.Created), await unsized.Content.ReadAsStringAsync());
        var unsizedMessage = Windlet.Bus.RabbitMq.RabbitMqReadingsBus.Message(_factory.Market.Published.Last());
        var unsizedTold = Windlet.Bus.RabbitMq.RabbitMqReadingsFeed.Read(new RabbitMQ.Client.Events.BasicDeliverEventArgs("c", 2, false, "", "windlet-readings", unsizedMessage.Properties, unsizedMessage.Body))!.Fetching!.Single()!.AsObject();
        Assert.That((unsizedTold["bytes"]!.GetValue<long>(), unsizedTold.ContainsKey("total_bytes"), unsizedTold["total_bytes"]), Is.EqualTo((2048L, true, (JsonNode?)null)),
            "an input in the account's own store has no size the platform knows: its total is null, never 0 (Windlet.Ui#288)");
    }

    [Test]
    public async Task A_reading_tells_the_image_being_pulled_of_an_order_placed_on_its_node_and_leaves_out_any_other()
    {
        var placed = await Order();
        var (key, node, _) = _card;
        using var peer = _factory.WithKey(key);
        _factory.Market.Place(placed, _account, node);
        var sent = await peer.PostAsync($"/api/best/tenants/{_account}/commands", Testbed.Envelope("report-readings", "ReportReadings", new
        {
            TenantId = _account, Node = node, Devices = Array.Empty<object>(),
            Pulling = new[]
            {
                new { Order = placed, Bytes = 2_100_000_000L, TotalBytes = 9_000_000_000L, TotalFinal = true, Phase = "downloading", ProgressPct = 11, BytesPerSecond = 2_000_000L },
                new { Order = Guid.NewGuid().ToString(), Bytes = 1L, TotalBytes = 2L, TotalFinal = true, Phase = "downloading", ProgressPct = 25, BytesPerSecond = 1L }
            }
        }));
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), await sent.Content.ReadAsStringAsync());

        var message = Windlet.Bus.RabbitMq.RabbitMqReadingsBus.Message(_factory.Market.Published.Last());
        var delivered = Windlet.Bus.RabbitMq.RabbitMqReadingsFeed.Read(new RabbitMQ.Client.Events.BasicDeliverEventArgs("c", 1, false, "", "windlet-readings", message.Properties, message.Body));
        var live = new LiveTelemetry();
        using var mine = live.Listen(admin: false, account: _account);
        using var other = live.Listen(admin: false, account: "another");
        while (mine.Envelopes.TryRead(out _)) { }
        while (other.Envelopes.TryRead(out _)) { }
        live.TellPulling(delivered!, DateTime.UtcNow);

        Assert.That(mine.Envelopes.TryRead(out var told), Is.True, "the order placed on this node, read back off the exchange");
        var data = told!["data"]!.AsObject();
        Assert.Multiple(() =>
        {
            Assert.That(told["type"]!.GetValue<string>(), Is.EqualTo(LiveTelemetry.PullProgressType));
            Assert.That(told["id"], Is.Null, "telemetry, no id");
            Assert.That((data["order"]!.GetValue<string>(), data["bytes"]!.GetValue<long>(), data["total_bytes"]!.GetValue<long>(), data["bytes_per_second"]!.GetValue<long>(), data["seconds_left"]!.GetValue<long>()),
                Is.EqualTo((placed, 2_100_000_000L, 9_000_000_000L, 2_000_000L, 3450L)), "2.1 GB of 9 GB at 2 MB/s: 3450 s left");
            Assert.That((data["phase"]!.GetValue<string>(), data["total_final"]!.GetValue<bool>(), data["progress_pct"]!.GetValue<long>()), Is.EqualTo(("downloading", true, 11L)));
            Assert.That(data.ContainsKey("account"), Is.False);
            Assert.That(mine.Envelopes.TryRead(out _), Is.False, "the order on another node is left out");
            Assert.That(other.Envelopes.TryRead(out _), Is.False, "another account hears nothing of it");
            Assert.That(BestEvents.Types, Does.Contain(LiveTelemetry.PullProgressType));
            Assert.That(BestEvents.Described, Does.Contain(LiveTelemetry.PullProgressDescribed));
            Assert.That(LiveTelemetry.SecondsLeft(10, 100, 0), Is.Null, "no rate yet, no guess");
            Assert.That(LiveTelemetry.SecondsLeft(100, 100, 5), Is.Null, "downloaded, the node unpacks it: no time left to say");
        });

        live.TellPulling(delivered, DateTime.UtcNow);
        Assert.That(mine.Envelopes.TryRead(out _), Is.False, "at most once a second an order");
        live.TellPulling(delivered, DateTime.UtcNow.AddSeconds(2));
        Assert.That(mine.Envelopes.TryRead(out _), Is.True, "told again a second on");
    }

    [Test]
    public async Task A_pull_whose_total_still_grows_or_that_unpacks_says_so_and_no_time_left()
    {
        var placed = await Order();
        var (key, node, _) = _card;
        using var peer = _factory.WithKey(key);
        _factory.Market.Place(placed, _account, node);
        async Task<JsonObject> Told(object pulling)
        {
            var sent = await peer.PostAsync($"/api/best/tenants/{_account}/commands", Testbed.Envelope("report-readings", "ReportReadings",
                new { TenantId = _account, Node = node, Devices = Array.Empty<object>(), Pulling = new[] { pulling } }));
            Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), await sent.Content.ReadAsStringAsync());
            var live = new LiveTelemetry();
            using var mine = live.Listen(admin: false, account: _account);
            live.TellPulling(_factory.Market.Published.Last(), DateTime.UtcNow);
            Assert.That(mine.Envelopes.TryRead(out var told), Is.True);
            return told!["data"]!.AsObject();
        }

        var growing = await Told(new { Order = placed, Bytes = 37_000_000L, TotalBytes = 37_000_000L, TotalFinal = false, Phase = "downloading", ProgressPct = 50, BytesPerSecond = 9_000_000L });
        Assert.That((growing["total_final"]!.GetValue<bool>(), growing["seconds_left"]), Is.EqualTo((false, (JsonNode?)null)), "the first layer's size alone is no total");
        var unpacking = await Told(new Dictionary<string, object?> { ["Order"] = placed, ["Bytes"] = 9_000_000_000L, ["TotalBytes"] = 9_000_000_000L, ["TotalFinal"] = true, ["Phase"] = "unpacking", ["ProgressPct"] = 70, ["BytesPerSecond"] = null });
        Assert.That((unpacking["phase"]!.GetValue<string>(), unpacking["bytes_per_second"], unpacking["seconds_left"], unpacking["progress_pct"]!.GetValue<long>()),
            Is.EqualTo(("unpacking", (JsonNode?)null, (JsonNode?)null, 70L)), "nothing downloads while it unpacks, and its share still rises");
        var unsaid = await Told(new { Order = placed, Bytes = 1L, TotalBytes = 2L, BytesPerSecond = 1L });
        Assert.That((unsaid["total_final"]!.GetValue<bool>(), unsaid["phase"]), Is.EqualTo((false, (JsonNode?)null)), "a build that does not say promises nothing");
    }

    [Test]
    public async Task An_order_its_node_sets_up_is_told_by_its_step_until_its_job_starts()
    {
        var placed = await Order();
        var (key, node, _) = _card;
        using var peer = _factory.WithKey(key);
        _factory.Market.Place(placed, _account, node);
        var sent = await peer.PostAsync($"/api/best/tenants/{_account}/commands", Testbed.Envelope("report-readings", "ReportReadings",
            new { TenantId = _account, Node = node, Devices = Array.Empty<object>(), Starting = new[] { new { Order = placed, Step = "container", Seconds = 40 }, new { Order = "not-placed-here", Step = "disk", Seconds = 1 } } }));
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), await sent.Content.ReadAsStringAsync());
        var message = Windlet.Bus.RabbitMq.RabbitMqReadingsBus.Message(_factory.Market.Published.Last());
        var delivery = new RabbitMQ.Client.Events.BasicDeliverEventArgs("c", 1, false, "", "windlet-readings", message.Properties, message.Body);
        var live = new LiveTelemetry();
        using var mine = live.Listen(admin: false, account: _account);
        live.TellStarting(Windlet.Bus.RabbitMq.RabbitMqReadingsFeed.Read(delivery)!, DateTime.UtcNow);
        Assert.That(mine.Envelopes.TryRead(out var told), Is.True);
        Assert.That((told!["correlationid"]!.GetValue<string>(), told["data"]!["step"]!.GetValue<string>(), told["data"]!["seconds"]!.GetValue<long>()), Is.EqualTo((placed, "container", 40L)));
        Assert.That(mine.Envelopes.TryRead(out _), Is.False, "an order not placed on the node is left out");
    }

    /// <summary>The order placed on the account's own node, which runs it to its end and tells each step as windlet-node would.</summary>
    private async Task RunOnOwnNode(string id, TimeSpan? running = null, int exitCode = 0)
    {
        var (key, node, _) = _card;
        using var peer = _factory.WithKey(key);
        _factory.Market.Place(id, _account, node);
        async Task Tell(string type, object data)
        {
            var told = await peer.PostAsync($"{Surface}/commands", Testbed.Envelope("report-facts", "ReportFacts", new
            {
                TenantId = _account, Node = node,
                Facts = new[] { new { specversion = "1.0", id = Guid.NewGuid().ToString(), source = $"windlet-node/{node}", type, time = DateTime.UtcNow.ToString("O"), correlationid = id, data } }
            }));
            Assert.That(told.StatusCode, Is.EqualTo(HttpStatusCode.Created), await told.Content.ReadAsStringAsync());
        }
        await Tell("ImagePulling", new { job = id, peer = node, progress_pct = 0 });
        await Tell("ImagePulled", new { job = id, peer = node });
        await Tell("JobStarted", new { job = id, order = id, peer = node, device = "gpu-0" });
        await Task.Delay(running ?? TimeSpan.FromMilliseconds(400));
        await Tell("JobFinished", new { job = id, order = id, peer = node, exit_code = exitCode });
    }

    [Test]
    public async Task One_order_is_read_by_its_id_as_get_orders_shows_it_and_another_accounts_or_none_is_refused_naming_order()
    {
        var mine = await Order();
        var oldest = await Order();
        for (var i = 0; i < 3; i++) await Order();

        var read = await _agent.GetAsync($"{Surface}/queries/get-order?order={oldest}");
        Assert.That(read.StatusCode, Is.EqualTo(HttpStatusCode.OK), await read.Content.ReadAsStringAsync());
        var order = (await Testbed.Json(read)).GetProperty("order");
        Assert.That(order.GetRawText(), Is.EqualTo((await OrderView(oldest)).GetRawText()), "the order as get-orders shows it");
        var listed = (await Testbed.Json(await _agent.GetAsync($"{Surface}/queries/get-orders?limit=1"))).GetProperty("orders");
        Assert.That(listed.EnumerateArray().Select(o => o.GetProperty("order").GetString()), Does.Not.Contain(oldest), "beyond the list's limit, still read by its id");

        var otherAccount = Guid.NewGuid().ToString();
        using var other = _factory.WithKey(await Testbed.KeyFor(_factory, otherAccount));
        var theirs = await other.GetAsync($"/api/best/tenants/{otherAccount}/queries/get-order?order={mine}");
        Assert.That(theirs.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That(await theirs.Content.ReadAsStringAsync(), Does.Contain("order").And.Contain("get-orders"));
        var none = await _agent.GetAsync($"{Surface}/queries/get-order?order={Guid.NewGuid()}");
        Assert.That(none.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        var unsaid = await _agent.GetAsync($"{Surface}/queries/get-order");
        Assert.That(unsaid.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await unsaid.Content.ReadAsStringAsync(), Does.Contain("order"));

        var catalogue = (await Testbed.Json(await _agent.GetAsync($"{Surface}/queries"))).GetProperty("queries").EnumerateArray().Select(q => q.GetProperty("schema").GetString()).ToList();
        Assert.That(catalogue, Does.Contain("get-order"));
    }

    [Test]
    public async Task A_job_that_exits_non_zero_is_told_apart_by_both_reads_without_the_stream()
    {
        var failed = await Order();
        await RunOnOwnNode(failed, exitCode: 3);
        var succeeded = await Order();
        await RunOnOwnNode(succeeded);
        var queued = await Order();

        var orders = (await Testbed.Json(await _agent.GetAsync($"{Surface}/queries/get-orders"))).GetProperty("orders").EnumerateArray().ToList();
        JsonElement Read(string id) => orders.Single(o => o.GetProperty("order").GetString() == id);
        Assert.That((Read(failed).GetProperty("outcome").GetString(), Read(failed).GetProperty("exit_code").GetInt32()), Is.EqualTo(("finished", 3)));
        Assert.That(Read(succeeded).GetProperty("exit_code").GetInt32(), Is.Zero);
        Assert.That(Read(queued).GetProperty("exit_code").ValueKind, Is.EqualTo(JsonValueKind.Null), "it has not finished");

        var stats = await Testbed.Json(await _agent.GetAsync($"{Surface}/queries/get-job-stats?order={failed}"));
        Assert.That(stats.GetProperty("order").GetProperty("exit_code").GetInt32(), Is.EqualTo(3));
    }

    [Test]
    public async Task An_order_names_the_own_machine_and_card_it_was_placed_on_and_never_another_accounts()
    {
        var ran = await Order();
        await RunOnOwnNode(ran);
        var queued = await Order();
        var elsewhere = await Order();
        _factory.Market.Order(elsewhere)!.Node = "theirs";
        _factory.Market.Order(elsewhere)!.NodeTenantId = Guid.NewGuid().ToString();
        _factory.Market.Order(elsewhere)!.Device = "gpu-9";

        var orders = (await Testbed.Json(await _agent.GetAsync($"{Surface}/queries/get-orders"))).GetProperty("orders").EnumerateArray().ToList();
        (string?, string?) Where(string id) => orders.Single(o => o.GetProperty("order").GetString() == id) is var o ? (o.GetProperty("node").GetString(), o.GetProperty("device").GetString()) : default;
        Assert.That(Where(ran), Is.EqualTo((_card.Node, "gpu-0")), "the machine and card it ran on, Windlet.Ui#233");
        Assert.That(Where(queued), Is.EqualTo(((string?)null, (string?)null)), "placed on none yet");
        Assert.That(Where(elsewhere), Is.EqualTo(((string?)null, (string?)null)), "another account's node stays opaque");
        var one = (await Testbed.Json(await _agent.GetAsync($"{Surface}/queries/get-order?order={ran}"))).GetProperty("order");
        Assert.That(one.GetProperty("node").GetString(), Is.EqualTo(_card.Node));
    }

    [Test]
    public async Task A_job_its_node_ended_after_its_start_reads_as_run_not_billed_and_says_why_in_words()
    {
        var id = await Order();
        await RunOnOwnNode(id);
        var order = _factory.Market.Order(id)!;
        order.MeteredSeconds = 50;
        order.BilledSeconds = 0;
        order.BilledMillionths = 0;
        order.MeteredCause = "node";

        var stats = await Testbed.Json(await _agent.GetAsync($"{Surface}/queries/get-job-stats?order={id}"));
        Assert.That((stats.GetProperty("run_seconds").GetDouble(), stats.GetProperty("billed_seconds").GetDouble(), stats.GetProperty("cost").GetDouble()), Is.EqualTo((50d, 0d, 0d)),
            "it ran 50 s, and none of them is billed");
        var read = (await Testbed.Json(await _agent.GetAsync($"{Surface}/queries/get-orders"))).GetProperty("orders").EnumerateArray().Single(o => o.GetProperty("order").GetString() == id);
        Assert.That(read.GetProperty("reason").GetString(), Does.Contain("not the order").And.Contain("nothing was billed"));
        var billed = read.GetProperty("billed");
        Assert.That((billed.GetProperty("seconds").GetInt64(), billed.GetProperty("cost").GetDouble(), billed.GetProperty("cause").GetString()), Is.EqualTo((0L, 0d, "node")),
            "get-orders says what the order was billed, so a page needs no sum of its own");
        var workload = (await Testbed.Json(await _agent.GetAsync($"{Surface}/queries/get-node?node=lab-s"))).GetProperty("workloads").EnumerateArray().Single(w => w.GetProperty("order").GetString() == id);
        Assert.That(workload.GetProperty("reason").GetString(), Does.Contain("nothing was billed"), "the host reads the same words on its node's workload");
    }

    [Test]
    public async Task An_order_not_yet_metered_says_nothing_of_what_it_was_billed()
    {
        var id = await Order();
        var read = (await Testbed.Json(await _agent.GetAsync($"{Surface}/queries/get-orders"))).GetProperty("orders").EnumerateArray().Single(o => o.GetProperty("order").GetString() == id);
        Assert.That(read.GetProperty("billed").ValueKind, Is.EqualTo(JsonValueKind.Null));
    }

    [Test]
    public async Task An_order_by_a_model_is_queued_placed_pulled_started_and_finished_on_the_stream_and_the_reads_follow()
    {
        var streaming = Testbed.ReadStreamAsync(_agent, $"{Surface}/events/stream", events => events.Any(e => e.Type() is "JobFinished"), TimeSpan.FromSeconds(10));
        await Task.Delay(150);
        var id = await Order();
        var run = _factory.Market.SentOf("run-job").Single();
        Assert.That(run["PricePerSecond"]!.GetValue<double>(), Is.Zero, "the account's own card has no price, written at the edge");
        Assert.That(run["MemoryBytes"]!.GetValue<long>(), Is.EqualTo(80L * 1024 * 1024 * 1024), "and the card's floors");
        Assert.That(run["HostMemoryBytes"]!.GetValue<long>(), Is.EqualTo(4L * 1024 * 1024 * 1024), "market.own_job_memory_bytes");

        var live = await Testbed.Json(await _agent.GetAsync($"{Surface}/queries/get-workloads"));
        Assert.That(live.GetProperty("workloads").EnumerateArray().Select(w => w.GetProperty("order").GetString()), Does.Contain(id));

        await RunOnOwnNode(id);
        var events = await streaming;
        var types = events.Where(e => e.Data.GetProperty("correlationid").GetString() == id).Select(e => e.Type()).ToList();
        Assert.That(types, Is.EqualTo(new[] { "JobQueued", "JobPlaced", "ImagePulling", "ImagePulled", "JobStarted", "JobFinished" }), string.Join(",", types));
        Assert.That(events.All(e => e.Id is { Length: > 0 }), Is.True, "every event carries its place in the stream");
        Assert.That(events.Select(e => long.Parse(e.Id!)), Is.Ordered.Ascending);
        var queued = events.First(e => e.Type() == "JobQueued").Data;
        Assert.That(queued.GetProperty("data").GetProperty("receipt").GetProperty("price_per_second").GetDouble(), Is.Zero);
        Assert.That(queued.GetProperty("source").GetString(), Is.EqualTo("io.windlet.platform"));
        var placed = events.First(e => e.Type() == "JobPlaced").Data.GetProperty("data");
        Assert.That(placed.GetProperty("peer").GetString(), Is.EqualTo("lab-s"));
        Assert.That(placed.GetProperty("image").GetString(), Is.EqualTo("ghcr.io/example/train:1"));

        var order = await OrderView(id);
        Assert.That(order.GetProperty("phase").GetString(), Is.EqualTo("ended"));
        Assert.That(order.GetProperty("outcome").GetString(), Is.EqualTo("finished"));
        Assert.That(order.GetProperty("started_at").GetString(), Is.Not.Null);
        Assert.That(order.GetProperty("receipt").GetProperty("asked").GetString(), Is.EqualTo(Windlet.Services.Platform.Placement.OwnOffer));
        Assert.That((order.GetProperty("node").GetString(), order.GetProperty("device").GetString()), Is.EqualTo(("lab-s", "gpu-0")), "the account's own machine and card it ran on, Windlet.Ui#233");

        var after = await Testbed.Json(await _agent.GetAsync($"{Surface}/queries/get-workloads"));
        Assert.That(after.GetProperty("workloads").GetArrayLength(), Is.EqualTo(0));

        var usage = await Testbed.Json(await _agent.GetAsync($"{Surface}/queries/get-usage"));
        var job = usage.GetProperty("jobs").EnumerateArray().Single(j => j.GetProperty("order").GetString() == id);
        Assert.That(job.GetProperty("seconds").GetDouble(), Is.GreaterThan(0.3));
        Assert.That(job.GetProperty("cost").GetDouble(), Is.Zero, "it ran on its own account's node: no price (Windlet.Ui#173)");
        Assert.That(job.GetProperty("factor").GetDouble(), Is.EqualTo(1));
        Assert.That(job.GetProperty("intervals").GetArrayLength(), Is.EqualTo(1));
        Assert.That(usage.GetProperty("cap").GetProperty("spent").GetDouble(), Is.Zero);

        var history = await Testbed.Json(await _agent.GetAsync($"{Surface}/events?correlationId={id}&limit=3"));
        Assert.That(history.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("type").GetString()), Is.EqualTo(new[] { "JobFinished", "JobStarted", "ImagePulled" }), "newest first");
    }

    [Test]
    public async Task An_order_not_placed_yet_is_stopped_at_once_and_one_that_ended_has_nothing_left_to_stop()
    {
        var id = await Order();
        var stopped = await _agent.PostAsync($"{Surface}/commands", Testbed.Envelope("stop-job", "StopJob", new { CorrelationId = id, TenantId = _account }));
        Assert.That(stopped.StatusCode, Is.EqualTo(HttpStatusCode.Created), await stopped.Content.ReadAsStringAsync());
        var order = await OrderView(id);
        Assert.That(order.GetProperty("outcome").GetString(), Is.EqualTo("stopped"));
        Assert.That(order.GetProperty("reason").GetString(), Is.EqualTo("stopped by its client"));
        var again = await _agent.PostAsync($"{Surface}/commands", Testbed.Envelope("stop-job", "StopJob", new { CorrelationId = id, TenantId = _account }));
        Assert.That(again.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "nothing left to stop");
        Assert.That(_factory.Market.SentOf("stop-job"), Has.Count.EqualTo(1), "the refusal is the edge's, in words; nothing more reaches the market");
    }

    [Test]
    public async Task The_stream_resumes_from_the_last_event_id_and_filters_by_correlation()
    {
        var first = await Order();
        await RunOnOwnNode(first, TimeSpan.Zero);
        var all = _factory.Events.All(_account);
        Assert.That(all, Has.Count.GreaterThanOrEqualTo(6));
        var middle = all[2].Id;

        var resumed = await Testbed.ReadStreamAsync(_agent, $"{Surface}/events/stream", events => events.Count >= all.Count - 3, TimeSpan.FromSeconds(3), lastEventId: middle.ToString());
        Assert.That(resumed.Select(e => long.Parse(e.Id!)), Is.EqualTo(all.Skip(3).Select(e => e.Id)), "everything after the id, nothing before");

        var second = await Order();
        var filtered = await Testbed.ReadStreamAsync(_agent, $"{Surface}/events/stream?correlationId={second}", events => events.Any(e => e.Type() == "JobQueued"), TimeSpan.FromSeconds(3), lastEventId: "0");
        Assert.That(filtered.Select(e => e.Data.GetProperty("correlationid").GetString()).Distinct().Single(), Is.EqualTo(second));

        var wrongType = await _agent.GetAsync($"{Surface}/events/stream?type=Nope");
        Assert.That(wrongType.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        var badId = new HttpRequestMessage(HttpMethod.Get, $"{Surface}/events/stream");
        badId.Headers.Add("Last-Event-ID", "abc");
        Assert.That((await _agent.SendAsync(badId)).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
    }

    [Test]
    public async Task The_reads_and_the_orders_answer_503_when_the_index_or_the_stream_cannot()
    {
        _factory.Market.Readable = false;
        foreach (var query in new[] { "get-orders", "get-workloads", "get-usage", "get-nodes", $"get-order?order={Guid.NewGuid()}" })
            Assert.That((await _agent.GetAsync($"{Surface}/queries/{query}")).StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable), query);
        var unread = await _agent.PostAsync($"{Surface}/commands",
            Testbed.Envelope("run-job", "RunJob", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = _account, Model = _card.Model, Image = "x" }));
        Assert.That(unread.StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable), "an order is never taken blind");
        Assert.That(_factory.Market.SentOf("run-job"), Is.Empty);
        _factory.Market.Readable = true;

        var live = await Order();
        _factory.Market.Applies = false;
        var unconfirmed = await _agent.PostAsync($"{Surface}/commands",
            Testbed.Envelope("run-job", "RunJob", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = _account, Model = _card.Model, Image = "x" }));
        Assert.That(unconfirmed.StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable), "sent, but not seen in the index within the bound");
        Assert.That((await Testbed.Json(unconfirmed)).GetProperty("error").GetProperty("message").GetString(), Does.Contain("same CorrelationId").And.Contain("get-order").And.Not.Contain("get-orders"), "the caller holds the id: it reads that one order");
        var unstopped = await _agent.PostAsync($"{Surface}/commands", Testbed.Envelope("stop-job", "StopJob", new { CorrelationId = live, TenantId = _account }));
        Assert.That(unstopped.StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable));
        Assert.That((await Testbed.Json(unstopped)).GetProperty("error").GetProperty("message").GetString(), Does.Contain("get-order").And.Not.Contain("get-orders"));
        _factory.Market.Applies = true;

        _factory.Events.IsOn = false;
        Assert.That((await _agent.GetAsync($"{Surface}/events")).StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable));
    }

    [Test]
    public async Task Refusals_say_what_to_do_in_the_BEST_error_shape()
    {
        var unknownModel = await _agent.PostAsync($"{Surface}/commands",
            Testbed.Envelope("run-job", "RunJob", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = _account, Model = "NVIDIA H100 80GB HBM3", Image = "x" }));
        Assert.That(unknownModel.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        var error = (await Testbed.Json(unknownModel)).GetProperty("error");
        Assert.That(error.GetProperty("code").GetString(), Is.EqualTo("INVALID_PAYLOAD"));
        Assert.That(error.GetProperty("message").GetString(), Does.StartWith("Model:").And.Contain(_card.Model), "names the account's own cards");

        var invalid = await _agent.PostAsync($"{Surface}/commands",
            Testbed.Envelope("run-job", "RunJob", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = _account, Model = _card.Model }));
        Assert.That(invalid.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "Image is required by the schema");
        Assert.That((await Testbed.Json(invalid)).GetProperty("error").GetProperty("message").GetString(), Does.Contain("Image"));

        var notMine = await _agent.PostAsync($"{Surface}/commands", Testbed.Envelope("stop-job", "StopJob", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = _account }));
        Assert.That(notMine.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));

        using var nobody = _factory.CreateClient();
        Assert.That((await nobody.GetAsync($"{Surface}/queries/get-orders")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That((await nobody.GetAsync($"{Surface}/events/stream")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }
}
