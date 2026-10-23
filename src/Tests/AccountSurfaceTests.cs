using System.Net;
using System.Text.Json;

namespace Windlet.Tests;

/// <summary>
/// The authenticated space: the account's commands and queries answered from the in-memory platform, an order advancing
/// through its phases on the market's clock, and the event stream telling them with ids a reader resumes from.
/// </summary>
[TestFixture]
public class AccountSurfaceTests
{
    private WindletServerFactory _factory = null!;
    private string _account = null!;
    private HttpClient _agent = null!;

    [SetUp]
    public async Task SetUp()
    {
        _factory = new WindletServerFactory();
        _account = Guid.NewGuid().ToString();
        _agent = _factory.WithKey(await Testbed.KeyFor(_factory, _account));
    }

    [TearDown]
    public void TearDown()
    {
        _agent.Dispose();
        _factory.Dispose();
    }

    private string Surface => $"/api/best/tenants/{_account}";

    private async Task<string> Order(string size = "small", int? deadline = null, string image = "ghcr.io/example/train:1")
    {
        var id = Guid.NewGuid().ToString();
        var sent = await _agent.PostAsync($"{Surface}/commands",
            Testbed.Envelope("run-job", "RunJob", new { CorrelationId = id, TenantId = _account, Size = size, Image = image, Args = new[] { "--epochs", "1" }, DeadlineSeconds = deadline }));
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
    public async Task An_order_by_size_is_queued_placed_pulled_started_and_finished_on_the_stream_and_the_reads_follow()
    {
        var streaming = Testbed.ReadStreamAsync(_agent, $"{Surface}/events/stream", events => events.Any(e => e.Type() is "JobFinished"), TimeSpan.FromSeconds(10));
        await Task.Delay(150);
        var id = await Order();

        var live = await Testbed.Json(await _agent.GetAsync($"{Surface}/queries/get-workloads"));
        Assert.That(live.GetProperty("workloads").EnumerateArray().Select(w => w.GetProperty("order").GetString()), Does.Contain(id));

        var events = await streaming;
        var types = events.Where(e => e.Data.GetProperty("correlationid").GetString() == id).Select(e => e.Type()).ToList();
        Assert.That(types, Is.EqualTo(new[] { "JobQueued", "JobPlaced", "ImagePulling", "ImagePulled", "JobStarted", "JobFinished" }), string.Join(",", types));
        Assert.That(events.All(e => e.Id is { Length: > 0 }), Is.True, "every event carries its place in the stream");
        Assert.That(events.Select(e => long.Parse(e.Id!)), Is.Ordered.Ascending);
        var queued = events.First(e => e.Type() == "JobQueued").Data;
        Assert.That(queued.GetProperty("data").GetProperty("receipt").GetProperty("price_per_second").GetDouble(), Is.EqualTo(0.00004).Within(1e-9));
        Assert.That(queued.GetProperty("source").GetString(), Is.EqualTo("io.windlet.platform"));
        var placed = events.First(e => e.Type() == "JobPlaced").Data.GetProperty("data");
        Assert.That(placed.GetProperty("peer").GetString(), Is.EqualTo("windlet-sim"));
        Assert.That(placed.GetProperty("image").GetString(), Is.EqualTo("ghcr.io/example/train:1"));

        var order = await OrderView(id);
        Assert.That(order.GetProperty("phase").GetString(), Is.EqualTo("ended"));
        Assert.That(order.GetProperty("outcome").GetString(), Is.EqualTo("finished"));
        Assert.That(order.GetProperty("started_at").GetString(), Is.Not.Null);
        Assert.That(order.GetProperty("receipt").GetProperty("size").GetString(), Is.EqualTo("small"));
        Assert.That(order.GetRawText(), Does.Not.Contain("windlet-sim").And.Not.Contain("gpu-0"), "an account's order never names its node or device");

        var after = await Testbed.Json(await _agent.GetAsync($"{Surface}/queries/get-workloads"));
        Assert.That(after.GetProperty("workloads").GetArrayLength(), Is.EqualTo(0));

        var usage = await Testbed.Json(await _agent.GetAsync($"{Surface}/queries/get-usage"));
        var job = usage.GetProperty("jobs").EnumerateArray().Single(j => j.GetProperty("order").GetString() == id);
        Assert.That(job.GetProperty("seconds").GetDouble(), Is.GreaterThan(0.3));
        Assert.That(job.GetProperty("cost").GetDouble(), Is.GreaterThan(0));
        Assert.That(job.GetProperty("factor").GetDouble(), Is.EqualTo(1));
        Assert.That(job.GetProperty("intervals").GetArrayLength(), Is.EqualTo(1));
        Assert.That(usage.GetProperty("cap").GetProperty("spent").GetDouble(), Is.GreaterThan(0));

        var history = await Testbed.Json(await _agent.GetAsync($"{Surface}/events?correlationId={id}&limit=3"));
        Assert.That(history.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("type").GetString()), Is.EqualTo(new[] { "JobFinished", "JobStarted", "ImagePulled" }), "newest first");
    }

    [Test]
    public async Task A_running_order_is_stopped_by_its_client_and_a_deadline_stops_one_that_overruns()
    {
        var id = await Order();
        Assert.That(await Testbed.Eventually(async () => (await OrderView(id)).GetProperty("phase").GetString() == "running", TimeSpan.FromSeconds(5)), Is.True);
        var stopped = await _agent.PostAsync($"{Surface}/commands", Testbed.Envelope("stop-job", "StopJob", new { CorrelationId = id, TenantId = _account }));
        Assert.That(stopped.StatusCode, Is.EqualTo(HttpStatusCode.Created), await stopped.Content.ReadAsStringAsync());
        var order = await OrderView(id);
        Assert.That(order.GetProperty("outcome").GetString(), Is.EqualTo("stopped"));
        Assert.That(order.GetProperty("reason").GetString(), Is.EqualTo("stopped by its client"));
        var again = await _agent.PostAsync($"{Surface}/commands", Testbed.Envelope("stop-job", "StopJob", new { CorrelationId = id, TenantId = _account }));
        Assert.That(again.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "nothing left to stop");

        // A job that would run five seconds, bounded to one: stopped past its deadline.
        using var slow = new WindletServerFactory { Settings = { ["Fake:JobSeconds"] = "5" } };
        var account = Guid.NewGuid().ToString();
        using var agent = slow.WithKey(await Testbed.KeyFor(slow, account));
        var bounded = Guid.NewGuid().ToString();
        var sent = await agent.PostAsync($"/api/best/tenants/{account}/commands",
            Testbed.Envelope("run-job", "RunJob", new { CorrelationId = bounded, TenantId = account, Size = "small", Image = "x", DeadlineSeconds = 1 }));
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), await sent.Content.ReadAsStringAsync());
        async Task<JsonElement> View() => (await Testbed.Json(await agent.GetAsync($"/api/best/tenants/{account}/queries/get-orders"))).GetProperty("orders").EnumerateArray().Single();
        Assert.That(await Testbed.Eventually(async () => (await View()).GetProperty("phase").GetString() == "ended", TimeSpan.FromSeconds(8)), Is.True);
        var overrun = await View();
        Assert.That(overrun.GetProperty("outcome").GetString(), Is.EqualTo("stopped"));
        Assert.That(overrun.GetProperty("reason").GetString(), Does.Contain("deadline"));
    }

    [Test]
    public async Task The_stream_resumes_from_the_last_event_id_and_filters_by_correlation()
    {
        var first = await Order();
        Assert.That(await Testbed.Eventually(async () => (await OrderView(first)).GetProperty("phase").GetString() == "ended", TimeSpan.FromSeconds(8)), Is.True);
        var all = _factory.Events.All(_account);
        Assert.That(all, Has.Count.GreaterThanOrEqualTo(6));
        var middle = all[2].Id;

        var resumed = await Testbed.ReadStreamAsync(_agent, $"{Surface}/events/stream", events => events.Count >= all.Count - 3, TimeSpan.FromSeconds(3), lastEventId: middle.ToString());
        Assert.That(resumed.Select(e => long.Parse(e.Id!)), Is.EqualTo(all.Skip(3).Select(e => e.Id)), "everything after the id, nothing before");

        var second = await Order();
        var filtered = await Testbed.ReadStreamAsync(_agent, $"{Surface}/events/stream?correlationId={second}", events => events.Any(e => e.Type() == "JobFinished"), TimeSpan.FromSeconds(8), lastEventId: "0");
        Assert.That(filtered.Select(e => e.Data.GetProperty("correlationid").GetString()).Distinct().Single(), Is.EqualTo(second));

        var wrongType = await _agent.GetAsync($"{Surface}/events/stream?type=Nope");
        Assert.That(wrongType.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        var badId = new HttpRequestMessage(HttpMethod.Get, $"{Surface}/events/stream");
        badId.Headers.Add("Last-Event-ID", "abc");
        Assert.That((await _agent.SendAsync(badId)).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
    }

    [Test]
    public async Task Refusals_say_what_to_do_in_the_BEST_error_shape()
    {
        var unknownSize = await _agent.PostAsync($"{Surface}/commands",
            Testbed.Envelope("run-job", "RunJob", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = _account, Size = "huge", Image = "x" }));
        Assert.That(unknownSize.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        var error = (await Testbed.Json(unknownSize)).GetProperty("error");
        Assert.That(error.GetProperty("code").GetString(), Is.EqualTo("INVALID_PAYLOAD"));
        Assert.That(error.GetProperty("message").GetString(), Does.Contain("small, medium, large, xlarge"));

        var invalid = await _agent.PostAsync($"{Surface}/commands",
            Testbed.Envelope("run-job", "RunJob", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = _account, Size = "small" }));
        Assert.That(invalid.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "Image is required by the schema");
        Assert.That((await Testbed.Json(invalid)).GetProperty("error").GetProperty("message").GetString(), Does.Contain("Image"));

        var notMine = await _agent.PostAsync($"{Surface}/commands", Testbed.Envelope("stop-job", "StopJob", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = _account }));
        Assert.That(notMine.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));

        using var nobody = _factory.CreateClient();
        Assert.That((await nobody.GetAsync($"{Surface}/queries/get-orders")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That((await nobody.GetAsync($"{Surface}/events/stream")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }
}
