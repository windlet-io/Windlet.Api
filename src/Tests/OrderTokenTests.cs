using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Windlet.Api.Auth;
using Windlet.Api.Middleware;
using Windlet.Services.Platform;

namespace Windlet.Tests;

[TestFixture]
public class OrderTokenTests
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

    private async Task<long> DiskOfSmall() =>
        (await Testbed.Json(await _agent.GetAsync($"/api/best/tenants/{_renter}/queries/get-menu"))).GetProperty("sizes").EnumerateArray()
            .Single(s => s.GetProperty("name").GetString() == "small").GetProperty("disk_bytes").GetInt64();

    private async Task Restart(string setting, string value)
    {
        _agent.Dispose();
        _factory.Dispose();
        _factory = new WindletServerFactory();
        _factory.Settings[setting] = value;
        _renterKey = await Testbed.KeyFor(_factory, _renter);
        _agent = _factory.WithKey(_renterKey);
    }

    private async Task<(string Order, string NodeId, Func<string, object, Task> Tell)> Running(string tenant, HttpClient orderer, string name = "ports")
    {
        var (key, node, _) = await Testbed.NodeKeyFor(_factory, _operator, name);
        using (var peer = _factory.WithKey(key))
        {
            var read = await peer.PostAsync($"/api/best/tenants/{_operator}/commands", Testbed.Envelope("report-readings", "ReportReadings",
                new { TenantId = _operator, Node = node, Driver = "580.95", Contract = 2, Devices = new[] { A100 }, HostMemoryBytes = 200L * 1024 * 1024 * 1024, JobPort = true }));
            Assert.That(read.StatusCode, Is.EqualTo(HttpStatusCode.Created), await read.Content.ReadAsStringAsync());
        }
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

    private static Task<HttpResponseMessage> Issue(HttpClient client, string tenant, string order) =>
        client.PostAsync($"/api/best/tenants/{tenant}/commands", Testbed.Envelope("issue-order-token", "IssueOrderToken", new { CorrelationId = Guid.NewGuid().ToString(), Order = order }));

    private static async Task<(string Token, DateTimeOffset ExpiresAt)> Issued(HttpClient client, string tenant, string order)
    {
        var sent = await Issue(client, tenant, order);
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), await sent.Content.ReadAsStringAsync());
        var answer = (await Testbed.Json(sent)).GetProperty("answer");
        return (answer.GetProperty("token").GetString()!, DateTimeOffset.Parse(answer.GetProperty("expires_at").GetString()!));
    }

    private Task<HttpResponseMessage> RouteByToken(string order, string token, string more = "")
    {
        var asked = new HttpRequestMessage(HttpMethod.Get, $"{Lane}/queries/get-gateway-route?order={order}{more}");
        asked.Headers.Add(Windlet.Services.QueryEndpoint.OrderTokenHeader, token);
        return _factory.AsPlatform().SendAsync(asked);
    }

    private Task<HttpResponseMessage> RouteByKey(string order, string key) =>
        _factory.AsPlatform().GetAsync($"{Lane}/queries/get-gateway-route?order={order}&key_hash={Keys.Sha256Hex(key)}");

    [Test]
    public async Task A_signed_in_person_gets_a_token_that_routes_its_running_order_as_its_key_does()
    {
        var (order, nodeId, _) = await Running(_renter, _agent);
        using var session = _factory.WithSession(_renter);

        var sent = await Issue(session, _renter, order);
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), await sent.Content.ReadAsStringAsync());
        var answer = (await Testbed.Json(sent)).GetProperty("answer");
        Assert.That(answer.EnumerateObject().Select(p => p.Name), Is.EquivalentTo(new[] { "token", "expires_at" }));
        var token = answer.GetProperty("token").GetString()!;
        Assert.That(token, Does.StartWith("wot_").And.Match(OrderTokens.Pattern));

        var byToken = await RouteByToken(order, token);
        Assert.That(byToken.StatusCode, Is.EqualTo(HttpStatusCode.OK), await byToken.Content.ReadAsStringAsync());
        var byKey = await RouteByKey(order, _renterKey);
        var route = await Testbed.Json(byToken);
        var keyRoute = await Testbed.Json(byKey);
        Assert.That((route.GetProperty("order").GetString(), route.GetProperty("node").GetString()), Is.EqualTo((order, nodeId)));
        Assert.That((route.GetProperty("order").GetString(), route.GetProperty("node").GetString(), route.GetProperty("relay_gib").GetInt64()),
            Is.EqualTo((keyRoute.GetProperty("order").GetString(), keyRoute.GetProperty("node").GetString(), keyRoute.GetProperty("relay_gib").GetInt64())));
        Assert.That(route.GetProperty("token_seconds_left").GetInt64(), Is.InRange(290, 300), "so the gateway remembers the yes no longer than the token lasts");
        Assert.That(keyRoute.TryGetProperty("token_seconds_left", out _), Is.False, "a key has no expiry");
    }

    [Test]
    public async Task An_accounts_key_gets_one_and_it_lasts_the_setting_from_now()
    {
        var (order, _, _) = await Running(_renter, _agent);
        var before = DateTimeOffset.UtcNow;
        var (token, expires) = await Issued(_agent, _renter, order);
        Assert.That(expires, Is.EqualTo(before.AddSeconds(300)).Within(TimeSpan.FromSeconds(5)));
        Assert.That(OrderTokens.TryRead(token, WindletServerFactory.TokenSecret, expires.AddSeconds(-1), out _, out var named), Is.True);
        Assert.That(named, Is.EqualTo(order));
        Assert.That(OrderTokens.TryRead(token, WindletServerFactory.TokenSecret, expires, out _, out _), Is.False, "not at expires_at");
        Assert.That(OrderTokens.TryRead(token, WindletServerFactory.TokenSecret, expires.AddSeconds(-0.5), out _, out _, out var left), Is.True);
        Assert.That(left, Is.EqualTo(0), "half a second is no whole second left, so the gateway remembers nothing past expires_at");
        Assert.That(OrderTokens.TryRead(token, WindletServerFactory.TokenSecret, expires.AddSeconds(-90.5), out _, out _, out left) ? left : -1, Is.EqualTo(90));
    }

    [Test]
    public async Task Its_lifetime_is_the_platforms_setting_which_takes_a_minute_to_an_hour()
    {
        using var admin = _factory.WithAdminSession(Guid.NewGuid().ToString());
        Task<HttpResponseMessage> Set(long seconds) => admin.PostAsync($"{Lane}/commands",
            Testbed.Envelope("set-platform-setting", "SetPlatformSetting", new { Name = PlatformSettings.JobsOrderTokenSeconds, Value = seconds }));
        foreach (var refused in new long[] { -5, 0, 59, 3601, 3_000_000 })
        {
            var no = await Set(refused);
            Assert.That(no.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), $"{refused}");
            Assert.That(await no.Content.ReadAsStringAsync(), Does.Contain("between 60 and 3600"));
        }
        Assert.That((await Set(60)).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        var (order, _, _) = await Running(_renter, _agent);
        var before = DateTimeOffset.UtcNow;
        var (_, expires) = await Issued(_agent, _renter, order);
        Assert.That(expires, Is.EqualTo(before.AddSeconds(60)).Within(TimeSpan.FromSeconds(5)));
    }

    [Test]
    public async Task An_order_with_no_port_is_refused_by_name_since_no_token_could_reach_it()
    {
        var order = Guid.NewGuid().ToString();
        var sent = await _agent.PostAsync($"/api/best/tenants/{_renter}/commands", Testbed.Envelope("run-job", "RunJob",
            new { CorrelationId = order, Size = "small", Image = "ollama/ollama", DeadlineSeconds = 600, DiskBytes = await DiskOfSmall() }));
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), await sent.Content.ReadAsStringAsync());

        var refused = await Issue(_agent, _renter, order);
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.Conflict));
        var said = await refused.Content.ReadAsStringAsync();
        Assert.That(said, Does.Contain("Order").And.Contain("Port").And.Not.Contain("wot_"));
    }

    [Test]
    public async Task A_queued_order_has_one_and_it_routes_only_once_the_order_runs()
    {
        var order = Guid.NewGuid().ToString();
        var sent = await _agent.PostAsync($"/api/best/tenants/{_renter}/commands", Testbed.Envelope("run-job", "RunJob",
            new { CorrelationId = order, Size = "small", Image = "ollama/ollama", DeadlineSeconds = 600, Port = 11434, DiskBytes = await DiskOfSmall() }));
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), await sent.Content.ReadAsStringAsync());

        var (token, _) = await Issued(_agent, _renter, order);
        Assert.That((await RouteByToken(order, token)).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    [Test]
    public async Task A_missing_order_another_accounts_and_an_ended_one_are_refused_alike_in_the_same_words()
    {
        var (order, _, tell) = await Running(_renter, _agent);
        var strangerId = Guid.NewGuid().ToString();
        using var stranger = _factory.WithKey(await Testbed.KeyFor(_factory, strangerId));

        var missing = await Issue(_agent, _renter, Guid.NewGuid().ToString());
        var anothers = await Issue(stranger, strangerId, order);
        await tell("JobFinished", new { job = order, order, peer = "ports", exit_code = 0 });
        var ended = await Issue(_agent, _renter, order);

        var said = new List<string>();
        foreach (var refused in new[] { missing, anothers, ended })
        {
            Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), await refused.Content.ReadAsStringAsync());
            var error = await Testbed.Json(refused);
            said.Add(error.GetRawText());
        }
        Assert.That(said.Distinct().Count(), Is.EqualTo(1), "a stranger learns nothing of which orders exist");
        Assert.That(said[0], Does.Contain(OrderTokenCommands.NothingHere));
    }

    [Test]
    public async Task Another_accounts_route_is_not_the_callers_to_send_on()
    {
        var (order, _, _) = await Running(_renter, _agent);
        using var stranger = _factory.WithKey(await Testbed.KeyFor(_factory, Guid.NewGuid().ToString()));
        var sent = await Issue(stranger, _renter, order);
        Assert.That(sent.IsSuccessStatusCode, Is.False);
    }

    [Test]
    public async Task A_person_in_the_workspace_gets_one_for_its_order_and_a_stranger_does_not()
    {
        const string memberEmail = "member@example.test";
        var memberId = Guid.NewGuid().ToString();
        var memberKey = await Testbed.KeyFor(_factory, memberId);
        _factory.Accounting.SetEmail(memberId, memberEmail);
        using var member = _factory.WithKey(memberKey);
        var created = await _agent.PostAsync($"/api/best/tenants/{_renter}/commands", Testbed.Envelope("create-workspace", "CreateWorkspace", new { TenantId = _renter, Name = "Acme" }));
        Assert.That(created.StatusCode, Is.EqualTo(HttpStatusCode.Created), await created.Content.ReadAsStringAsync());
        var workspace = (await Testbed.Json(created)).GetProperty("id").GetString()!;
        var invited = await _agent.PostAsync($"/api/best/tenants/{workspace}/commands", Testbed.Envelope("invite-member", "InviteMember", new { TenantId = workspace, Email = memberEmail }));
        Assert.That(invited.StatusCode, Is.EqualTo(HttpStatusCode.Created), await invited.Content.ReadAsStringAsync());
        var invitation = (await Testbed.Json(await _agent.GetAsync($"/api/best/tenants/{workspace}/queries/list-workspace-members")))
            .GetProperty("invitations").EnumerateArray().Single().GetProperty("invitation_id").GetString()!;
        var accepted = await member.PostAsync($"/api/best/tenants/{memberId}/commands", Testbed.Envelope("accept-invitation", "AcceptInvitation", new { TenantId = memberId, InvitationId = invitation }));
        Assert.That(accepted.StatusCode, Is.EqualTo(HttpStatusCode.Created), await accepted.Content.ReadAsStringAsync());

        var (order, _, _) = await Running(workspace, _agent);
        var (token, _) = await Issued(member, workspace, order);
        Assert.That((await RouteByToken(order, token)).StatusCode, Is.EqualTo(HttpStatusCode.OK));

        var onOwn = await Issue(member, memberId, order);
        Assert.That(onOwn.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "the workspace's order is asked for on the workspace's route");
        using var stranger = _factory.WithKey(await Testbed.KeyFor(_factory, Guid.NewGuid().ToString()));
        Assert.That((await Issue(stranger, workspace, order)).IsSuccessStatusCode, Is.False);
    }

    [Test]
    public async Task A_token_routes_only_its_own_order_while_it_runs()
    {
        var (order, _, tell) = await Running(_renter, _agent);
        var (other, _, _) = await Running(_renter, _agent, "ports-b");
        var (token, _) = await Issued(_agent, _renter, order);

        Assert.That((await RouteByToken(other, token)).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That((await RouteByToken(order, token)).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        await tell("JobFinished", new { job = order, order, peer = "ports", exit_code = 0 });
        Assert.That((await RouteByToken(order, token)).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    [Test]
    public async Task An_expired_a_forged_or_another_accounts_token_does_not_route()
    {
        var (order, _, _) = await Running(_renter, _agent);
        var now = DateTimeOffset.UtcNow;

        var expired = OrderTokens.Issue(_renter, order, now.AddSeconds(-1), WindletServerFactory.TokenSecret);
        var forged = OrderTokens.Issue(_renter, order, now.AddMinutes(5), "another-secret");
        var anothers = OrderTokens.Issue(Guid.NewGuid().ToString(), order, now.AddMinutes(5), WindletServerFactory.TokenSecret);
        var good = OrderTokens.Issue(_renter, order, now.AddMinutes(5), WindletServerFactory.TokenSecret);
        var tampered = good[..^2] + (good[^2] == 'A' ? "B" : "A") + good[^1];

        foreach (var token in new[] { expired, forged, anothers, tampered })
            Assert.That((await RouteByToken(order, token)).StatusCode, Is.EqualTo(HttpStatusCode.NotFound), token);
        Assert.That((await RouteByToken(order, good)).StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    [Test]
    public async Task A_key_never_reads_as_a_token_nor_a_token_as_a_key()
    {
        var (order, _, _) = await Running(_renter, _agent);
        var (token, _) = await Issued(_agent, _renter, order);

        Assert.That((await RouteByKey(order, token)).StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "a token's hash is no key's");
        Assert.That((await RouteByToken(order, _renterKey)).IsSuccessStatusCode, Is.False, "a key is no token");
        Assert.That((await RouteByToken(order, "wot_" + _renterKey + "." + _renterKey)).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        var both = await RouteByToken(order, token, $"&key_hash={Keys.Sha256Hex(_renterKey)}");
        Assert.That(both.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "one or the other");
        foreach (var asked in new[] { order, Guid.NewGuid().ToString() })
        {
            var neither = await _factory.AsPlatform().GetAsync($"{Lane}/queries/get-gateway-route?order={asked}");
            Assert.That(neither.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "one of them, whether or not the order runs");
        }
        var twice = new HttpRequestMessage(HttpMethod.Get, $"{Lane}/queries/get-gateway-route?order={order}&key_hash={Keys.Sha256Hex(_renterKey)}");
        twice.Headers.Add(Windlet.Services.QueryEndpoint.OrderTokenHeader, new[] { token, token });
        Assert.That((await _factory.AsPlatform().SendAsync(twice)).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "a header sent twice is still a token sent");
        var twiceAlone = new HttpRequestMessage(HttpMethod.Get, $"{Lane}/queries/get-gateway-route?order={order}");
        twiceAlone.Headers.Add(Windlet.Services.QueryEndpoint.OrderTokenHeader, new[] { token, token });
        Assert.That((await _factory.AsPlatform().SendAsync(twiceAlone)).StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "two tokens are no token");
    }

    [Test]
    public async Task A_token_is_taken_from_its_header_and_never_from_the_address()
    {
        var (order, _, _) = await Running(_renter, _agent);
        var (token, _) = await Issued(_agent, _renter, order);

        Assert.That((await RouteByToken(order, token)).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        foreach (var inTheAddress in new[] { $"&token={Uri.EscapeDataString(token)}", $"&%24order_token={Uri.EscapeDataString(token)}" })
        {
            var asked = await _factory.AsPlatform().GetAsync($"{Lane}/queries/get-gateway-route?order={order}{inTheAddress}");
            Assert.That(asked.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), inTheAddress);
        }
    }

    [Test]
    public void A_token_put_in_an_address_by_mistake_is_still_never_logged()
    {
        Assert.That(RequestLoggingMiddleware.SafeQuery("?order=abc&token=wot_abc.def"), Is.EqualTo("?order=abc&token=[REDACTED]"));
        Assert.That(RequestLoggingMiddleware.SafeQuery("?token=wot_abc.def&order=abc"), Is.EqualTo("?token=[REDACTED]&order=abc"));
        Assert.That(RequestLoggingMiddleware.SafeQuery("?access_token=bt1.abc"), Is.EqualTo("?access_token=[REDACTED]"));
        Assert.That(RequestLoggingMiddleware.SafeQuery("?page_token=next&order=abc"), Is.EqualTo("?page_token=next&order=abc"));
        foreach (var name in new[] { "order_token", "$order_token", "%24order_token", "%24ORDER_TOKEN", "x-order-token", "X-Order-Token" })
            Assert.That(RequestLoggingMiddleware.SafeQuery($"?order=abc&{name}=secret1"), Is.EqualTo($"?order=abc&{name}=[REDACTED]"), name);
        Assert.That(RequestLoggingMiddleware.SafeQuery("?order=abc&whatever=wot_abc.def"), Is.EqualTo("?order=abc&whatever=[REDACTED]"), "a value that reads as an order token, under any name");
    }

    [Test]
    public void An_order_token_and_a_read_token_never_read_as_each_other()
    {
        var now = DateTimeOffset.UtcNow;
        var read = BestAccessToken.Issue("account", TimeSpan.FromMinutes(5), WindletServerFactory.TokenSecret, now);
        var order = OrderTokens.Issue("account", "order", now.AddMinutes(5), WindletServerFactory.TokenSecret);

        Assert.That(OrderTokens.TryRead(OrderTokens.Prefix + read[BestAccessToken.Prefix.Length..], WindletServerFactory.TokenSecret, now, out _, out _), Is.False);
        Assert.That(BestAccessToken.TryValidate(BestAccessToken.Prefix + order[OrderTokens.Prefix.Length..], WindletServerFactory.TokenSecret, now, out _), Is.False);
        Assert.That(OrderTokens.TryRead(read, WindletServerFactory.TokenSecret, now, out _, out _), Is.False);
        Assert.That(BestAccessToken.TryValidate(order, WindletServerFactory.TokenSecret, now, out _), Is.False);
    }

    [Test]
    public async Task An_order_token_opens_nothing_on_the_platform()
    {
        var (order, _, _) = await Running(_renter, _agent);
        var (token, _) = await Issued(_agent, _renter, order);
        using var bearer = _factory.CreateClient();
        bearer.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var keyed = _factory.WithKey(token);

        foreach (var client in new[] { bearer, keyed })
        {
            Assert.That((await client.GetAsync($"/api/best/tenants/{_renter}/queries/get-orders")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
            Assert.That((await Issue(client, _renter, order)).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        }
    }

    [Test]
    public async Task A_host_with_no_signing_secret_offers_no_order_token()
    {
        await Restart("BestAuth:TokenSigningSecret", "");
        var commands = (await Testbed.Json(await _agent.GetAsync($"/api/best/tenants/{_renter}/commands"))).GetProperty("commands").EnumerateArray().Select(c => c.GetProperty("schema").GetString()).ToArray();
        Assert.That(commands, Does.Not.Contain("issue-order-token"));
        Assert.That(commands, Does.Contain("run-job"));
    }

    [Test]
    public async Task Serving_a_model_says_how_a_server_calls_it_without_the_accounts_key()
    {
        var recipe = await Testbed.Json(await _agent.GetAsync($"/api/best/tenants/{_renter}/workflows/io.windlet.workflows.serve-a-model"));
        var told = recipe.GetProperty("steps").EnumerateArray()
            .Where(step => !(step.TryGetProperty("optional", out var optional) && optional.GetBoolean()))
            .Select(step => step.GetProperty("guidance").GetString()!).Single(guidance => guidance.Contains("issue-order-token"));
        Assert.That(told, Does.Contain("never to a browser").And.Contain("the signed-in person's session or a key of the account it keeps to itself"),
            "in a step every agent reads, and it says what the server sends the command with");
        var runJob = await (await _agent.GetAsync($"/api/best/tenants/{_renter}/commands/run-job/1.0")).Content.ReadAsStringAsync();
        Assert.That(runJob, Does.Contain("issue-order-token"));
        var manifest = await (await _factory.CreateClient().GetAsync($"/.well-known/best/{_renter}")).Content.ReadAsStringAsync();
        Assert.That(manifest, Does.Contain("a short-lived token that reaches one order's port"));
    }

    [Test]
    public void Its_schema_is_the_accounts_sent_by_its_key_or_its_person()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(Testbed.SchemasDir(), "issue-order-token", "1.0", "schema.json")));
        var root = doc.RootElement;
        Assert.That(root.GetProperty("x-scope").GetString(), Is.EqualTo("tenant"));
        Assert.That(root.TryGetProperty("x-sender", out _), Is.False);
        Assert.That(root.GetProperty("required").EnumerateArray().Select(r => r.GetString()), Is.EquivalentTo(new[] { "CorrelationId", "Order" }));
    }
}
