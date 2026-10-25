using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Windlet.Services;
using Windlet.Api.Middleware;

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
        Assert.That((await Readings(nodeA, account, nameA)).StatusCode, Is.EqualTo(HttpStatusCode.TooManyRequests), "lab-a past its allowance is slowed");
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
        using var limited = new WindletServerFactory { Settings = { ["RateLimit:NodePermitLimit"] = "6", ["RateLimit:GlobalWindowSeconds"] = "6" } };
        var account = Guid.NewGuid().ToString();
        var (key, name, _) = await Testbed.NodeKeyFor(limited, account, "lab-a");
        using var node = limited.WithKey(key);

        for (var i = 0; i < 6; i++) Assert.That((await Readings(node, account, name)).StatusCode, Is.EqualTo(HttpStatusCode.Created), "a burst of its whole allowance");
        var refused = await Readings(node, account, name);
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.TooManyRequests));
        var wait = refused.Headers.RetryAfter?.Delta;
        Assert.That(wait, Is.Not.Null.And.LessThanOrEqualTo(TimeSpan.FromSeconds(2)), "a sixth of the window comes back each sixth of it, not the whole window after the burst");
        await Task.Delay(wait!.Value);
        Assert.That((await Readings(node, account, name)).StatusCode, Is.EqualTo(HttpStatusCode.Created), "heard again when it was told");
    }
}
