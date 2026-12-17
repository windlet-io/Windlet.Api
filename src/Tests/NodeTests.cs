using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Windlet.Bus.RabbitMq;
using Windlet.Contracts.Model.Platform;
using Windlet.Services.Platform;

namespace Windlet.Tests;

/// <summary>
/// The node scope: a person registers a node and is answered its key once; the node signs in with it on the account's surface,
/// sends its readings and its facts up through the one entry point, reads its orders off the same stream filtered to itself,
/// and is lost when silent. Its key opens the node's commands and nothing else.
/// </summary>
[TestFixture]
public class NodeTests
{
    private WindletServerFactory _factory = null!;
    private string _account = null!;
    private HttpClient _agent = null!;
    private HttpClient _node = null!;
    private string _nodeName = null!;
    private const string Card = "NVIDIA GeForce RTX 5090";
    private const long GiB = 1024L * 1024 * 1024;

    private static readonly object Rtx = new
    {
        id = "gpu-0", vendor = "nvidia", name = Card,
        memory = new { total_bytes = 32L * 1024 * 1024 * 1024, free_bytes = 32L * 1024 * 1024 * 1024 },
        compute = new[] { new { api = "cuda", version = "13.0" } },
        temperature_c = 36, power_w = 24, utilisation_pct = 0, slicing = "none", isolation = "user-namespace",
        availability = new { state = "free" }
    };

    [SetUp]
    public async Task SetUp()
    {
        _factory = new WindletServerFactory();
        _account = Guid.NewGuid().ToString();
        _agent = _factory.WithKey(await Testbed.KeyFor(_factory, _account));
        var (key, node, answer) = await Testbed.NodeKeyFor(_factory, _account, "lab-a");
        _nodeName = node;
        _node = _factory.WithKey(key);
        Assert.That(answer.GetProperty("token_type").GetString(), Is.EqualTo("apikey"));
        Assert.That(answer.GetProperty("events").GetString(), Does.EndWith($"/api/best/tenants/{_account}/events/stream"));
    }

    [TearDown]
    public void TearDown()
    {
        _agent.Dispose();
        _node.Dispose();
        _factory.Dispose();
    }

    private string Surface => $"/api/best/tenants/{_account}";

    private Task<HttpResponseMessage> Readings() => _node.PostAsync($"{Surface}/commands",
        Testbed.Envelope("report-readings", "ReportReadings", new { TenantId = _account, Node = _nodeName, Driver = "580.95", Build = Build, Devices = new[] { Rtx }, HostMemoryBytes = 31586676736L }));

    private const string Build = "9a2921af55229be51762db476cc1422b2b3bffb5";

    private Task<HttpResponseMessage> Facts(params object[] facts) => _node.PostAsync($"{Surface}/commands",
        Testbed.Envelope("report-facts", "ReportFacts", new { TenantId = _account, Node = _nodeName, Facts = facts }));

    private static object Fact(string type, string order, object data) => new
    {
        specversion = "1.0", id = Guid.NewGuid().ToString(), source = "windlet-node/lab-a", type, time = DateTime.UtcNow.ToString("O"), datacontenttype = "application/json",
        correlationid = order, data
    };

    [Test]
    public async Task A_node_key_opens_the_nodes_commands_and_nothing_of_the_account()
    {
        var catalogue = (await Testbed.Json(await _node.GetAsync($"{Surface}/commands"))).GetProperty("commands").EnumerateArray().Select(c => c.GetProperty("schema").GetString()).ToList();
        Assert.That(catalogue, Is.EquivalentTo(new[] { "report-readings", "report-logs", "report-node-logs", "report-facts", "begin-job-output", "complete-job-output", "fail-job-output", "begin-job-landing", "complete-job-landing" }));

        var order = await _node.PostAsync($"{Surface}/commands",
            Testbed.Envelope("run-job", "RunJob", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = _account, Model = Card, Image = "x" }));
        Assert.That(order.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "a node sends no order: the command does not exist for it");

        var queries = (await Testbed.Json(await _node.GetAsync($"{Surface}/queries"))).GetProperty("queries").EnumerateArray().Select(q => q.GetProperty("schema").GetString()).ToList();
        Assert.That(queries, Does.Not.Contain("get-account").And.Not.Contain("get-usage"), "the account's reads are not the node's");
        Assert.That((await _node.GetAsync($"{Surface}/queries/get-account")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That((await _node.GetAsync($"{Surface}/queries/get-onboarding-info")).StatusCode, Is.EqualTo(HttpStatusCode.OK), "a public read answers everyone");
        Assert.That((await _node.GetAsync($"{Surface}/queries/get-menu")).StatusCode, Is.Not.EqualTo(HttpStatusCode.OK), "the account's menu is not the node's to read");

        var notMe = await _node.PostAsync($"{Surface}/commands",
            Testbed.Envelope("report-readings", "ReportReadings", new { TenantId = _account, Node = "someone-else", Devices = Array.Empty<object>() }));
        Assert.That(notMe.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), "a node speaks for itself alone");

        var readings = await Readings();
        Assert.That(readings.StatusCode, Is.EqualTo(HttpStatusCode.Created), await readings.Content.ReadAsStringAsync());
        Assert.That(_factory.Market.SentOf("report-readings"), Is.Empty, "readings are telemetry: never the market's queue");
        var published = _factory.Market.Published.Single();
        Assert.That((published.TenantId, published.Node, published.NodeId), Is.EqualTo((_account, _nodeName, _factory.Market.Node(_account, _nodeName)!.Id)));
        Assert.That(published.HostMemoryBytes, Is.EqualTo(31586676736L), "the host memory the node's jobs share");
        var message = JsonNode.Parse(RabbitMqReadingsBus.Message(published).Body)!;
        Assert.That(message["hostMemoryBytes"]!.GetValue<long>(), Is.EqualTo(31586676736L), "on the exchange, for the telemetry and market-pm");
        Assert.That((published.Build, message["build"]!.GetValue<string>()), Is.EqualTo((Build, Build)), "the build the node runs, kept by the telemetry");
        foreach (var bad in new[] { "9a2921a", "9A2921AF55229BE51762DB476CC1422B2B3BFFB5", Build + "\n" })
        {
            var notABuild = await _node.PostAsync($"{Surface}/commands",
                Testbed.Envelope("report-readings", "ReportReadings", new { TenantId = _account, Node = _nodeName, Build = bad, Devices = new[] { Rtx } }));
            Assert.That(notABuild.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), $"a build is a full lowercase sha: {bad}");
            Assert.That(await notABuild.Content.ReadAsStringAsync(), Does.Contain("Build"));
        }
        var refused = await _node.PostAsync($"{Surface}/commands",
            Testbed.Envelope("report-readings", "ReportReadings", new { TenantId = _account, Node = _nodeName, Devices = new[] { Rtx }, HostMemoryBytes = -1 }));
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "no node gives less than nothing");
        var past = await _node.PostAsync($"{Surface}/commands",
            Testbed.Envelope("report-readings", "ReportReadings", new { TenantId = _account, Node = _nodeName, Devices = new[] { Rtx }, HostMemoryBytes = 1e30 }));
        Assert.That(past.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "nor more than any host holds, which would read as giving every size");
        Assert.That(await past.Content.ReadAsStringAsync(), Does.Contain("HostMemoryBytes"));
        Assert.That(_factory.Market.Published, Has.Count.EqualTo(1), "neither refused reading is published");
        var nodes = (await Testbed.Json(await _agent.GetAsync($"{Surface}/queries/get-nodes"))).GetProperty("nodes").EnumerateArray().ToList();
        var mine = nodes.Single(n => n.GetProperty("name").GetString() == _nodeName);
        Assert.That(mine.GetProperty("state").GetString(), Is.EqualTo("registered"), "heard, not up until the market's process manager says so");
        Assert.That(mine.GetProperty("driver").GetString(), Is.EqualTo("580.95"));
        Assert.That(mine.GetProperty("devices").EnumerateArray().Single().GetProperty("availability").GetProperty("state").GetString(), Is.EqualTo("free"));
        var account = await Testbed.Json(await _agent.GetAsync($"{Surface}/queries/get-account"));
        var nodeKey = account.GetProperty("keys").EnumerateArray().Single(k => k.GetProperty("kind").GetString() == "node" && k.GetProperty("node").GetString() == _nodeName);
        Assert.That(nodeKey.GetProperty("last_used_at").ValueKind, Is.EqualTo(JsonValueKind.String), "the node's last report is its key's last use");
    }

    [Test]
    public async Task Readings_of_a_node_on_an_earlier_release_that_still_name_a_smallest_size_are_taken_and_the_size_ignored()
    {
        foreach (var smallest in new[] { "large", "huge" })
        {
            var kept = await _node.PostAsync($"{Surface}/commands",
                Testbed.Envelope("report-readings", "ReportReadings", new { TenantId = _account, Node = _nodeName, Devices = new[] { Rtx }, SmallestSize = smallest }));
            Assert.That(kept.StatusCode, Is.EqualTo(HttpStatusCode.Created), $"{smallest}: {await kept.Content.ReadAsStringAsync()}");
            var message = JsonNode.Parse(RabbitMqReadingsBus.Message(_factory.Market.Published.Last()).Body)!.AsObject();
            Assert.That(message.Select(p => p.Key), Has.None.StartsWith("smallest"), $"{smallest}: nothing of it reaches the telemetry or market-pm");
        }
        Assert.That(_factory.Market.Published, Has.Count.EqualTo(2));
    }

    [Test]
    public async Task An_accounts_nodes_say_whether_they_are_open_closed_or_retired()
    {
        async Task<string?> StatusOf(string query) =>
            query == "get-node"
                ? (await Testbed.Json(await _agent.GetAsync($"{Surface}/queries/get-node?node={_nodeName}"))).GetProperty("node").GetProperty("status").GetString()
                : (await Testbed.Json(await _agent.GetAsync($"{Surface}/queries/get-nodes"))).GetProperty("nodes").EnumerateArray().Single(n => n.GetProperty("name").GetString() == _nodeName).GetProperty("status").GetString();

        Assert.That((await StatusOf("get-nodes"), await StatusOf("get-node")), Is.EqualTo(("open", "open")), "a node registered on an account is on the market until it is closed");
        _factory.Market.Node(_account, _nodeName)!.Status = NodeStatuses.Closed;
        Assert.That((await StatusOf("get-nodes"), await StatusOf("get-node")), Is.EqualTo(("closed", "closed")));
        _factory.Market.Node(_account, _nodeName)!.Status = NodeStatuses.Retired;
        Assert.That((await StatusOf("get-nodes"), await StatusOf("get-node")), Is.EqualTo(("retired", "retired")), "retired, whatever its state says of when it was last heard");
    }

    [Test]
    public async Task Registering_a_node_answers_the_nodes_own_id_as_the_correlation_its_events_carry()
    {
        using var person = _factory.WithSession(_account);
        var response = await person.PostAsync($"{Surface}/commands",
            Testbed.Envelope("register-node", "RegisterNode", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = _account, Name = "lab-c" }));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Created), await response.Content.ReadAsStringAsync());
        var created = await Testbed.Json(response);
        Assert.That(created.GetProperty("correlationId").GetString(), Is.EqualTo(FakeMarket.NodeIdOf(_account, "lab-c")));
        Assert.That(created.GetProperty("answer").GetProperty("door_registry").GetString(), Is.EqualTo(WindletServerFactory.RegistryHost), "the node is told the platform's registry, which windlet-node member allows only when named");
        Assert.That(created.GetProperty("id").GetString(), Is.EqualTo(created.GetProperty("correlationId").GetString()), "one identifier, as for every command");

        var noId = await person.PostAsync($"{Surface}/commands",
            Testbed.Envelope("register-node", "RegisterNode", new { TenantId = _account, Name = "lab-d" }));
        Assert.That(noId.StatusCode, Is.EqualTo(HttpStatusCode.Created), "the id is the market's to derive: a client need not mint one");
    }

    [Test]
    public async Task A_name_or_an_image_the_market_would_refuse_is_refused_at_the_edge_in_words()
    {
        Assert.That((await Readings()).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        using var person = _factory.WithSession(_account);
        var name = await person.PostAsync($"{Surface}/commands",
            Testbed.Envelope("register-node", "RegisterNode", new { TenantId = _account, Name = "lab-a\n" }));
        Assert.That(name.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "a trailing newline is not a name");
        Assert.That(await name.Content.ReadAsStringAsync(), Does.Contain("Name"));

        var image = await _agent.PostAsync($"{Surface}/commands",
            Testbed.Envelope("run-job", "RunJob", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = _account, Model = Card, Image = "   " }));
        Assert.That(image.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "blanks name no image");
        Assert.That(await image.Content.ReadAsStringAsync(), Does.Contain("Image"));

        foreach (var blank in new[] { 0xA0, 0x3000, 0x01 }.Select(c => new string((char)c, 2)))
        {
            var unicode = await _agent.PostAsync($"{Surface}/commands",
                Testbed.Envelope("run-job", "RunJob", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = _account, Model = Card, Image = blank }));
            Assert.That(unicode.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), $"what the market strips leaves no image: {(int)blank[0]:x4}");
            Assert.That(await unicode.Content.ReadAsStringAsync(), Does.Contain("Image"));
        }

        var empty = await _agent.PostAsync($"{Surface}/commands",
            Testbed.Envelope("run-job", "RunJob", new { CorrelationId = Guid.Empty.ToString(), TenantId = _account, Model = Card, Image = "x" }));
        Assert.That(empty.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "the empty UUID is no order's id");
        Assert.That(await empty.Content.ReadAsStringAsync(), Does.Contain("CorrelationId"));
        Assert.That(_factory.Market.SentOf("run-job"), Is.Empty, "nothing the market would drop is sent to it");
    }

    [Test]
    public async Task An_image_from_a_registry_on_localhost_or_a_local_address_is_refused_at_the_edge_naming_the_field_and_the_fix()
    {
        Assert.That((await Readings()).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        foreach (var image in new[] { "localhost:5000/x", "registry.localhost/x", "[::1]:5000/x", "127.0.0.1:5000/x", "10.0.0.5/x:1", "169.254.169.254/x", "100.64.0.1/x", "[::ffff:c0a8:101]/x" })
        {
            var sent = await _agent.PostAsync($"{Surface}/commands",
                Testbed.Envelope("run-job", "RunJob", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = _account, Model = Card, Image = image }));
            Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), image);
            var error = (await Testbed.Json(sent)).GetProperty("error");
            Assert.That(error.GetProperty("details").GetProperty("field").GetString(), Is.EqualTo("Image"), image);
            Assert.That(error.GetProperty("message").GetString(), Does.Contain(ImageRegistry.Of(image)).And.Contain("public registry"), image);
        }
        foreach (var image in new[] { "localhost.:5000/x", "127.0.0.1.:5000/x", "ghcr.io./x", "Busybox", "a b", "ghcr.io/x:tag:more" })
        {
            var sent = await _agent.PostAsync($"{Surface}/commands",
                Testbed.Envelope("run-job", "RunJob", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = _account, Model = Card, Image = image }));
            Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), image);
            var error = (await Testbed.Json(sent)).GetProperty("error");
            Assert.That(error.GetProperty("details").GetProperty("field").GetString(), Is.EqualTo("Image"), image);
            Assert.That(error.GetProperty("message").GetString(), Does.Contain("as Docker reads one"), image);
        }
        Assert.That(_factory.Market.SentOf("run-job"), Is.Empty, "no order for a local registry reaches the market");

        foreach (var image in new[] { "localhost-tools/x:1", "registry.example:5000/x", "203.0.113.10:5000/x" })
        {
            var sent = await _agent.PostAsync($"{Surface}/commands",
                Testbed.Envelope("run-job", "RunJob", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = _account, Model = Card, Image = image }));
            Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), $"{image}: {await sent.Content.ReadAsStringAsync()}");
        }
    }

    [Test]
    public async Task Args_past_their_bound_are_refused_at_the_edge_naming_the_field_and_the_limit()
    {
        Assert.That((await Readings()).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        async Task<JsonElement> Refused(object args, string because)
        {
            var sent = await _agent.PostAsync($"{Surface}/commands",
                Testbed.Envelope("run-job", "RunJob", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = _account, Model = Card, Image = "ghcr.io/example/train:1", Args = args }));
            Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), because);
            var error = (await Testbed.Json(sent)).GetProperty("error");
            Assert.That(error.GetProperty("message").GetString(), Does.Contain("Args"), because);
            return error;
        }

        await Refused(Enumerable.Repeat("a", 65).ToArray(), "65 arguments are one past the count");
        await Refused(new[] { new string('a', 1025) }, "1025 characters are one past an argument's length");

        var combining = await Refused(new[] { "e" + new string('\u0301', 1100) }, "1101 characters are past an argument's length, however few graphemes they make");
        Assert.That(combining.GetProperty("details").GetProperty("field").GetString(), Is.EqualTo("Args"));
        Assert.That(combining.GetProperty("message").GetString(), Does.Contain("1024"));

        var heavy = await Refused(Enumerable.Repeat(new string('<', 1024), 64).ToArray(), "each argument fits, but their event would be about 384 KiB");
        Assert.That(heavy.GetProperty("details").GetProperty("field").GetString(), Is.EqualTo("Args"));
        Assert.That(heavy.GetProperty("message").GetString(), Does.Contain("65536"));

        Assert.That(_factory.Market.SentOf("run-job"), Is.Empty, "no order past the bound reaches the market");
    }

    [Test]
    public async Task The_largest_order_the_edge_takes_reaches_the_node_as_an_event_far_under_its_one_MiB_cap()
    {
        Assert.That((await Readings()).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        var nodeStream = Testbed.ReadStreamAsync(_node, $"{Surface}/events/stream", events => events.Any(e => e.Type() == "JobPlaced"), TimeSpan.FromSeconds(8));
        await Task.Delay(150);
        var orderId = Guid.NewGuid().ToString();
        var image = "ghcr.io/" + new string('a', 247) + ":" + new string('t', 128) + "@sha256:" + new string('f', 120);
        var args = Enumerable.Repeat(new string('<', 170), 64).ToArray();
        var sent = await _agent.PostAsync($"{Surface}/commands",
            Testbed.Envelope("run-job", "RunJob", new { CorrelationId = orderId, TenantId = _account, Model = Card, Image = image, Args = args, DeadlineSeconds = 604800 }));
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), await sent.Content.ReadAsStringAsync());
        _factory.Market.Place(orderId, _account, _nodeName);

        var placed = (await nodeStream).Single(e => e.Type() == "JobPlaced").Data;
        Assert.That(placed.GetProperty("data").GetProperty("args").GetArrayLength(), Is.EqualTo(64));
        Assert.That(System.Text.Encoding.UTF8.GetByteCount(placed.GetRawText()), Is.LessThan(80 * 1024), "64 KiB of args and the rest of the order, a fraction of the node's 1 MiB");
    }

    [Test]
    public async Task A_fact_past_its_bound_is_refused_whole_naming_the_field_and_the_limit()
    {
        Assert.That((await Readings()).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        var orderId = Guid.NewGuid().ToString();
        var sent = await _agent.PostAsync($"{Surface}/commands",
            Testbed.Envelope("run-job", "RunJob", new { CorrelationId = orderId, TenantId = _account, Model = Card, Image = "ghcr.io/example/train:1" }));
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), await sent.Content.ReadAsStringAsync());
        _factory.Market.Place(orderId, _account, _nodeName);

        var large = await Facts(
            Fact("ImagePulling", orderId, new { job = orderId, peer = _nodeName, image = "ghcr.io/example/train:1", progress_pct = 10 }),
            Fact("JobFailed", orderId, new { job = orderId, peer = _nodeName, reason = new string('x', 16 * 1024) }));
        Assert.That(large.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        var error = (await Testbed.Json(large)).GetProperty("error");
        Assert.That(error.GetProperty("details").GetProperty("field").GetString(), Is.EqualTo("Facts"));
        Assert.That(error.GetProperty("message").GetString(), Does.Contain("JobFailed").And.Contain("16384"));
        Assert.That(_factory.Market.SentOf("report-facts"), Is.Empty, "refused whole: not even the fact that fits is sent");

        var fits = await Facts(Fact("JobFailed", orderId, new { job = orderId, peer = _nodeName, reason = new string('x', 15 * 1024) }));
        Assert.That(fits.StatusCode, Is.EqualTo(HttpStatusCode.Created), await fits.Content.ReadAsStringAsync());
    }

    [Test]
    public async Task An_order_is_placed_on_the_node_that_reads_it_off_its_stream_and_reports_the_run_whose_facts_are_retold_to_the_account()
    {
        Assert.That((await Readings()).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        var nodeStream = Testbed.ReadStreamAsync(_node, $"{Surface}/events/stream", events => events.Any(e => e.Type() == "JobPlaced"), TimeSpan.FromSeconds(8));
        await Task.Delay(150);
        var orderId = Guid.NewGuid().ToString();
        var sent = await _agent.PostAsync($"{Surface}/commands",
            Testbed.Envelope("run-job", "RunJob", new { CorrelationId = orderId, TenantId = _account, Model = Card, Image = "ghcr.io/example/train:1", Args = new[] { "--epochs", "1" } }));
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), await sent.Content.ReadAsStringAsync());
        _factory.Market.Place(orderId, _account, _nodeName);

        var seen = await nodeStream;
        Assert.That(seen.Select(e => e.Type()), Does.Not.Contain("JobQueued"), "the node reads only what concerns it");
        var placed = seen.Single(e => e.Type() == "JobPlaced").Data;
        Assert.That(placed.GetProperty("correlationid").GetString(), Is.EqualTo(orderId));
        var what = placed.GetProperty("data");
        Assert.That(what.GetProperty("peer").GetString(), Is.EqualTo(_nodeName));
        Assert.That(what.GetProperty("device").GetString(), Is.EqualTo("gpu-0"));
        Assert.That(what.GetProperty("image").GetString(), Is.EqualTo("ghcr.io/example/train:1"));
        Assert.That(what.GetProperty("memory_bytes").GetInt64(), Is.EqualTo(32 * GiB), "the own card's device memory");

        var accountStream = Testbed.ReadStreamAsync(_agent, $"{Surface}/events/stream?correlationId={orderId}", events => events.Any(e => e.Type() == "JobFinished"), TimeSpan.FromSeconds(8), lastEventId: "0");
        var told = await Facts(
            Fact("ImagePulling", orderId, new { job = orderId, peer = _nodeName, image = "ghcr.io/example/train:1", progress_pct = 10 }),
            Fact("ImagePulled", orderId, new { job = orderId, peer = _nodeName, image = "ghcr.io/example/train:1" }),
            Fact("JobStarted", orderId, new { job = "j-1", order = orderId, peer = _nodeName, device = "gpu-0" }));
        Assert.That(told.StatusCode, Is.EqualTo(HttpStatusCode.Created), await told.Content.ReadAsStringAsync());
        var running = (await Testbed.Json(await _agent.GetAsync($"{Surface}/queries/get-workloads"))).GetProperty("workloads").EnumerateArray().Single(w => w.GetProperty("order").GetString() == orderId);
        Assert.That(running.GetProperty("phase").GetString(), Is.EqualTo("running"));
        Assert.That(running.GetProperty("job").GetString(), Is.EqualTo("j-1"));

        var finished = await Facts(Fact("JobFinished", orderId, new { job = "j-1", order = orderId, peer = _nodeName, exit_code = 0 }));
        Assert.That(finished.StatusCode, Is.EqualTo(HttpStatusCode.Created), await finished.Content.ReadAsStringAsync());

        var retold = await accountStream;
        Assert.That(retold.Select(e => e.Type()), Is.EqualTo(new[] { "JobQueued", "JobPlaced", "ImagePulling", "ImagePulled", "JobStarted", "JobFinished" }));
        var started = retold.Single(e => e.Type() == "JobStarted").Data;
        Assert.That(started.GetProperty("source").GetString(), Is.EqualTo("windlet-node/lab-a"), "the node's own event, verbatim");
        Assert.That(started.GetProperty("correlationid").GetString(), Is.EqualTo(orderId), "under the order's correlation");
        Assert.That(started.GetProperty("data").GetProperty("peer").GetString(), Is.EqualTo(_nodeName));

        var order = (await Testbed.Json(await _agent.GetAsync($"{Surface}/queries/get-orders"))).GetProperty("orders").EnumerateArray().Single(o => o.GetProperty("order").GetString() == orderId);
        Assert.That(order.GetProperty("phase").GetString(), Is.EqualTo("ended"));
        Assert.That(order.GetProperty("outcome").GetString(), Is.EqualTo("finished"));
        Assert.That(order.GetProperty("args").EnumerateArray().Select(a => a.GetString()), Is.EqualTo(new[] { "--epochs", "1" }), "the args it was sent, in order (Windlet.Ui#261)");

        var detail = await Testbed.Json(await _agent.GetAsync($"{Surface}/queries/get-node?node={_nodeName}"));
        Assert.That(detail.GetProperty("node").GetProperty("devices").EnumerateArray().Single().GetProperty("id").GetString(), Is.EqualTo("gpu-0"), "its readings, joined in");
        Assert.That(detail.GetProperty("node").GetProperty("driver").GetString(), Is.EqualTo("580.95"));
        var workload = detail.GetProperty("workloads").EnumerateArray().Single(w => w.GetProperty("order").GetString() == orderId);
        Assert.That(workload.GetProperty("holder").GetString(), Is.EqualTo("self"));
        Assert.That(workload.GetProperty("node").GetString(), Is.EqualTo(_nodeName));
        Assert.That(workload.GetProperty("device").GetString(), Is.EqualTo("gpu-0"));
        Assert.That(workload.GetProperty("image").GetString(), Is.EqualTo("ghcr.io/example/train:1"), "what the account's own order ran");
        Assert.That(workload.GetProperty("args").EnumerateArray().Select(a => a.GetString()), Is.EqualTo(new[] { "--epochs", "1" }), "and with which args");
        Assert.That(workload.GetProperty("output_state").GetString(), Is.EqualTo(order.GetProperty("output_state").GetString()), "as get-orders says it");

        var stray = await Facts(Fact("JobFinished", Guid.NewGuid().ToString(), new { job = "j-9", peer = _nodeName, exit_code = 0 }));
        Assert.That(stray.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "a fact about an order not placed on this node is refused");
    }

    [Test]
    public async Task Another_accounts_order_runs_on_the_node_with_an_opaque_holder()
    {
        Assert.That((await Readings()).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        var other = Guid.NewGuid().ToString();
        using var otherAgent = _factory.WithKey(await Testbed.KeyFor(_factory, other));
        var theirCard = await Testbed.OwnCardFor(_factory, other, "their-node");
        var orderId = Guid.NewGuid().ToString();
        var sent = await otherAgent.PostAsync($"/api/best/tenants/{other}/commands",
            Testbed.Envelope("run-job", "RunJob", new { CorrelationId = orderId, TenantId = other, Model = theirCard.Model, Image = "x" }));
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created));
        _factory.Market.Place(orderId, _account, _nodeName);
        Assert.That(await Testbed.Eventually(async () =>
        {
            var detail = await Testbed.Json(await _agent.GetAsync($"{Surface}/queries/get-node?node={_nodeName}"));
            return detail.GetProperty("workloads").EnumerateArray().Any(w => w.GetProperty("order").GetString() == orderId);
        }, TimeSpan.FromSeconds(5)), Is.True);
        var workload = (await Testbed.Json(await _agent.GetAsync($"{Surface}/queries/get-node?node={_nodeName}"))).GetProperty("workloads").EnumerateArray().Single(w => w.GetProperty("order").GetString() == orderId);
        Assert.That(workload.GetProperty("holder").GetString(), Is.Not.EqualTo("self").And.Not.EqualTo(other).And.Not.Empty);
        Assert.That(workload.GetProperty("image").ValueKind, Is.EqualTo(JsonValueKind.Null), "another account's image is never named");
        Assert.That(workload.GetProperty("output_state").ValueKind, Is.EqualTo(JsonValueKind.Null), "nor what became of its output");
        var theirs = (await Testbed.Json(await otherAgent.GetAsync($"/api/best/tenants/{other}/queries/get-orders"))).GetProperty("orders").EnumerateArray().Single();
        Assert.That(theirs.GetRawText(), Does.Not.Contain(_nodeName), "an account's order never names the node");
    }

    [Test]
    public async Task A_silent_node_is_lost_and_the_order_that_ran_on_it_fails_with_its_own_terminal_event()
    {
        Assert.That((await Readings()).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        using var pm = _factory.AsPlatform();
        Assert.That((await pm.PostAsync($"{Surface}/commands", Testbed.Envelope("mark-node-up", "MarkNodeUp", new { TenantId = _account, Node = _nodeName }))).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        var orderId = Guid.NewGuid().ToString();
        await _agent.PostAsync($"{Surface}/commands", Testbed.Envelope("run-job", "RunJob", new { CorrelationId = orderId, TenantId = _account, Model = Card, Image = "x" }));
        var nodeId = _factory.Market.Node(_account, _nodeName)!.Id;
        var placed = await pm.PostAsync($"{Surface}/commands", Testbed.Envelope("place-job", "PlaceJob",
            new { CorrelationId = orderId, TenantId = _account, NodeId = nodeId, Node = _nodeName, NodeTenantId = _account, Device = "gpu-0", Offer = Placement.OwnOffer }));
        Assert.That(placed.StatusCode, Is.EqualTo(HttpStatusCode.Created), await placed.Content.ReadAsStringAsync());
        await Facts(Fact("JobStarted", orderId, new { job = orderId, order = orderId, peer = _nodeName, device = "gpu-0" }));

        // Silence past the market's bound: its process manager loses the node, and the account's order fails as its own event.
        await pm.PostAsync($"{Surface}/commands", Testbed.Envelope("mark-node-lost", "MarkNodeLost", new { TenantId = _account, Node = _nodeName }));
        await pm.PostAsync($"{Surface}/commands", Testbed.Envelope("fail-job", "FailJob", new { CorrelationId = orderId, TenantId = _account, Why = "node-lost" }));
        var stream = await Testbed.ReadStreamAsync(_agent, $"{Surface}/events/stream", events => events.Any(e => e.Type() == "JobFailed"), TimeSpan.FromSeconds(8), lastEventId: "0");
        Assert.That(stream.Select(e => e.Type()), Does.Contain("NodeStateChanged").And.Contain("JobFailed"));
        var lost = stream.Last(e => e.Type() == "NodeStateChanged").Data.GetProperty("data");
        Assert.That(lost.GetProperty("node").GetString(), Is.EqualTo(_nodeName));
        Assert.That(lost.GetProperty("state").GetString(), Is.EqualTo("lost"));
        var failed = stream.Single(e => e.Type() == "JobFailed").Data;
        Assert.That(failed.GetProperty("correlationid").GetString(), Is.EqualTo(orderId));
        Assert.That(failed.GetProperty("data").GetProperty("reason").GetString(), Does.Contain("lost"));
        var order = (await Testbed.Json(await _agent.GetAsync($"{Surface}/queries/get-orders"))).GetProperty("orders").EnumerateArray().Single(o => o.GetProperty("order").GetString() == orderId);
        Assert.That(order.GetProperty("outcome").GetString(), Is.EqualTo("lost"));
        var node = (await Testbed.Json(await _agent.GetAsync($"{Surface}/queries/get-nodes"))).GetProperty("nodes").EnumerateArray().Single();
        Assert.That(node.GetProperty("state").GetString(), Is.EqualTo("lost"));

        // Back: heard again, the process manager brings it up.
        await Readings();
        await pm.PostAsync($"{Surface}/commands", Testbed.Envelope("mark-node-up", "MarkNodeUp", new { TenantId = _account, Node = _nodeName }));
        Assert.That((await Testbed.Json(await _agent.GetAsync($"{Surface}/queries/get-nodes"))).GetProperty("nodes").EnumerateArray().Single().GetProperty("state").GetString(), Is.EqualTo("up"));
    }

    [Test]
    public async Task A_node_open_with_nothing_to_run_is_said_idle_once_until_an_order_is_placed_on_it_or_it_is_closed()
    {
        Assert.That((await Readings()).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        using var pm = _factory.AsPlatform();
        await pm.PostAsync($"{Surface}/commands", Testbed.Envelope("mark-node-up", "MarkNodeUp", new { TenantId = _account, Node = _nodeName }));
        async Task<JsonElement> Node(string query) => query == "get-node"
            ? (await Testbed.Json(await _agent.GetAsync($"{Surface}/queries/get-node?node={_nodeName}"))).GetProperty("node")
            : (await Testbed.Json(await _agent.GetAsync($"{Surface}/queries/get-nodes"))).GetProperty("nodes").EnumerateArray().Single(n => n.GetProperty("name").GetString() == _nodeName);
        Assert.That((await Node("get-nodes")).GetProperty("idle_since").ValueKind, Is.EqualTo(JsonValueKind.Null), "a node nobody said idle reads none");
        var board = await Testbed.Json(await pm.GetAsync($"{Surface}/queries/get-market-board"));
        Assert.That(board.GetProperty("settings").GetProperty("market_idle_node_seconds").GetInt32(), Is.EqualTo(1800), "market-pm waits the platform's market.idle_node_seconds, half an hour unless set");
        Assert.That(board.GetProperty("settings").GetProperty("market_queue_wait_seconds").GetInt32(), Is.EqualTo(86400), "an order waits the platform's market.queue_wait_seconds for a card, a day unless set (Windlet.Ui#278)");

        var since = DateTime.UtcNow.AddMinutes(-31);
        var missing = await pm.PostAsync($"{Surface}/commands", Testbed.Envelope("mark-node-idle", "MarkNodeIdle", new { TenantId = _account, Node = _nodeName }));
        Assert.That(missing.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "since when is the fact: a command without it is refused at the edge");
        var idled = await pm.PostAsync($"{Surface}/commands", Testbed.Envelope("mark-node-idle", "MarkNodeIdle", new { TenantId = _account, Node = _nodeName, Since = since }));
        Assert.That(idled.StatusCode, Is.EqualTo(HttpStatusCode.Created), await idled.Content.ReadAsStringAsync());
        Assert.That((await _agent.PostAsync($"{Surface}/commands", Testbed.Envelope("mark-node-idle", "MarkNodeIdle", new { TenantId = _account, Node = _nodeName, Since = since }))).StatusCode,
            Is.Not.EqualTo(HttpStatusCode.Created), "the process manager's alone");
        foreach (var query in new[] { "get-nodes", "get-node" })
            Assert.That((await Node(query)).GetProperty("idle_since").GetDateTime().ToUniversalTime(), Is.EqualTo(since).Within(TimeSpan.FromSeconds(1)), query);
        board = await Testbed.Json(await pm.GetAsync($"{Surface}/queries/get-market-board"));
        Assert.That(board.GetProperty("nodes").EnumerateArray().Single(n => n.GetProperty("name").GetString() == _nodeName).GetProperty("idle_since").GetDateTime().ToUniversalTime(),
            Is.EqualTo(since).Within(TimeSpan.FromSeconds(1)), "market-pm aligns on the stretch already told, and tells it no second time");
        var stream = await Testbed.ReadStreamAsync(_agent, $"{Surface}/events/stream", events => events.Any(e => e.Type() == "NodeChanged" && e.Data.GetProperty("data").GetProperty("event").GetString() == "NodeIdled"), TimeSpan.FromSeconds(8), lastEventId: "0");
        Assert.That(stream.Count(e => e.Type() == "NodeChanged" && e.Data.GetProperty("data").GetProperty("event").GetString() == "NodeIdled"), Is.EqualTo(1), "the account is told once for the stretch");

        await pm.PostAsync($"{Surface}/commands", Testbed.Envelope("mark-node-active", "MarkNodeActive", new { TenantId = _account, Node = _nodeName }));
        Assert.That((await Node("get-nodes")).GetProperty("idle_since").ValueKind, Is.EqualTo(JsonValueKind.Null), "an order placed on it ends the stretch");

        await pm.PostAsync($"{Surface}/commands", Testbed.Envelope("mark-node-idle", "MarkNodeIdle", new { TenantId = _account, Node = _nodeName, Since = DateTime.UtcNow.AddMinutes(-1) }));
        Assert.That((await Node("get-nodes")).GetProperty("idle_since").ValueKind, Is.EqualTo(JsonValueKind.String), "a new stretch is told again");
        await _agent.PostAsync($"{Surface}/commands", Testbed.Envelope("close-node", "CloseNode", new { TenantId = _account, Node = _nodeName }));
        Assert.That((await Node("get-nodes")).GetProperty("idle_since").ValueKind, Is.EqualTo(JsonValueKind.Null), "a closed node waits for no order");
        Assert.That(Windlet.Services.BestEvents.Described, Does.Contain("NodeIdled").And.Contain("NodeIdleEnded"), "an agent reading the events learns what tells an idle node");
    }

    [Test]
    public async Task The_market_process_managers_commands_and_board_are_the_platforms_alone()
    {
        Assert.That((await Readings()).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        var orderId = Guid.NewGuid().ToString();
        await _agent.PostAsync($"{Surface}/commands", Testbed.Envelope("run-job", "RunJob", new { CorrelationId = orderId, TenantId = _account, Model = Card, Image = "x" }));
        foreach (var caller in new[] { _agent, _node })
        {
            var refused = await caller.PostAsync($"{Surface}/commands", Testbed.Envelope("fail-job", "FailJob", new { CorrelationId = orderId, TenantId = _account, Why = "no-node-in-time" }));
            Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "an account or a node never decides for the market");
            Assert.That((await caller.GetAsync($"{Surface}/queries/get-market-board")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "nor reads every account's orders");
        }
        Assert.That(_factory.Market.SentOf("fail-job"), Is.Empty);

        using var pm = _factory.AsPlatform();
        _factory.Market.Pulse = new Contracts.TelemetryPulse(new DateTime(2026, 10, 24, 8, 0, 0, DateTimeKind.Utc), true);
        var board = await Testbed.Json(await pm.GetAsync("/api/best/tenants/platform-001/queries/get-market-board"));
        var order = board.GetProperty("orders").EnumerateArray().Single(o => o.GetProperty("order").GetString() == orderId);
        Assert.That((order.GetProperty("tenant_id").GetString(), order.GetProperty("memory_bytes").GetInt64(), order.GetProperty("compute_api").GetString()),
            Is.EqualTo((_account, 32 * GiB, "cuda")), "the floors it was taken with: the own card's");
        var node = board.GetProperty("nodes").EnumerateArray().Single(n => n.GetProperty("name").GetString() == _nodeName);
        Assert.That((node.GetProperty("state").GetString(), node.GetProperty("holds_key").GetBoolean()), Is.EqualTo(("registered", true)));
        Assert.That(node.GetProperty("heard_at").ValueKind, Is.EqualTo(JsonValueKind.String));
        Assert.That(node.GetProperty("devices").EnumerateArray().Single().GetProperty("id").GetString(), Is.EqualTo("gpu-0"));
        Assert.That(node.GetProperty("host_memory_bytes").GetInt64(), Is.EqualTo(31586676736L), "the host memory its jobs share");
        Assert.That(node.GetProperty("build").GetString(), Is.EqualTo(Build), "the build it runs");
        Assert.That(order.GetProperty("host_memory_bytes").GetInt64(), Is.EqualTo(4 * GiB), "market.own_job_memory_bytes");
        Assert.That(board.GetProperty("telemetry").GetProperty("caught_up").GetBoolean(), Is.True);

        _factory.Accounting.HoldPlatformSetting(PlatformSettings.MarketOwnJobMemoryBytes, (8 * GiB).ToString());
        var large = Guid.NewGuid().ToString();
        await _agent.PostAsync($"{Surface}/commands", Testbed.Envelope("run-job", "RunJob", new { CorrelationId = large, TenantId = _account, Model = Card, Image = "x" }));
        Assert.That(_factory.Market.SentOf("run-job").Last()["HostMemoryBytes"]!.GetValue<long>(), Is.EqualTo(8 * GiB), "the platform's setting, written at the edge");
        var boardAgain = await Testbed.Json(await pm.GetAsync("/api/best/tenants/platform-001/queries/get-market-board"));
        Assert.That(boardAgain.GetProperty("orders").EnumerateArray().Single(o => o.GetProperty("order").GetString() == large).GetProperty("host_memory_bytes").GetInt64(),
            Is.EqualTo(8 * GiB));

        var failed = await pm.PostAsync($"{Surface}/commands", Testbed.Envelope("fail-job", "FailJob", new { CorrelationId = orderId, TenantId = _account, Why = "no-node-in-time" }));
        Assert.That(failed.StatusCode, Is.EqualTo(HttpStatusCode.Created), await failed.Content.ReadAsStringAsync());
        Assert.That(_factory.Market.Order(orderId)!.Reason, Is.EqualTo("no node could take it within the platform's queue wait"));
    }

    [Test]
    public async Task An_order_its_node_failed_shows_its_attempts_without_the_node_and_the_board_names_the_node_never_to_place_it_on_again()
    {
        Assert.That((await Readings()).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        var orderId = Guid.NewGuid().ToString();
        await _agent.PostAsync($"{Surface}/commands", Testbed.Envelope("run-job", "RunJob", new { CorrelationId = orderId, TenantId = _account, Model = Card, Image = "x" }));
        _factory.Market.Place(orderId, _account, _nodeName);
        _factory.Market.Requeue(orderId, "the node that ran it was stopped by its owner");

        var order = (await Testbed.Json(await _agent.GetAsync($"{Surface}/queries/get-orders"))).GetProperty("orders").EnumerateArray().Single(o => o.GetProperty("order").GetString() == orderId);
        var attempt = order.GetProperty("attempts").EnumerateArray().Single();
        Assert.Multiple(() =>
        {
            Assert.That((order.GetProperty("phase").GetString(), order.GetProperty("attempt").GetInt32()), Is.EqualTo(("queued", 2)));
            Assert.That((attempt.GetProperty("attempt").GetInt32(), attempt.GetProperty("reason").GetString()), Is.EqualTo((1, "the node that ran it was stopped by its owner")));
            Assert.That(attempt.TryGetProperty("node_id", out _), Is.False, "the orderer is never told which node");
        });

        using var pm = _factory.AsPlatform();
        _factory.Market.Pulse = new Contracts.TelemetryPulse(DateTime.UtcNow, true);
        var board = await Testbed.Json(await pm.GetAsync("/api/best/tenants/platform-001/queries/get-market-board"));
        var onBoard = board.GetProperty("orders").EnumerateArray().Single(o => o.GetProperty("order").GetString() == orderId);
        Assert.Multiple(() =>
        {
            Assert.That(onBoard.GetProperty("tried_nodes").EnumerateArray().Select(n => n.GetString()), Is.EqualTo(new[] { FakeMarket.NodeIdOf(_account, _nodeName) }));
            Assert.That((onBoard.GetProperty("attempt").GetInt32(), onBoard.GetProperty("requeued_at").ValueKind), Is.EqualTo((2, JsonValueKind.String)), "its queue wait counts from there");
        });

        var decided = await pm.PostAsync($"{Surface}/commands", Testbed.Envelope("fail-job", "FailJob", new { CorrelationId = orderId, TenantId = _account, Why = "node-lost", NodeId = FakeMarket.NodeIdOf(_account, _nodeName) }));
        Assert.That(decided.StatusCode, Is.EqualTo(HttpStatusCode.Created), await decided.Content.ReadAsStringAsync());
        Assert.That(_factory.Market.SentOf("fail-job").Last()["NodeId"]!.GetValue<string>(), Is.EqualTo(FakeMarket.NodeIdOf(_account, _nodeName)), "the node it was decided about reaches the market, which ignores a stale decision");
    }

    [Test]
    public async Task The_market_process_managers_decisions_go_through_for_an_account_closed_since()
    {
        Assert.That((await Readings()).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        var orderId = Guid.NewGuid().ToString();
        await _agent.PostAsync($"{Surface}/commands", Testbed.Envelope("run-job", "RunJob", new { CorrelationId = orderId, TenantId = _account, Model = Card, Image = "x" }));
        _factory.Accounting.Close(_account);

        using var pm = _factory.AsPlatform();
        var failed = await pm.PostAsync($"{Surface}/commands", Testbed.Envelope("fail-job", "FailJob", new { CorrelationId = orderId, TenantId = _account, Why = "no-node-in-time" }));
        Assert.That(failed.StatusCode, Is.EqualTo(HttpStatusCode.Created), "refused, the order would be queued and tried every tick for ever: " + await failed.Content.ReadAsStringAsync());
        var lost = await pm.PostAsync($"{Surface}/commands", Testbed.Envelope("mark-node-lost", "MarkNodeLost", new { TenantId = _account, Node = _nodeName }));
        Assert.That(lost.StatusCode, Is.EqualTo(HttpStatusCode.Created), await lost.Content.ReadAsStringAsync());
        Assert.That(_factory.Market.Order(orderId)!.Reason, Is.EqualTo("no node could take it within the platform's queue wait"));

        var nodeId = _factory.Market.Node(_account, _nodeName)!.Id;
        foreach (var (schema, type, data) in new (string, string, object)[]
        {
            ("place-job", "PlaceJob", new { CorrelationId = orderId, TenantId = _account, NodeId = nodeId, Node = _nodeName, NodeTenantId = _account, Device = "gpu-0", Offer = Placement.OwnOffer }),
            ("stop-overdue-job", "StopOverdueJob", new { CorrelationId = orderId, TenantId = _account }),
            ("end-unconfirmed-stop", "EndUnconfirmedStop", new { CorrelationId = orderId, TenantId = _account }),
            ("mark-node-up", "MarkNodeUp", new { TenantId = _account, Node = _nodeName })
        })
        {
            var sent = await pm.PostAsync($"{Surface}/commands", Testbed.Envelope(schema, type, data));
            Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), $"{schema}: {await sent.Content.ReadAsStringAsync()}");
            Assert.That(_factory.Market.SentOf(schema), Is.Not.Empty, $"{schema} reached the market");
        }
    }

    [Test]
    public async Task The_person_revokes_the_nodes_key_and_registering_the_name_again_replaces_it()
    {
        Assert.That((await Readings()).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        using var person = _factory.WithSession(_account);
        var revoked = await person.PostAsync($"{Surface}/commands", Testbed.Envelope("revoke-node-key", "RevokeNodeKey", new { TenantId = _account, Node = _nodeName }));
        Assert.That(revoked.StatusCode, Is.EqualTo(HttpStatusCode.Created), await revoked.Content.ReadAsStringAsync());
        Assert.That((await Readings()).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));

        var byAgent = await _agent.PostAsync($"{Surface}/commands", Testbed.Envelope("register-node", "RegisterNode", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = _account, Name = "lab-b" }));
        Assert.That(byAgent.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), "an agent registers no node: the person does");

        var (fresh, _, _) = await Testbed.NodeKeyFor(_factory, _account, _nodeName);
        using var again = _factory.WithKey(fresh);
        var readings = await again.PostAsync($"{Surface}/commands", Testbed.Envelope("report-readings", "ReportReadings", new { TenantId = _account, Node = _nodeName, Devices = new[] { Rtx } }));
        Assert.That(readings.StatusCode, Is.EqualTo(HttpStatusCode.Created));
        Assert.That((await Testbed.Json(await _agent.GetAsync($"{Surface}/queries/get-nodes"))).GetProperty("nodes").GetArrayLength(), Is.EqualTo(1), "the same node, a new key");
    }
}
