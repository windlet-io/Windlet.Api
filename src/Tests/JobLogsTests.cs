using System.Net;
using System.Text.Json;
using Windlet.Contracts;
using Windlet.Contracts.Model.Platform;
using Windlet.Services;
using Windlet.Services.Queries;

namespace Windlet.Tests;

/// <summary>
/// A job's logs and stats: its node sends what it wrote (report-logs, its own command, telemetry behind it), one message per
/// order under the account that ordered it, never the market's queue; that account alone reads them back (get-job-logs: paged,
/// tailed, followed) with what the job did with its device (get-job-stats), and neither names the node or the device. Another
/// account, the node's operator among them, is told there is no such order.
/// </summary>
[TestFixture]
public class JobLogsTests
{
    private WindletServerFactory _factory = null!;
    private string _renter = null!;
    private string _operator = null!;
    private HttpClient _agent = null!;
    private HttpClient _node = null!;
    private string _nodeName = null!;
    private string _order = null!;

    [SetUp]
    public async Task SetUp()
    {
        _factory = new WindletServerFactory();
        _renter = Guid.NewGuid().ToString();
        _operator = Guid.NewGuid().ToString();
        _agent = _factory.WithKey(await Testbed.KeyFor(_factory, _renter));
        var (key, node, _) = await Testbed.NodeKeyFor(_factory, _operator, "lab-a");
        _nodeName = node;
        _node = _factory.WithKey(key);
        await Testbed.OwnCardFor(_factory, _renter);
        _order = Guid.NewGuid().ToString();
        var ordered = await _agent.PostAsync($"/api/best/tenants/{_renter}/commands",
            Testbed.Envelope("run-job", "RunJob", new { CorrelationId = _order, TenantId = _renter, Model = Testbed.OwnModel, Image = "nvidia/cuda:13.0-base", Args = new[] { "nvidia-smi" } }));
        Assert.That(ordered.StatusCode, Is.EqualTo(HttpStatusCode.Created), await ordered.Content.ReadAsStringAsync());
        _factory.Market.Place(_order, _operator, _nodeName, "gpu-0");
    }

    [TearDown]
    public void TearDown()
    {
        _agent.Dispose();
        _node.Dispose();
        _factory.Dispose();
    }

    private static object Chunk(long seq, string text, string stream = "out", long dropped = 0, bool last = false) =>
        new { Seq = seq, Stream = stream, At = "2026-10-25T09:00:00.25Z", Text = text, DroppedBytes = dropped, Last = last };

    private Task<HttpResponseMessage> Report(params object[] logs) => _node.PostAsync($"/api/best/tenants/{_operator}/commands",
        Testbed.Envelope("report-logs", "ReportLogs", new { TenantId = _operator, Node = _nodeName, Logs = logs }));

    private Task<HttpResponseMessage> Logs(HttpClient who, string tenant, string query = "") =>
        who.GetAsync($"/api/best/tenants/{tenant}/queries/get-job-logs?order={_order}{query}");

    [Test]
    public async Task Its_training_lines_are_read_back_after_its_logs_are_let_go_and_by_no_other_account()
    {
        var line = "windlet-training/1 {\"step\": 10, \"loss\": 0.5, \"val_loss\": 0.6}";
        Assert.That((await Report(new { Order = _order, Chunks = new[] { Chunk(0, "loading\n" + line + "\r\nstep 10\n"), Chunk(1, "no chart here\n"), Chunk(2, "", dropped: 128, last: true) } })).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        _factory.Telemetry.ForgetLogs(_order);
        Assert.That((await Testbed.Json(await Logs(_agent, _renter))).GetProperty("lines").GetArrayLength(), Is.Zero, "its logs are gone");

        var page = await Testbed.Json(await _agent.GetAsync($"/api/best/tenants/{_renter}/queries/get-job-training?order={_order}"));
        Assert.Multiple(() =>
        {
            Assert.That(page.GetProperty("lines").EnumerateArray().Select(l => (l.GetProperty("seq").GetInt64(), l.GetProperty("text").GetString())),
                Is.EqualTo(new[] { (0L, line + "\n"), (2L, "") }), "only the training lines, under the seq the logs read them by, and the run's last piece");
            Assert.That((page.GetProperty("next").GetInt64(), page.GetProperty("complete").GetBoolean(), page.GetProperty("dropped_bytes").GetInt64()), Is.EqualTo((2L, true, 128L)), "what the node dropped is told, training lines among it");
            Assert.That(page.GetProperty("kept_until").GetDateTime(), Is.EqualTo(_factory.Market.Order(_order)!.PlacedAt!.Value.AddDays(365)).Within(TimeSpan.FromSeconds(1)), "a year, not the logs' week");
        });
        Assert.That(_factory.Telemetry.Published.Single().TrainingDays, Is.EqualTo(365), "told to what keeps them");
        var rest = await Testbed.Json(await _agent.GetAsync($"/api/best/tenants/{_renter}/queries/get-job-training?order={_order}&after=0&limit=1"));
        Assert.That((rest.GetProperty("lines").EnumerateArray().Single().GetProperty("seq").GetInt64(), rest.GetProperty("complete").GetBoolean()), Is.EqualTo((2L, false)), "a full page may have more after it");

        var other = Guid.NewGuid().ToString();
        using var otherAgent = _factory.WithKey(await Testbed.KeyFor(_factory, other));
        var refused = await otherAgent.GetAsync($"/api/best/tenants/{other}/queries/get-job-training?order={_order}");
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "another account is told there is no such order");
    }

    [Test]
    public async Task How_long_training_lines_are_kept_is_a_platform_setting_told_with_them_and_read_back()
    {
        using var admin = _factory.WithKey(await Testbed.AdminKeyFor(_factory, Guid.NewGuid().ToString()));
        var set = await admin.PostAsync("/api/best/tenants/platform-001/commands", Testbed.Envelope("set-platform-setting", "SetPlatformSetting", new { Name = "jobs.training_days", Value = 30 }));
        Assert.That(set.StatusCode, Is.EqualTo(HttpStatusCode.Created), await set.Content.ReadAsStringAsync());

        await Report(new { Order = _order, Chunks = new[] { Chunk(0, "no training here\n") } });
        await Report(new { Order = _order, Chunks = new[] { Chunk(1, "windlet-training/1 {\"step\": 1, \"loss\": 2}\n") } });
        await Report(new { Order = _order, Chunks = new[] { Chunk(2, "", last: true) } });
        Assert.That(_factory.Telemetry.Published.Select(p => p.TrainingDays), Is.EqualTo(new int?[] { null, 30, 30 }), "stamped where Windlet.Telemetry keeps some of it as training");

        var page = await Testbed.Json(await _agent.GetAsync($"/api/best/tenants/{_renter}/queries/get-job-training?order={_order}"));
        Assert.That(page.GetProperty("kept_until").GetDateTime(), Is.EqualTo(_factory.Market.Order(_order)!.PlacedAt!.Value.AddDays(30)).Within(TimeSpan.FromSeconds(1)));
    }

    [Test]
    public async Task What_a_job_wrote_is_published_under_the_account_that_ordered_it_and_read_back_in_order()
    {
        var sent = await Report(new { Order = _order, Chunks = new[] { Chunk(0, "GPU 0: NVIDIA RTX A6000\n"), Chunk(1, "warning\n", "err", dropped: 64) } });
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), await sent.Content.ReadAsStringAsync());
        Assert.That(_factory.Market.SentOf("report-logs"), Is.Empty, "logs are telemetry: never the market's queue");
        var published = _factory.Telemetry.Published.Single();
        Assert.That((published.TenantId, published.Order), Is.EqualTo((_renter, _order)), "the orderer's, not the node's operator's");
        Assert.That(published.Chunks[1], Is.EqualTo(new LogChunk(1, "err", new DateTime(2026, 10, 25, 9, 0, 0, 250, DateTimeKind.Utc), "warning\n", 64, false)));

        var page = await Testbed.Json(await Logs(_agent, _renter));
        Assert.Multiple(() =>
        {
            Assert.That(page.GetProperty("lines").EnumerateArray().Select(l => (l.GetProperty("seq").GetInt64(), l.GetProperty("stream").GetString(), l.GetProperty("text").GetString())),
                Is.EqualTo(new[] { (0L, "out", "GPU 0: NVIDIA RTX A6000\n"), (1L, "err", "warning\n") }), "the job's own output may name its card");
            Assert.That(page.GetProperty("next").GetInt64(), Is.EqualTo(1));
            Assert.That(page.GetProperty("complete").GetBoolean(), Is.False, "running, and its last line not landed");
            Assert.That(page.GetProperty("dropped_bytes").GetInt64(), Is.EqualTo(64));
            Assert.That(page.GetProperty("kept_until").GetDateTime(), Is.EqualTo(_factory.Market.Order(_order)!.PlacedAt!.Value.AddDays(7)).Within(TimeSpan.FromSeconds(1)), "its first lines are let go a week after they could be written");
            Assert.That(page.ToString(), Does.Not.Contain(_nodeName).And.Not.Contain("gpu-0"), "neither the node nor the device");
        });

        Assert.That((await Report(new { Order = _order, Chunks = new[] { Chunk(1, "warning\n", "err", dropped: 64), Chunk(2, "", last: true) } })).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        var rest = await Testbed.Json(await Logs(_agent, _renter, "&after=1"));
        Assert.That(rest.GetProperty("lines").EnumerateArray().Select(l => l.GetProperty("seq").GetInt64()), Is.EqualTo(new[] { 2L }), "one sent twice is kept once");
        Assert.That(rest.GetProperty("complete").GetBoolean(), Is.True);
        var tail = await Testbed.Json(await Logs(_agent, _renter, "&from=end&limit=2"));
        Assert.That(tail.GetProperty("lines").EnumerateArray().Select(l => l.GetProperty("seq").GetInt64()), Is.EqualTo(new[] { 1L, 2L }), "the last lines, in order");
    }

    [Test]
    public async Task New_lines_reach_the_ordering_accounts_stream_as_they_land_and_no_one_elses_with_no_id()
    {
        using var operatorAgent = _factory.WithKey(await Testbed.KeyFor(_factory, _operator));
        var mine = Testbed.ReadStreamAsync(_agent, $"/api/best/tenants/{_renter}/events/stream", e => e.Count(x => x.Type() == LiveTelemetry.OrderLogsType) >= 2, TimeSpan.FromSeconds(8), telemetry: true);
        var theirs = Testbed.ReadStreamAsync(operatorAgent, $"/api/best/tenants/{_operator}/events/stream", _ => false, TimeSpan.FromSeconds(3), telemetry: true);
        await Task.Delay(300);

        Assert.That((await Report(new { Order = _order, Chunks = new[] { Chunk(1, "two\n", "err", dropped: 64), Chunk(0, "one\n") } })).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        Assert.That((await Report(new { Order = _order, Chunks = new[] { Chunk(2, "done\n", dropped: 64, last: true) } })).StatusCode, Is.EqualTo(HttpStatusCode.Created));

        var told = (await mine).Where(e => e.Type() == LiveTelemetry.OrderLogsType).ToList();
        Assert.That(told, Has.Count.EqualTo(2), "one telling a report");
        var first = told[0].Data.GetProperty("data");
        var second = told[1].Data.GetProperty("data");
        Assert.Multiple(() =>
        {
            Assert.That(told.Select(e => e.Id), Is.All.Null, "telemetry, no id");
            Assert.That(first.EnumerateObject().Select(p => p.Name), Is.EquivalentTo(new[] { "order", "lines", "dropped_bytes", "last" }), "the order and its lines, never the node");
            Assert.That(first.GetProperty("order").GetString(), Is.EqualTo(_order));
            Assert.That(first.GetProperty("lines").EnumerateArray().Select(l => (l.GetProperty("seq").GetInt64(), l.GetProperty("stream").GetString(), l.GetProperty("text").GetString())),
                Is.EqualTo(new[] { (0L, "out", "one\n"), (1L, "err", "two\n") }), "in seq order, as get-job-logs reads them");
            Assert.That(first.GetProperty("lines")[0].EnumerateObject().Select(p => p.Name), Is.EquivalentTo(new[] { "seq", "stream", "at", "text" }));
            Assert.That((first.GetProperty("dropped_bytes").GetInt64(), first.GetProperty("last").GetBoolean()), Is.EqualTo((64L, false)));
            Assert.That(second.GetProperty("last").GetBoolean(), Is.True, "the run's last line says so");
            Assert.That(told.Select(e => e.Data.GetRawText()), Has.None.Contains(_nodeName), "never the node");
        });
        Assert.That((await theirs).Select(e => e.Type()), Has.None.EqualTo(LiveTelemetry.OrderLogsType), "the node's operator hears nothing of another account's order");
        Assert.That(BestEvents.Types, Does.Contain(LiveTelemetry.OrderLogsType), "a ?type= filter on an account's stream can name it");
        Assert.That(BestEvents.AdminTypes, Does.Not.Contain(LiveTelemetry.OrderLogsType));
        Assert.That(BestEvents.Described, Does.Contain(LiveTelemetry.OrderLogsDescribed));
    }

    [Test]
    public async Task A_stream_filtered_to_an_order_hears_its_lines_and_one_filtered_to_another_order_none()
    {
        var mine = Testbed.ReadStreamAsync(_agent, $"/api/best/tenants/{_renter}/events/stream?correlationId={_order}", e => e.Any(x => x.Type() == LiveTelemetry.OrderLogsType), TimeSpan.FromSeconds(8), telemetry: true);
        var other = Testbed.ReadStreamAsync(_agent, $"/api/best/tenants/{_renter}/events/stream?correlationId={Guid.NewGuid()}", _ => false, TimeSpan.FromSeconds(3), telemetry: true);
        await Task.Delay(300);

        Assert.That((await Report(new { Order = _order, Chunks = new[] { Chunk(0, "one\n") } })).StatusCode, Is.EqualTo(HttpStatusCode.Created));

        var told = await mine;
        Assert.That(told.Where(e => e.Type() == LiveTelemetry.OrderLogsType).Select(e => e.Data.GetProperty("data").GetProperty("order").GetString()), Is.EqualTo(new[] { _order }),
            "following one order is one stream: its lines come on it, no get-job-logs on a timer");
        Assert.That(told.Select(e => e.Type()), Has.None.EqualTo(LiveTelemetry.MenuType), "nothing that is not about the order");
        Assert.That(await other, Is.Empty, "another order's stream hears none of it");
    }

    [Test]
    public void A_report_sent_again_tells_none_of_its_lines_twice_and_a_stream_far_behind_is_told_only_the_highest_seq_it_missed()
    {
        var live = new LiveTelemetry();
        using var mine = live.Listen(admin: false, account: "acct");
        using var behind = live.Listen(admin: false, account: "acct");
        var now = DateTime.UtcNow;
        LogChunk C(long seq, bool last = false) => new(seq, "out", now, $"{seq}\n", 0, last);
        List<(long[] Seqs, long? Missed, bool Last)> Heard(ILiveListener l, string order = "o-1")
        {
            var heard = new List<(long[], long?, bool)>();
            while (l.Envelopes.TryRead(out var e))
            {
                var d = e["data"]!;
                if (e["type"]!.GetValue<string>() == LiveTelemetry.OrderLogsType && d["order"]!.GetValue<string>() == order)
                    heard.Add((d["lines"]!.AsArray().Select(x => x!["seq"]!.GetValue<long>()).ToArray(), d["missed_through"]?.GetValue<long>(), d["last"]!.GetValue<bool>()));
            }
            return heard;
        }

        for (var i = 0; i < LiveTelemetry.LogsBehind; i++) live.TellOrderLogs(new JobLogs("acct", $"filler-{i}", [C(0)]), now);
        live.TellMenu(new { own_models = 1 }, now);
        Heard(mine);
        live.TellOrderLogs(new JobLogs("acct", "o-1", [C(1), C(0)]), now);
        live.TellOrderLogs(new JobLogs("acct", "o-1", [C(1), C(0)]), now);
        live.TellOrderLogs(new JobLogs("acct", "o-1", [C(1), C(2, last: true)]), now);
        Assert.That(Heard(mine).Select(h => (string.Join(",", h.Seqs), h.Missed, h.Last)), Is.EqualTo(new[] { ("0,1", (long?)null, false), ("2", (long?)null, true) }), "each seq once, in order; envelopes of other types never count as behind");
        Assert.That(Heard(behind).Select(h => (h.Seqs.Length, h.Missed, h.Last)), Is.EqualTo(new[] { (0, (long?)1, false), (0, (long?)2, true) }), "a stream with LogsBehind OrderLogs waiting hears no lines, only the highest seq it missed, the last one saying so");

        live.TellOrderLogs(new JobLogs("acct", "o-1", [C(3)]), now);
        Assert.That(Heard(behind).Select(h => (string.Join(",", h.Seqs), h.Missed)), Is.EqualTo(new[] { ("3", (long?)null) }), "read back under the limit, it hears the lines again");

        var quiet = new LiveTelemetry();
        quiet.TellOrderLogs(new JobLogs("acct", "o-1", [C(0)]), now);
        using var opened = quiet.Listen(admin: false, account: "acct");
        quiet.TellOrderLogs(new JobLogs("acct", "o-1", [C(0)]), now);
        Assert.That(Heard(opened).Select(h => string.Join(",", h.Seqs)), Is.EqualTo(new[] { "0" }), "a seq no stream heard is not remembered as told");
        Assert.That(LiveTelemetry.OrderLogsDescribed, Does.Contain($"{LiveTelemetry.LogsBehind} or more of them waiting"));
    }

    [Test]
    public void A_stream_that_overflowed_hears_lines_again_once_it_has_read_what_waits()
    {
        var live = new LiveTelemetry();
        using var stalled = live.Listen(admin: false, account: "acct");
        var now = DateTime.UtcNow;
        for (var i = 0; i < 300; i++) live.TellOrderLogs(new JobLogs("acct", $"o-{i}", [new LogChunk(0, "out", now, "x\n", 0, false)]), now);
        while (stalled.Envelopes.TryRead(out _)) { }
        live.TellOrderLogs(new JobLogs("acct", "o-next", [new LogChunk(0, "out", now, "y\n", 0, false)]), now);
        Assert.That(stalled.Envelopes.TryRead(out var e), Is.True);
        Assert.That((e!["data"]!["lines"]!.AsArray().Count, e["data"]!["missed_through"]), Is.EqualTo((1, (System.Text.Json.Nodes.JsonNode?)null)), "what the full buffer dropped is no longer counted as waiting");
    }

    [Test]
    public void The_logs_exchange_read_back_gives_each_order_its_chunks_as_the_bus_wrote_them_and_leaves_out_what_does_not_read()
    {
        var at = new DateTime(2026, 11, 7, 12, 0, 0, 250, DateTimeKind.Utc);
        var (properties, body) = Windlet.Bus.RabbitMq.RabbitMqLogsBus.Message(new JobLogs("acct", "o-1", [new LogChunk(9_000_000_000L, "err", at, "x\n", 12, true)]));
        Assert.That(properties.Type, Is.EqualTo(Windlet.Bus.RabbitMq.RabbitMqLogsBus.LogsType));
        Assert.That(System.Text.Json.Nodes.JsonNode.Parse(body)!["trainingDays"], Is.Null, "none told, none written");
        var told = Windlet.Bus.RabbitMq.RabbitMqLogsBus.Message(new JobLogs("acct", "o-1", [new LogChunk(1, "out", at, "x\n", 0, true)], 30)).Body;
        Assert.That(System.Text.Json.Nodes.JsonNode.Parse(told)!["trainingDays"]!.GetValue<int>(), Is.EqualTo(30));
        var read = Windlet.Bus.RabbitMq.RabbitMqLogsFeed.Read(body)!;
        Assert.That((read.TenantId, read.Order), Is.EqualTo(("acct", "o-1")));
        Assert.That(read.Chunks.Single(), Is.EqualTo(new LogChunk(9_000_000_000L, "err", at, "x\n", 12, true)));

        var odd = System.Text.Encoding.UTF8.GetBytes("{\"tenantId\":\"acct\",\"order\":\"o-1\",\"chunks\":[{\"seq\":\"x\"},{\"seq\":1,\"stream\":\"out\",\"at\":\"2026-11-07T12:00:00Z\",\"text\":\"ok\"}]}");
        Assert.That(Windlet.Bus.RabbitMq.RabbitMqLogsFeed.Read(odd)!.Chunks.Select(c => c.Seq), Is.EqualTo(new[] { 1L }), "a chunk that does not read is left out");
        Assert.That(Windlet.Bus.RabbitMq.RabbitMqLogsFeed.Read("not json"u8), Is.Null);
        Assert.That(Windlet.Bus.RabbitMq.RabbitMqLogsFeed.Read("{\"order\":\"o-1\"}"u8), Is.Null, "no account, no telling");
    }

    [Test]
    public async Task A_seq_past_an_ints_range_is_read_after_as_sent()
    {
        await Report(new { Order = _order, Chunks = new[] { Chunk(3_000_000_000, "far on\n"), Chunk(3_000_000_001, "further\n") } });

        var page = await Testbed.Json(await Logs(_agent, _renter, "&after=3000000000"));
        Assert.That(page.GetProperty("lines").EnumerateArray().Select(l => l.GetProperty("seq").GetInt64()), Is.EqualTo(new[] { 3_000_000_001L }), "after is read as the seq it names, never as the start");
    }

    [Test]
    public async Task A_page_cut_by_its_limit_is_never_complete_though_the_run_is()
    {
        await Report(new { Order = _order, Chunks = Enumerable.Range(0, 5).Select(i => Chunk(i, $"line {i}\n", last: i == 4)).ToArray() });

        var first = await Testbed.Json(await Logs(_agent, _renter, "&limit=2"));
        Assert.That((first.GetProperty("lines").GetArrayLength(), first.GetProperty("complete").GetBoolean()), Is.EqualTo((2, false)), "three lines after it");
        var full = await Testbed.Json(await Logs(_agent, _renter, "&after=2&limit=2"));
        Assert.That((full.GetProperty("lines").GetArrayLength(), full.GetProperty("complete").GetBoolean()), Is.EqualTo((2, false)), "a full page may have more after it");
        var end = await Testbed.Json(await Logs(_agent, _renter, "&after=4&limit=2"));
        Assert.That((end.GetProperty("lines").GetArrayLength(), end.GetProperty("complete").GetBoolean()), Is.EqualTo((0, true)), "short of its limit: the end");
        var tail = await Testbed.Json(await Logs(_agent, _renter, "&from=end&limit=2"));
        Assert.That(tail.GetProperty("complete").GetBoolean(), Is.True, "a tail reaches the end");
    }

    [Test]
    public async Task Another_account_the_nodes_operator_among_them_is_told_there_is_no_such_order()
    {
        await Report(new { Order = _order, Chunks = new[] { Chunk(0, "secret\n") } });
        using var operatorAgent = _factory.WithKey(await Testbed.KeyFor(_factory, _operator));
        foreach (var query in new[] { "get-job-logs", "get-job-stats" })
        {
            var answer = await operatorAgent.GetAsync($"/api/best/tenants/{_operator}/queries/{query}?order={_order}");
            Assert.That(answer.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), query);
            Assert.That(await answer.Content.ReadAsStringAsync(), Does.Contain("ORDER_NOT_FOUND").And.Not.Contain("secret"));
        }
        var nobody = await _agent.GetAsync($"/api/best/tenants/{_renter}/queries/get-job-logs?order={Guid.NewGuid()}");
        Assert.That(nobody.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "as for an order that does not exist");
    }

    [Test]
    public async Task A_follow_is_held_until_lines_land_and_answers_at_its_wait_with_none()
    {
        var follow = Logs(_agent, _renter, "&wait_seconds=5");
        await Task.Delay(200);
        Assert.That(follow.IsCompleted, Is.False, "nothing yet: held");
        await Report(new { Order = _order, Chunks = new[] { Chunk(0, "step 1\n") } });
        var answered = await follow.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.That((await Testbed.Json(answered)).GetProperty("lines").GetArrayLength(), Is.EqualTo(1));

        var started = DateTime.UtcNow;
        var quiet = await Testbed.Json(await Logs(_agent, _renter, "&after=0&wait_seconds=1"));
        Assert.That(quiet.GetProperty("lines").GetArrayLength(), Is.Zero);
        Assert.That(quiet.GetProperty("next").GetInt64(), Is.Zero, "the same cursor again");
        Assert.That(DateTime.UtcNow - started, Is.GreaterThanOrEqualTo(TimeSpan.FromMilliseconds(900)));
        Assert.That((await Logs(_agent, _renter, "&wait_seconds=26")).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "25 seconds at most");
    }

    [Test]
    public async Task Logs_are_refused_for_an_order_not_on_this_node_one_ended_past_the_window_and_past_the_reports_bound()
    {
        var elsewhere = Guid.NewGuid().ToString();
        await _agent.PostAsync($"/api/best/tenants/{_renter}/commands", Testbed.Envelope("run-job", "RunJob", new { CorrelationId = elsewhere, TenantId = _renter, Model = Testbed.OwnModel, Image = "x" }));
        var notHere = await Report(new { Order = _order, Chunks = new[] { Chunk(0, "a") } }, new { Order = elsewhere, Chunks = new[] { Chunk(0, "b") } });
        Assert.That(notHere.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await notHere.Content.ReadAsStringAsync(), Does.Contain(elsewhere));
        Assert.That(_factory.Telemetry.Published, Is.Empty, "all or nothing");

        var tooMuch = await Report(new { Order = _order, Chunks = Enumerable.Range(0, 5).Select(i => Chunk(i, new string('x', 60_000))).ToArray() });
        Assert.That(tooMuch.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await tooMuch.Content.ReadAsStringAsync(), Does.Contain("262144"));

        _factory.Market.End(_order, OrderOutcomes.Finished, "exited 0");
        Assert.That((await Report(new { Order = _order, Chunks = new[] { Chunk(0, "late but in time") } })).StatusCode, Is.EqualTo(HttpStatusCode.Created), "read before the end, sent just after");
        _factory.Market.Order(_order)!.EndedAt = DateTime.UtcNow.AddMinutes(-6);
        var closed = await Report(new { Order = _order, Chunks = new[] { Chunk(1, "too late") } });
        Assert.That(closed.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await closed.Content.ReadAsStringAsync(), Does.Contain("closed"));

        var page = await Testbed.Json(await Logs(_agent, _renter));
        Assert.That(page.GetProperty("complete").GetBoolean(), Is.True, "no more can come");
        Assert.That(page.GetProperty("kept_until").GetDateTime(), Is.EqualTo(_factory.Market.Order(_order)!.PlacedAt!.Value.AddDays(7)).Within(TimeSpan.FromSeconds(1)), "counted from when they were written, not from the end");
        Assert.That(page.GetProperty("let_go").GetBoolean(), Is.False, "its lines are still kept");

        _factory.Market.Order(_order)!.EndedAt = DateTime.UtcNow.AddDays(-7).AddMinutes(-6);
        _factory.Market.Order(_order)!.StartedAt = null;
        var neverRan = await Testbed.Json(await Logs(_agent, _renter));
        Assert.That(neverRan.GetProperty("let_go").GetBoolean(), Is.False, "an order that never started wrote nothing to let go");
        _factory.Market.Order(_order)!.StartedAt = DateTime.UtcNow.AddDays(-7).AddMinutes(-30);
        var gone = await Testbed.Json(await Logs(_agent, _renter));
        Assert.That(gone.GetProperty("let_go").GetBoolean(), Is.True, "every line past its days: an empty answer means let go, not that it wrote none (Windlet.Ui#273)");
    }

    [Test]
    public async Task A_node_key_sends_logs_and_reads_none()
    {
        var catalogue = (await Testbed.Json(await _node.GetAsync($"/api/best/tenants/{_operator}/commands"))).GetProperty("commands").EnumerateArray().Select(c => c.GetProperty("schema").GetString());
        Assert.That(catalogue, Does.Contain("report-logs"));
        var queries = (await Testbed.Json(await _node.GetAsync($"/api/best/tenants/{_operator}/queries"))).GetProperty("queries").EnumerateArray().Select(q => q.GetProperty("schema").GetString());
        Assert.That(queries, Does.Not.Contain("get-job-logs").And.Not.Contain("get-job-stats"), "an account's reads, not the node's");
    }

    [Test]
    public async Task The_stats_are_the_devices_readings_over_the_run_with_the_seconds_billed_and_never_name_the_device()
    {
        var order = _factory.Market.Order(_order)!;
        var started = DateTime.UtcNow.AddMinutes(-10);
        order.StartedAt = started;
        order.Phase = OrderPhases.Running;
        _factory.Telemetry.Readings = new DeviceReadings(120, new Spread(81.5, 99), new Spread(20e9, 30e9), 48e9, new Spread(250, 300), 71, 54000, 5,
            [new DevicePoint(started, 80, 20e9, 250, 70), new DevicePoint(started.AddSeconds(5), 83, 21e9, 260, 71)]);

        var stats = await Testbed.Json(await _agent.GetAsync($"/api/best/tenants/{_renter}/queries/get-job-stats?order={_order}&points=60"));
        Assert.Multiple(() =>
        {
            var asked = _factory.Telemetry.Asked.Single();
            Assert.That((asked.NodeId, asked.Device, asked.Points), Is.EqualTo((_factory.Market.Node(_operator, _nodeName)!.Id, "gpu-0", 60)), "the device that held the order");
            Assert.That(asked.From, Is.EqualTo(started));
            Assert.That(asked.To, Is.EqualTo(DateTime.UtcNow).Within(TimeSpan.FromSeconds(5)), "a running one up to now");
            Assert.That(stats.GetProperty("run_seconds").GetDouble(), Is.EqualTo(600).Within(5));
            Assert.That(stats.GetProperty("billed_seconds").GetDouble(), Is.EqualTo(stats.GetProperty("run_seconds").GetDouble()));
            Assert.That(stats.GetProperty("cost").GetDouble(), Is.EqualTo(stats.GetProperty("billed_seconds").GetDouble() * order.PricePerSecond).Within(0.001));
            Assert.That(stats.GetProperty("readings_kept").GetInt64(), Is.EqualTo(120));
            Assert.That(stats.GetProperty("summary").GetProperty("utilisation_pct").GetProperty("max").GetDouble(), Is.EqualTo(99));
            Assert.That(stats.GetProperty("summary").GetProperty("energy_j").GetDouble(), Is.EqualTo(54000));
            Assert.That(stats.GetProperty("series").EnumerateArray().Select(p => p.GetProperty("utilisation_pct").GetDouble()), Is.EqualTo(new[] { 80d, 83d }));
            Assert.That(stats.GetProperty("order").GetProperty("phase").GetString(), Is.EqualTo("running"));
            Assert.That(stats.ToString(), Does.Not.Contain("gpu-0").And.Not.Contain(_nodeName));
        });
    }

    [Test]
    public async Task A_job_not_started_has_no_readings_and_costs_nothing_and_a_store_that_does_not_answer_is_unavailable()
    {
        var stats = await Testbed.Json(await _agent.GetAsync($"/api/best/tenants/{_renter}/queries/get-job-stats?order={_order}"));
        Assert.That((stats.GetProperty("run_seconds").GetDouble(), stats.GetProperty("cost").GetDouble(), stats.GetProperty("readings_kept").GetInt64()), Is.EqualTo((0d, 0d, 0L)));
        Assert.That(stats.GetProperty("series").GetArrayLength(), Is.Zero);
        Assert.That(_factory.Telemetry.Asked, Is.Empty, "nothing to read before it starts");

        _factory.Telemetry.Readable = false;
        Assert.That((await Logs(_agent, _renter)).StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable));
    }
}
