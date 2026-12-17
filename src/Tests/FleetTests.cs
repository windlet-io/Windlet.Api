using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Windlet.Api.Middleware;
using Windlet.Bus.RabbitMq;
using Windlet.Contracts.Model.Platform;
using Windlet.Services.Platform;

namespace Windlet.Tests;

/// <summary>
/// The fleet (Windlet.Ui#29): an administrator onboards a node and is answered its machine's startup script once; the machine claims
/// the onboarding with the script's token and the hash of a key it made, and that key opens the fleet's node lane. Nothing is
/// placed on the node until the administrator opens it; closed, it takes no order, and retired, its key opens nothing.
/// </summary>
[TestFixture]
public class FleetTests
{
    private const string Lane = "/api/best/tenants/platform-001";
    private const string Fleet = "fleet-001";
    private WindletServerFactory _factory = null!;
    private HttpClient _admin = null!;

    private static readonly object A100 = new
    {
        id = "GPU-0", vendor = "nvidia", name = "NVIDIA A100 80GB PCIe",
        memory = new { total_bytes = 80L * 1024 * 1024 * 1024, free_bytes = 80L * 1024 * 1024 * 1024 },
        compute = new[] { new { api = "cuda", version = "13.0" } },
        slicing = "none", isolation = "user-namespace", availability = new { state = "free" }
    };

    [SetUp]
    public void SetUp()
    {
        var subject = Guid.NewGuid().ToString();
        _factory = new WindletServerFactory();
        _admin = _factory.WithAdminSession(subject);
    }

    [TearDown]
    public void TearDown()
    {
        _admin.Dispose();
        _factory.Dispose();
    }

    private Task<HttpResponseMessage> Admin(string schema, string type, object data) => _admin.PostAsync($"{Lane}/commands", Testbed.Envelope(schema, type, data));

    private async Task<JsonElement> Onboard(string name = "verda-a100-1")
    {
        var sent = await Admin("onboard-node", "OnboardNode", new { Name = name });
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), await sent.Content.ReadAsStringAsync());
        return (await Testbed.Json(sent)).GetProperty("answer");
    }

    private static string TokenIn(JsonElement answer) =>
        Regex.Match(answer.GetProperty("startup_script").GetString()!, "WINDLET_NODE_MEMBER_ONBOARDING_TOKEN=(\\S+)").Groups[1].Value;

    private Task<HttpResponseMessage> Claim(string token, string key, string node = "verda-a100-1", string account = Fleet) =>
        _factory.CreateClient().PostAsJsonAsync(NodeOnboarding.ClaimPath, new { account, node, token, key_hash = Keys.Sha256Hex(key) });

    private async Task<JsonElement> FleetNode(string name = "verda-a100-1")
    {
        var read = await _admin.GetAsync($"{Lane}/queries/get-fleet-node?node={name}");
        Assert.That(read.StatusCode, Is.EqualTo(HttpStatusCode.OK), await read.Content.ReadAsStringAsync());
        return (await Testbed.Json(read)).GetProperty("node");
    }

    private Task<HttpResponseMessage> Readings(HttpClient node, string name = "verda-a100-1") => node.PostAsync($"/api/best/tenants/{Fleet}/commands",
        Testbed.Envelope("report-readings", "ReportReadings", new { TenantId = Fleet, Node = name, Driver = "580.95", Devices = new[] { A100 }, HostMemoryBytes = 200L * 1024 * 1024 * 1024 }));

    /// <summary>Whether an account's own menu, the fleet's unless named, lists a card of its nodes on the market, up or not (Windlet.Ui#234: the menu is an account's own).</summary>
    private async Task<bool> Offered(string? account = null)
    {
        var menu = await Testbed.Json(await _factory.AsPlatform().GetAsync($"/api/best/tenants/{account ?? Fleet}/queries/get-menu"));
        return menu.GetProperty("own_models").GetArrayLength() > 0;
    }

    [Test]
    public async Task An_administrator_onboards_a_node_and_is_answered_its_startup_script_once_with_only_the_tokens_hash_kept()
    {
        var answer = await Onboard();
        var script = answer.GetProperty("startup_script").GetString()!;
        var token = TokenIn(answer);
        Assert.Multiple(() =>
        {
            Assert.That(answer.GetProperty("node").GetString(), Is.EqualTo("verda-a100-1"));
            Assert.That(script, Does.Contain("memory=$(( machine - 8 ))").And.Contain("echo \"WINDLET_NODE_MEMBER_JOB_MEMORY=$memory\"G >> /etc/windlet-node-member/env"), "a fleet machine's jobs share its memory less the reserve, not half");
            Assert.That(script, Does.Contain("WINDLET_NODE_MEMBER_ACCOUNT=fleet-001").And.Contain("WINDLET_NODE_MEMBER_NODE=verda-a100-1").And.Contain("WINDLET_NODE_MEMBER_DOOR=http://localhost").And.Contain("/etc/windlet-node-member/env").And.Contain("WINDLET_NODE_MEMBER_DATA=/var/lib/windlet-node-member").And.Contain($"WINDLET_NODE_MEMBER_RELEASES={NodeOnboarding.Releases}").And.Not.Match("WINDLET_(?!NODE_MEMBER)").And.Contain($"{NodeOnboarding.Installer} -o \"$installer\"").And.Contain("sh \"$installer\""), "a download that fails ends the script, never an empty install");
            Assert.That(answer.GetProperty("note").GetString(), Does.Contain(NodeOnboarding.Installer).And.Contain("NVIDIA"), "the note says what the machine needs and where the node comes from");
            Assert.That(File.ReadAllText(Path.Combine(Testbed.SrcDir(), "Api", "Schemas", "onboard-node", "1.0", "schema.json")), Does.Contain(NodeOnboarding.Installer), "the schema names the same installer");
            var said = new[] { File.ReadAllText(Path.Combine(Testbed.SrcDir(), "Api", "Schemas", "onboard-node", "1.0", "schema.json")), NodeOnboarding.Needs,
                File.ReadAllText(Path.Combine(Testbed.SrcDir(), "Api", "Services", "BestWorkflowCatalogue.cs")) };
            Assert.That(said, Has.None.Contains("24 GiB").And.None.Contains("24 GB"), "the memory a machine needs is answer.needs', never a fixed figure beside it (Windlet.Ui#205)");
            Assert.That(said[0], Does.Contain("memory_gib"));
            Assert.That(token, Has.Length.EqualTo(22));
            Assert.That(answer.TryGetProperty("access_token", out _), Is.False, "no credential: the machine makes its own key");
            Assert.That(DateTime.Parse(answer.GetProperty("expires_at").GetString()!).ToUniversalTime(), Is.EqualTo(DateTime.UtcNow.AddHours(1)).Within(TimeSpan.FromMinutes(1)));
        });
        var sent = _factory.Market.SentOf("onboard-node").Single();
        Assert.That((sent["TenantId"]!.GetValue<string>(), sent["TokenHash"]!.GetValue<string>()), Is.EqualTo((Fleet, Keys.Sha256Hex(token))));
        Assert.That(sent.ToJsonString(), Does.Not.Contain(token), "the token never leaves the edge");

        var node = await FleetNode();
        Assert.That((node.GetProperty("status").GetString(), node.GetProperty("account").GetString(), node.GetProperty("fleet").GetBoolean(), node.GetProperty("holds_key").GetBoolean()),
            Is.EqualTo(("onboarding", Fleet, true, false)));
        Assert.That(node.GetProperty("expires_at").ValueKind, Is.EqualTo(JsonValueKind.String));
        var fleet = await _admin.GetStringAsync($"{Lane}/queries/get-fleet");
        Assert.That(fleet, Does.Contain("verda-a100-1").And.Not.Contain(token).And.Not.Contain(Keys.Sha256Hex(token)));
    }

    [Test]
    public async Task The_machine_claims_its_onboarding_once_with_its_own_key_and_that_key_opens_the_fleets_node_lane()
    {
        var token = TokenIn(await Onboard());
        Assert.That((await Claim("not-the-token", "k")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That((await Claim(token, "own-key", account: "someone-else")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));

        var claimed = await Claim(token, "own-key");
        Assert.That(claimed.StatusCode, Is.EqualTo(HttpStatusCode.OK), await claimed.Content.ReadAsStringAsync());
        Assert.That((await Testbed.Json(claimed)).GetProperty("endpoint").GetString(), Does.EndWith("/api/best/tenants/fleet-001"));
        Assert.That(_factory.Market.SentOf("claim-onboarding").Single()["KeyHash"]!.GetValue<string>(), Is.EqualTo(Keys.Sha256Hex("own-key")));
        Assert.That((await Claim(token, "own-key")).StatusCode, Is.EqualTo(HttpStatusCode.OK), "the same claim again: the machine restarted before it heard");
        Assert.That((await Claim(token, "another-key")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), "a token works once");
        Assert.That(_factory.Market.SentOf("claim-onboarding"), Has.Count.EqualTo(1));

        using var node = _factory.WithKey("own-key");
        Assert.That((await Readings(node)).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        var commands = await Testbed.Json(await node.GetAsync($"/api/best/tenants/{Fleet}/commands"));
        Assert.That(commands.GetProperty("commands").EnumerateArray().Select(c => c.GetProperty("schema").GetString()), Is.EquivalentTo(new[] { "report-readings", "report-logs", "report-node-logs", "report-facts", "begin-job-output", "complete-job-output", "fail-job-output", "begin-job-landing", "complete-job-landing" }));
        Assert.That((await node.GetAsync($"/api/best/tenants/{Fleet}/events?limit=1")).StatusCode, Is.EqualTo(HttpStatusCode.OK), "the fleet's stream opens to its node");

        var shown = await FleetNode();
        Assert.That((shown.GetProperty("status").GetString(), shown.GetProperty("holds_key").GetBoolean(), shown.GetProperty("devices")[0].GetProperty("name").GetString()),
            Is.EqualTo(("onboarded", true, "NVIDIA A100 80GB PCIe")));
    }

    [Test]
    public async Task A_token_past_its_expiry_or_replaced_by_a_new_onboarding_is_refused()
    {
        var first = TokenIn(await Onboard());
        var second = TokenIn(await Onboard());
        Assert.That((await Claim(first, "k")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), "the new script replaced the old");

        _factory.Market.Node(Fleet, "verda-a100-1")!.ExpiresAt = DateTime.UtcNow.AddSeconds(-1);
        Assert.That((await Claim(second, "k")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That(_factory.Market.SentOf("claim-onboarding"), Is.Empty);
    }

    [Test]
    public async Task A_node_reaches_the_market_only_once_opened_leaves_it_closed_and_retired_its_key_opens_nothing()
    {
        Assert.That((await Claim(TokenIn(await Onboard()), "own-key")).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        using var node = _factory.WithKey("own-key");
        await Readings(node);
        Assert.That(await Offered(), Is.False, "onboarded, not opened: nothing reaches the market");
        var board = await _factory.AsPlatform().GetStringAsync($"/api/best/tenants/{Fleet}/queries/get-market-board");
        Assert.That(board, Does.Contain("\"status\":\"onboarded\""), "market-pm reads the status off the board");

        var opened = await Admin("open-node", "OpenNode", new { Node = "verda-a100-1" });
        Assert.That(opened.StatusCode, Is.EqualTo(HttpStatusCode.Created), await opened.Content.ReadAsStringAsync());
        Assert.That((await FleetNode()).GetProperty("on_market").GetBoolean(), Is.True);
        Assert.That(await Offered(), Is.True);
        Assert.That((await Admin("open-node", "OpenNode", new { Node = "verda-a100-1" })).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "open already");
        Assert.That((await Admin("retire-node", "RetireNode", new { Node = "verda-a100-1" })).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "close it first");

        Assert.That((await Admin("close-node", "CloseNode", new { Node = "verda-a100-1" })).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        Assert.That(await Offered(), Is.False);

        var retired = await Admin("retire-node", "RetireNode", new { Node = "verda-a100-1" });
        Assert.That(retired.StatusCode, Is.EqualTo(HttpStatusCode.Created), await retired.Content.ReadAsStringAsync());
        Assert.That((await Readings(node)).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), "a retired node's key opens nothing");
        var key = (await Testbed.Json(await _admin.GetAsync($"{Lane}/queries/get-fleet-node?node=verda-a100-1"))).GetProperty("key");
        Assert.That(key.GetProperty("revoked_at").ValueKind, Is.EqualTo(JsonValueKind.String), "the key it held is shown revoked at the retirement, never as a node that held none");
        Assert.That((await Admin("open-node", "OpenNode", new { Node = "verda-a100-1" })).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "it never comes back");
        var again = await Admin("onboard-node", "OnboardNode", new { Name = "verda-a100-1" });
        Assert.That(again.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await again.Content.ReadAsStringAsync(), Does.Contain("another name"));
    }

    [Test]
    public async Task A_node_with_an_order_running_is_never_retired()
    {
        Assert.That((await Claim(TokenIn(await Onboard()), "own-key")).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        await Admin("open-node", "OpenNode", new { Node = "verda-a100-1" });
        var account = Guid.NewGuid().ToString();
        using var renter = _factory.WithKey(await Testbed.KeyFor(_factory, account));
        await Testbed.OwnCardFor(_factory, account);
        var order = Guid.NewGuid().ToString();
        var ran = await renter.PostAsync($"/api/best/tenants/{account}/commands", Testbed.Envelope("run-job", "RunJob", new { CorrelationId = order, TenantId = account, Model = Testbed.OwnModel, Image = "ghcr.io/acme/train:1" }));
        Assert.That(ran.StatusCode, Is.EqualTo(HttpStatusCode.Created), await ran.Content.ReadAsStringAsync());
        _factory.Market.Place(order, Fleet, "verda-a100-1");
        await Admin("close-node", "CloseNode", new { Node = "verda-a100-1" });

        var refused = await Admin("retire-node", "RetireNode", new { Node = "verda-a100-1" });
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await refused.Content.ReadAsStringAsync(), Does.Contain("an order still runs"));
        var orders = (await Testbed.Json(await _admin.GetAsync($"{Lane}/queries/get-fleet-node?node=verda-a100-1"))).GetProperty("orders");
        Assert.That(orders[0].GetProperty("account").GetString(), Is.EqualTo(account), "the administrator sees whose order runs on the node");
    }

    [Test]
    public async Task A_node_registered_on_an_account_is_on_the_market_until_the_administrator_closes_it()
    {
        var account = Guid.NewGuid().ToString();
        var (key, name, _) = await Testbed.NodeKeyFor(_factory, account, "cam-01");
        using var node = _factory.WithKey(key);
        await node.PostAsync($"/api/best/tenants/{account}/commands",
            Testbed.Envelope("report-readings", "ReportReadings", new { TenantId = account, Node = name, Devices = new[] { A100 }, HostMemoryBytes = 200L * 1024 * 1024 * 1024 }));
        Assert.That(await Offered(account), Is.True);

        var fleet = await Testbed.Json(await _admin.GetAsync($"{Lane}/queries/get-fleet"));
        var listed = fleet.GetProperty("nodes").EnumerateArray().Single();
        Assert.That((listed.GetProperty("account").GetString(), listed.GetProperty("fleet").GetBoolean(), listed.GetProperty("status").ValueKind, listed.GetProperty("on_market").GetBoolean()),
            Is.EqualTo((account, false, JsonValueKind.Null, true)));
        Assert.That(listed.GetProperty("idle_since").ValueKind, Is.EqualTo(JsonValueKind.Null));
        using (var pm = _factory.AsPlatform())
        {
            await pm.PostAsync($"/api/best/tenants/{account}/commands", Testbed.Envelope("mark-node-up", "MarkNodeUp", new { TenantId = account, Node = name }));
            await pm.PostAsync($"/api/best/tenants/{account}/commands", Testbed.Envelope("mark-node-idle", "MarkNodeIdle", new { TenantId = account, Node = name, Since = DateTime.UtcNow.AddMinutes(-31) }));
        }
        foreach (var read in new[] { "get-fleet", $"get-fleet-node?node={name}&account={account}" })
        {
            var answer = await Testbed.Json(await _admin.GetAsync($"{Lane}/queries/{read}"));
            var seen = read == "get-fleet" ? answer.GetProperty("nodes").EnumerateArray().Single() : answer.GetProperty("node");
            Assert.That(seen.GetProperty("idle_since").ValueKind, Is.EqualTo(JsonValueKind.String), $"an administrator sees which machines sit idle (Windlet.Ui#204): {read}");
        }

        Assert.That((await Admin("close-node", "CloseNode", new { TenantId = account, Node = name })).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        Assert.That(await Offered(account), Is.False);
        Assert.That((await Admin("close-node", "CloseNode", new { Node = name })).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "the fleet has no such node");

        Assert.That((await Admin("retire-node", "RetireNode", new { TenantId = account, Node = name })).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        using var person = _factory.WithSession(account);
        var again = await person.PostAsync($"/api/best/tenants/{account}/commands",
            Testbed.Envelope("register-node", "RegisterNode", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = account, Name = name }));
        Assert.That(again.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "a retired name is refused in words, not left to time out");
        Assert.That(await again.Content.ReadAsStringAsync(), Does.Contain("Name: node cam-01 is retired"));
    }

    [Test]
    public async Task A_nodes_link_reaches_the_administrators_and_its_measured_speed_its_owner_through_the_exchange_as_the_node_said_it()
    {
        var account = Guid.NewGuid().ToString();
        var (key, name, _) = await Testbed.NodeKeyFor(_factory, account, "cam-01");
        using var node = _factory.WithKey(key);
        var measured = new DateTime(2026, 10, 29, 14, 0, 5, DateTimeKind.Utc);
        Task<HttpResponseMessage> Report(object link) => node.PostAsync($"/api/best/tenants/{account}/commands",
            Testbed.Envelope("report-readings", "ReportReadings", new Dictionary<string, object?>
            {
                ["TenantId"] = account, ["Node"] = name, ["Devices"] = new[] { A100 }
            }.Concat(System.Text.Json.JsonSerializer.SerializeToElement(link).EnumerateObject().Select(p => KeyValuePair.Create(p.Name, (object?)p.Value))).ToDictionary()));

        var sent = await Report(new { DownloadBytesPerSecond = 12_500_000L, DownloadMeasuredAt = measured.ToString("O"), LinkMbps = 1000 });
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), await sent.Content.ReadAsStringAsync());
        var published = _factory.Market.Published.Last();
        Assert.That((published.DownloadBytesPerSecond, published.DownloadMeasuredAt, published.LinkMbps), Is.EqualTo(((long?)12_500_000L, (DateTime?)measured, (long?)1000L)));
        var message = RabbitMqReadingsBus.Message(published);
        var delivered = Bus.RabbitMq.RabbitMqReadingsFeed.Read(new RabbitMQ.Client.Events.BasicDeliverEventArgs("c", 1, false, "", "windlet-readings", message.Properties, message.Body))!;
        Assert.That((delivered.DownloadBytesPerSecond, delivered.DownloadMeasuredAt, delivered.LinkMbps), Is.EqualTo(((long?)12_500_000L, (DateTime?)measured, (long?)1000L)),
            "read back off the exchange as written, for the telemetry and the admin lane's stream");

        var fleetNode = (await Testbed.Json(await _admin.GetAsync($"{Lane}/queries/get-fleet-node?node={name}&account={account}"))).GetProperty("node");
        Assert.That((fleetNode.GetProperty("download_bytes_per_second").GetInt64(), fleetNode.GetProperty("download_measured_at").GetDateTime().ToUniversalTime(), fleetNode.GetProperty("link_mbps").GetInt64()),
            Is.EqualTo((12_500_000L, measured, 1000L)));
        var listed = (await Testbed.Json(await _admin.GetAsync($"{Lane}/queries/get-fleet"))).GetProperty("nodes").EnumerateArray().Single();
        Assert.That(listed.GetProperty("link_mbps").GetInt64(), Is.EqualTo(1000L));

        using var person = _factory.WithSession(account);
        foreach (var read in new[] { "get-nodes", $"get-node?node={name}" })
        {
            var answer = await person.GetStringAsync($"/api/best/tenants/{account}/queries/{read}");
            Assert.That(answer, Does.Contain("\"download_bytes_per_second\":12500000").And.Not.Contain("link_mbps"),
                $"{read}: its owner reads the speed its node measured, which a size's link floor holds it to (Windlet.Ui#167); the link's own speed is the administrators'");
        }

        foreach (var bad in new object[] { new { DownloadBytesPerSecond = -1 }, new { LinkMbps = 1e12 }, new { DownloadMeasuredAt = "yesterday" } })
        {
            var refused = await Report(bad);
            Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), System.Text.Json.JsonSerializer.Serialize(bad));
        }
        var unsaid = await Report(new { });
        Assert.That(unsaid.StatusCode, Is.EqualTo(HttpStatusCode.Created));
        Assert.That((_factory.Market.Published.Last().DownloadBytesPerSecond, _factory.Market.Published.Last().LinkMbps), Is.EqualTo(((long?)null, (long?)null)), "a node that says none has none");
    }

    [Test]
    public void A_machines_onboarding_claim_is_never_logged_with_its_body()
    {
        Assert.That(RequestLoggingMiddleware.IsSecretBearing(new PathString(NodeOnboarding.ClaimPath)), Is.True);
        Assert.That(RequestLoggingMiddleware.IsSecretBearing(new PathString(NodeOnboarding.ClaimPath + "/")), Is.True, "routing takes the trailing slash too");
        Assert.That(RequestLoggingMiddleware.IsSecretBearing(new PathString(NodeOnboarding.ClaimPath.ToUpperInvariant())), Is.True);
        Assert.That(RequestLoggingMiddleware.IsSecretBearing(new PathString($"/api/best/tenants/{Fleet}/commands")), Is.False);
    }

    [Test]
    public async Task The_administrators_lane_onboards_only_the_fleet_and_a_claim_there_waits_for_open_node()
    {
        var account = Guid.NewGuid().ToString();
        var named = await Admin("onboard-node", "OnboardNode", new { TenantId = account, Name = "lab-a" });
        Assert.That(named.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "an account's people onboard its node, on its route");

        var answer = await Onboard();
        Assert.That(answer.GetProperty("note").GetString(), Does.Contain("open-node"));
        await Claim(TokenIn(answer), "the-machines-own-key");

        Assert.That((await FleetNode()).GetProperty("status").GetString(), Is.EqualTo("onboarded"));
    }

    [Test]
    public async Task A_person_who_leaves_TenantId_out_onboards_a_node_of_their_own_account_and_never_of_the_fleet()
    {
        var account = Guid.NewGuid().ToString();
        using var person = _factory.WithSession(account);

        var sent = await person.PostAsync($"/api/best/tenants/{account}/commands", Testbed.Envelope("onboard-node", "OnboardNode", new { Name = "lab-b" }));

        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), await sent.Content.ReadAsStringAsync());
        var forwarded = _factory.Market.SentOf("onboard-node").Single();
        Assert.That(forwarded["TenantId"]!.GetValue<string>(), Is.EqualTo(account), "the route's account, written at the edge whatever shape the payload came in");

        var blank = await person.PostAsync($"/api/best/tenants/{account}/commands", Testbed.Envelope("onboard-node", "OnboardNode", new { Name = "lab-c", TenantId = "   " }));
        Assert.That(blank.StatusCode, Is.EqualTo(HttpStatusCode.Created), await blank.Content.ReadAsStringAsync());
        Assert.That(_factory.Market.SentOf("onboard-node").Last()["TenantId"]!.GetValue<string>(), Is.EqualTo(account), "a blank TenantId names no account either");

        var number = await person.PostAsync($"/api/best/tenants/{account}/commands", Testbed.Envelope("onboard-node", "OnboardNode", new { Name = "lab-d", TenantId = 5 }));
        Assert.That(number.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "a TenantId that is no text is refused by the schema, never replaced");

        var none = await person.PostAsync($"/api/best/tenants/{account}/commands", Testbed.Envelope("onboard-node", "OnboardNode", new Dictionary<string, object?> { ["Name"] = "lab-e", ["TenantId"] = null }));
        Assert.That(none.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "a TenantId sent as null is refused by the schema, never replaced");
    }

    [Test]
    public async Task An_account_never_sees_the_fleet_and_the_fleets_route_opens_to_no_person()
    {
        var account = Guid.NewGuid().ToString();
        using var person = _factory.WithSession(account);
        var commands = await person.GetStringAsync($"/api/best/tenants/{account}/commands");
        Assert.That((await person.GetAsync($"/api/best/tenants/{account}/queries/get-fleet")).StatusCode, Is.Not.EqualTo(HttpStatusCode.OK));
        Assert.That((await person.GetAsync($"/api/best/tenants/{Fleet}/queries/get-menu")).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That((await _admin.GetAsync($"/api/best/tenants/{Fleet}/queries/get-menu")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }
}
