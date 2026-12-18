using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Windlet.Services;
using Windlet.Api.Middleware;
using Windlet.Contracts.Model;

namespace Windlet.Tests;

/// <summary>A node talks to the API every few seconds (readings every 5, logs every 2 while a job writes, its facts, one long-lived stream), so each node has an allowance of its own, an account's nodes together one more, and neither touches the account's people and agents.</summary>
[TestFixture]
public class NodeRateLimitTests
{
    private static readonly object Rtx = new
    {
        id = "gpu-0", vendor = "nvidia", name = "NVIDIA GeForce RTX 5090",
        memory = new { total_bytes = 32L * 1024 * 1024 * 1024, free_bytes = 32L * 1024 * 1024 * 1024 },
        compute = new[] { new { api = "cuda", version = "13.0" } }, temperature_c = 36, power_w = 24, utilisation_pct = 0, availability = new { state = "free" }
    };

    private static Task<HttpResponseMessage> Readings(HttpClient node, string account, string name) => node.PostAsync($"/api/best/tenants/{account}/commands",
        Testbed.Envelope("report-readings", "ReportReadings", new { TenantId = account, Node = name, Driver = "580.95", Devices = new[] { Rtx } }));

    private static WindletServerFactory Limited(int node, int accountNodes, int global = 100, int write = 100) => new()
    {
        Settings =
        {
            ["RateLimit:NodePermitLimit"] = node.ToString(), ["RateLimit:AccountNodesPermitLimit"] = accountNodes.ToString(),
            ["RateLimit:GlobalPermitLimit"] = global.ToString(), ["RateLimit:WritePermitLimit"] = write.ToString()
        }
    };

    [Test]
    public async Task Each_node_has_its_own_allowance_so_one_node_past_it_never_slows_a_sibling()
    {
        using var limited = Limited(node: 3, accountNodes: 100);
        var account = Guid.NewGuid().ToString();
        var (keyA, nameA, _) = await Testbed.NodeKeyFor(limited, account, "lab-a");
        var (keyB, nameB, _) = await Testbed.NodeKeyFor(limited, account, "lab-b");
        using var nodeA = limited.WithKey(keyA);
        using var nodeB = limited.WithKey(keyB);

        for (var i = 0; i < 3; i++) Assert.That((await Readings(nodeA, account, nameA)).StatusCode, Is.EqualTo(HttpStatusCode.Created), "lab-a within its allowance");
        var past = await Readings(nodeA, account, nameA);
        Assert.That(past.StatusCode, Is.EqualTo(HttpStatusCode.TooManyRequests), "lab-a past its allowance is slowed");
        Assert.That(await past.Content.ReadAsStringAsync(), Does.Contain($"Wait {past.Headers.RetryAfter!.Delta!.Value.TotalSeconds:0} seconds"), "the wait in the body too, for a client that shows no header");
        for (var i = 0; i < 3; i++) Assert.That((await Readings(nodeB, account, nameB)).StatusCode, Is.EqualTo(HttpStatusCode.Created), "lab-b counts apart from lab-a");
    }

    [Test]
    public async Task An_accounts_nodes_together_stay_within_its_node_allowance_and_a_node_refused_its_own_spends_none_of_it()
    {
        using var limited = Limited(node: 3, accountNodes: 5);
        var account = Guid.NewGuid().ToString();
        var (keyA, nameA, _) = await Testbed.NodeKeyFor(limited, account, "lab-a");
        var (keyB, nameB, _) = await Testbed.NodeKeyFor(limited, account, "lab-b");
        using var nodeA = limited.WithKey(keyA);
        using var nodeB = limited.WithKey(keyB);

        for (var i = 0; i < 3; i++) Assert.That((await Readings(nodeA, account, nameA)).StatusCode, Is.EqualTo(HttpStatusCode.Created), "lab-a within its allowance");
        for (var i = 0; i < 5; i++) Assert.That((await Readings(nodeA, account, nameA)).StatusCode, Is.EqualTo(HttpStatusCode.TooManyRequests), "lab-a past its own allowance");
        for (var i = 0; i < 2; i++) Assert.That((await Readings(nodeB, account, nameB)).StatusCode, Is.EqualTo(HttpStatusCode.Created), "lab-a's refusals took nothing of the account's");
        Assert.That((await Readings(nodeB, account, nameB)).StatusCode, Is.EqualTo(HttpStatusCode.TooManyRequests), "lab-b within its own allowance is slowed once the account's nodes together reach theirs");
    }

    [Test]
    public async Task A_nodes_reports_never_spend_the_allowance_of_its_accounts_people_and_agents()
    {
        using var limited = Limited(node: 100, accountNodes: 100, global: 6, write: 6);
        var account = Guid.NewGuid().ToString();
        var agentKey = await Testbed.KeyFor(limited, account);
        var (key, name, _) = await Testbed.NodeKeyFor(limited, account, "lab-a");
        using var node = limited.WithKey(key);
        using var agent = limited.WithKey(agentKey);

        for (var i = 0; i < 10; i++) Assert.That((await Readings(node, account, name)).StatusCode, Is.EqualTo(HttpStatusCode.Created), "a node past the account's own allowance, global and write");
        Assert.That((await agent.GetAsync($"/api/best/tenants/{account}/queries/get-account")).StatusCode, Is.EqualTo(HttpStatusCode.OK), "the account's agent reads as before");
        using var person = limited.WithSession(account);
        Assert.That((await person.GetAsync($"/api/best/tenants/{account}/queries/get-nodes")).StatusCode, Is.EqualTo(HttpStatusCode.OK), "and so does its person");
    }

    [Test]
    public async Task An_agent_past_its_allowance_never_blanks_its_persons_pages_and_is_told_whose_budget_it_spent()
    {
        using var limited = Limited(node: 100, accountNodes: 100, global: 4, write: 100);
        var account = Guid.NewGuid().ToString();
        using var agent = limited.WithKey(await Testbed.KeyFor(limited, account));
        using var person = limited.WithSession(account);

        HttpResponseMessage? refused = null;
        for (var i = 0; i < 10 && refused is null; i++)
            if (await agent.GetAsync($"/api/best/tenants/{account}/queries/get-orders") is { StatusCode: HttpStatusCode.TooManyRequests } r) refused = r;
        Assert.That(refused, Is.Not.Null, "the agent reads past its allowance");
        Assert.That(await refused!.Content.ReadAsStringAsync(), Does.Contain("this account's agent keys").And.Contain("event stream"), "the refusal says whose budget it was and how to follow instead");
        for (var i = 0; i < 3; i++)
            Assert.That((await person.GetAsync($"/api/best/tenants/{account}/queries/get-orders")).StatusCode, Is.EqualTo(HttpStatusCode.OK), "the person's pages have their own (Windlet.Ui#13)");
    }

    [TestCase(AuthTypes.Session, "this person's pages")]
    [TestCase(AuthTypes.AdminSession, "this administrator's credential")]
    [TestCase(AuthTypes.AdminKey, "this administrator's credential")]
    [TestCase(AuthTypes.ApiKey, "this account's agent keys")]
    [TestCase(AuthTypes.BestToken, "this account's agent keys")]
    [TestCase(AuthTypes.NodeKey, "this node's key")]
    [TestCase(AuthTypes.PlatformApiKey, "the platform's credential")]
    [TestCase(null, "this address")]
    public void A_refusal_names_the_budget_its_own_credential_spent(string? authType, string budget)
    {
        var user = new ClaimsPrincipal(new ClaimsIdentity(authType is null ? [] : [new Claim("AuthType", authType)], "test"));
        Assert.That(NodeAwareRateLimiter.BudgetOf(user), Is.EqualTo(budget));
    }

    [Test]
    public async Task A_node_the_accounts_node_allowance_refuses_keeps_its_own_for_when_the_account_frees()
    {
        using var limited = Limited(node: 3, accountNodes: 5);
        var account = Guid.NewGuid().ToString();
        var (keyA, nameA, _) = await Testbed.NodeKeyFor(limited, account, "lab-a");
        var (keyB, nameB, _) = await Testbed.NodeKeyFor(limited, account, "lab-b");
        using var nodeA = limited.WithKey(keyA);
        using var nodeB = limited.WithKey(keyB);

        for (var i = 0; i < 3; i++) Assert.That((await Readings(nodeA, account, nameA)).StatusCode, Is.EqualTo(HttpStatusCode.Created), "lab-a within its allowance");
        for (var i = 0; i < 2; i++) Assert.That((await Readings(nodeB, account, nameB)).StatusCode, Is.EqualTo(HttpStatusCode.Created), "lab-b within the account's");
        for (var i = 0; i < 4; i++) Assert.That((await Readings(nodeB, account, nameB)).StatusCode, Is.EqualTo(HttpStatusCode.TooManyRequests), "the account's nodes together are at theirs");

        var asB = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim("AuthType", AuthTypes.NodeKey), new Claim("TenantId", account), new Claim("NodeId", FakeMarket.NodeIdOf(account, nameB))], "test")) };
        Assert.That(limited.Services.GetRequiredService<NodeAwareRateLimiter>().GetStatistics(asB)?.CurrentAvailablePermits, Is.EqualTo(1),
            "lab-b's own allowance spent only on what was let through");
    }

    [Test]
    public async Task A_slowed_node_is_told_when_its_next_permit_comes_and_is_let_through_then()
    {
        // A ten-minute window gives a permit back each 2.5 s, so a machine slow enough to take minutes over the burst still meets the refusal well before 1000 (Windlet.Ui#218).
        using var limited = new WindletServerFactory { Settings = { ["RateLimit:NodePermitLimit"] = "240", ["RateLimit:AccountNodesPermitLimit"] = "2400", ["RateLimit:GlobalWindowSeconds"] = "600" } };
        var account = Guid.NewGuid().ToString();
        var (key, name, _) = await Testbed.NodeKeyFor(limited, account, "lab-a");
        using var node = limited.WithKey(key);

        HttpResponseMessage refused;
        var sent = 0;
        while ((refused = await Readings(node, account, name)).StatusCode == HttpStatusCode.Created && ++sent < 1000) { }
        Assert.That(sent, Is.InRange(240, 999), "a burst of its whole allowance, as shipped");
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.TooManyRequests));
        var wait = refused.Headers.RetryAfter?.Delta;
        Assert.That(wait, Is.Not.Null.And.LessThanOrEqualTo(TimeSpan.FromSeconds(3)), "a permit comes back each window/limit, 2.5 s, not the whole window after the burst");
        await Task.Delay(wait!.Value);
        Assert.That((await Readings(node, account, name)).StatusCode, Is.EqualTo(HttpStatusCode.Created), "heard again when it was told");
    }

    private static DefaultHttpContext AsNode(string account, string name) => new()
    {
        User = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim("AuthType", AuthTypes.NodeKey), new Claim("TenantId", account), new Claim("NodeId", FakeMarket.NodeIdOf(account, name))], "test"))
    };

    [Test]
    public void Requests_of_one_node_racing_for_its_last_permit_spend_one_of_its_accounts_and_no_more()
    {
        for (var trial = 0; trial < 50; trial++)
        {
            using var limiter = new NodeAwareRateLimiter(new RateLimitSettings { NodePermitLimit = 1, AccountNodesPermitLimit = 3 });
            var account = Guid.NewGuid().ToString();
            var lab = AsNode(account, "lab-a");
            using var start = new Barrier(16);
            var acquired = new bool[16];
            var racers = Enumerable.Range(0, 16).Select(i => new Thread(() => { start.SignalAndWait(); using var lease = limiter.AttemptAcquire(lab); acquired[i] = lease.IsAcquired; })).ToArray();
            foreach (var racer in racers) racer.Start();
            foreach (var racer in racers) racer.Join();
            var won = acquired.Count(a => a);
            Assert.That(won, Is.EqualTo(1), "one permit of lab-a's own");
            using var b = limiter.AttemptAcquire(AsNode(account, "lab-b"));
            using var c = limiter.AttemptAcquire(AsNode(account, "lab-c"));
            Assert.That((b.IsAcquired, c.IsAcquired), Is.EqualTo((true, true)), $"the account's other two permits still there (trial {trial})");
        }
    }

    [TestCase(3, 3)]
    [TestCase(8, 8)]
    [TestCase(11, 11)]
    [TestCase(240, 240)]
    public async Task A_nodes_allowance_comes_back_at_the_rate_it_is_set_whatever_the_limit(int limit, int perWindow)
    {
        using var limiter = new NodeAwareRateLimiter(new RateLimitSettings { NodePermitLimit = limit, AccountNodesPermitLimit = 1000, GlobalWindowSeconds = 1 });
        var lab = AsNode(Guid.NewGuid().ToString(), "lab-a");
        while (limiter.AttemptAcquire(lab) is { IsAcquired: true } lease) lease.Dispose();
        await Task.Delay(TimeSpan.FromMilliseconds(550));
        Assert.That(limiter.GetStatistics(lab)?.CurrentAvailablePermits, Is.InRange((long)Math.Floor(limit * 0.4), (long)Math.Ceiling(limit * 0.7)), "half a window gives back about half its limit");
        await Task.Delay(TimeSpan.FromMilliseconds(600));
        Assert.That(limiter.GetStatistics(lab)?.CurrentAvailablePermits, Is.EqualTo(perWindow), "a whole window gives back its limit, no more and no less");
    }

    [TestCase(0, 2400, "RateLimit:NodePermitLimit")]
    [TestCase(60_001, 2400, "RateLimit:NodePermitLimit")]
    [TestCase(240, 0, "RateLimit:AccountNodesPermitLimit")]
    [TestCase(240, 2_000_000_000, "RateLimit:AccountNodesPermitLimit")]
    public void A_node_limit_under_one_or_over_one_a_millisecond_is_refused_at_start_naming_the_setting(int node, int accountNodes, string setting)
    {
        var refused = Assert.Throws<ArgumentException>(() => new NodeAwareRateLimiter(new RateLimitSettings { NodePermitLimit = node, AccountNodesPermitLimit = accountNodes }).Dispose());
        Assert.That(refused!.Message, Does.Contain(setting));
    }
}
