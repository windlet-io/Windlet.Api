using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Windlet.Api.Controllers;
using Windlet.Contracts;
using Windlet.Contracts.Model;

namespace Windlet.Tests;

/// <summary>
/// The admin feed (the Synchroniser's reserved tenant admin-001 on the change stream) on the admin lane: an administrator's credential
/// reads it on the platform tenant's events, resuming, filtered and cut as an account's are, and no account's credential ever does,
/// while every account route refuses its id as a tenant.
/// </summary>
[TestFixture]
public class AdminFeedTests
{
    private const string Lane = "/api/best/tenants/platform-001";
    private WindletServerFactory _factory = null!;
    private string _admin = null!;

    [SetUp]
    public void SetUp()
    {
        _admin = Guid.NewGuid().ToString();
        _factory = new WindletServerFactory();
    }

    [TearDown]
    public void TearDown() => _factory.Dispose();

    private ToldEvent Tell(string type, JsonObject data, string correlation, string tenant = AdminFeed.Tenant) => _factory.Events.Tell(tenant, type, data, correlation);

    private static Task<List<Testbed.SseEvent>> Read(HttpClient client, Func<List<Testbed.SseEvent>, bool> until, string? lastEventId = null, string query = "") =>
        Testbed.ReadStreamAsync(client, $"{Lane}/events/stream{query}", until, TimeSpan.FromSeconds(8), lastEventId);

    [Test]
    public async Task An_administrators_session_reads_the_admin_feed_on_its_lane_and_no_accounts_stream_carries_it()
    {
        var account = Guid.NewGuid().ToString();
        Tell("NodeRegistered", new JsonObject { ["node_id"] = "n-1", ["node"] = "lab-a", ["owner"] = new JsonObject { ["kind"] = "fleet" } }, "n-1");
        Tell("NodeStatusChanged", new JsonObject { ["node_id"] = "n-1", ["node"] = "lab-a", ["status"] = "open" }, "n-1");
        Tell("JobStarted", new JsonObject { ["order"] = "o-1", ["account"] = account, ["node_id"] = "n-1" }, "o-1");
        Tell("JobQueued", new JsonObject { ["order"] = "o-2" }, "o-2", account);

        using var client = _factory.WithAdminSession(_admin);
        var seen = await Read(client, e => e.Count >= 3, lastEventId: "0");
        Assert.That(seen.Select(e => e.Type()), Is.EqualTo(new[] { "NodeRegistered", "NodeStatusChanged", "JobStarted" }), "the admin's, in order, and not the account's");
        Assert.That(seen[0].Data.GetProperty("data").GetProperty("owner").GetProperty("kind").GetString(), Is.EqualTo("fleet"));
        Assert.That(seen[1].Data.GetProperty("data").GetProperty("status").GetString(), Is.EqualTo("open"));

        var key = await Testbed.KeyFor(_factory, account);
        using var agent = _factory.WithKey(key);
        var theirs = await Testbed.ReadStreamAsync(agent, $"/api/best/tenants/{account}/events/stream", e => e.Count >= 1, TimeSpan.FromSeconds(2), "0");
        Assert.That(theirs.Select(e => e.Type()), Is.EqualTo(new[] { "JobQueued" }), "the account reads its own and none of the admin feed");
    }

    [Test]
    public async Task The_admin_stream_resumes_after_the_last_event_id_and_filters_by_type_and_correlation_and_names_the_types_it_carries()
    {
        var first = Tell("JobQueued", new JsonObject { ["order"] = "o-1" }, "o-1");
        Tell("NodeStateChanged", new JsonObject { ["node_id"] = "n-1", ["state"] = "up" }, "n-1");
        Tell("JobFailed", new JsonObject { ["order"] = "o-1" }, "o-1");

        using var client = _factory.WithAdminSession(_admin);
        var after = await Read(client, e => e.Count >= 2, lastEventId: first.Id.ToString());
        Assert.That(after.Select(e => e.Type()), Is.EqualTo(new[] { "NodeStateChanged", "JobFailed" }));
        var typed = await Read(client, e => e.Count >= 1, lastEventId: "0", query: "?type=JobFailed,NodeRegistered,NodeStatusChanged");
        Assert.That(typed.Select(e => e.Type()), Is.EqualTo(new[] { "JobFailed" }));
        var correlated = await Read(client, e => e.Count >= 2, lastEventId: "0", query: "?correlationId=o-1");
        Assert.That(correlated.Select(e => e.Type()), Is.EqualTo(new[] { "JobQueued", "JobFailed" }));

        var unknown = await client.GetAsync($"{Lane}/events/stream?type=NodeSeen");
        Assert.That(unknown.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That((await Testbed.Json(unknown)).GetProperty("error").GetProperty("message").GetString(), Does.Contain("NodeRegistered").And.Contain("NodeStatusChanged"));
        using var bad = new HttpRequestMessage(HttpMethod.Get, $"{Lane}/events/stream");
        bad.Headers.Add("Last-Event-ID", "not-a-place");
        Assert.That((await client.SendAsync(bad)).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
    }

    [Test]
    public async Task NodeRegistered_NodeStatusChanged_PlatformSettingSet_AccountPriceSet_AdminKeyRevoked_and_what_came_of_support_are_the_admin_feeds_alone_and_an_accounts_stream_refuses_to_filter_by_them()
    {
        var account = Guid.NewGuid().ToString();
        using var agent = _factory.WithKey(await Testbed.KeyFor(_factory, account));
        foreach (var type in new[] { "NodeRegistered", "NodeStatusChanged", "PlatformSettingSet", "AccountPriceSet", "AdminKeyIssued", "AdminKeyRevoked", "AdminRegistrationChanged", "SupportReplyEmailed", "SupportReplyEmailRejected", "SupportThreadClosed" })
            Assert.That((await agent.GetAsync($"/api/best/tenants/{account}/events/stream?type={type}")).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), type);
    }

    [Test]
    public async Task An_administrator_hears_a_revoked_agent_key_by_type_and_the_manifest_names_the_event()
    {
        Tell("AdminKeyRevoked", new JsonObject { ["admin"] = _admin }, _admin);

        using var client = _factory.WithAdminSession(_admin);
        var typed = await Read(client, e => e.Count >= 1, lastEventId: "0", query: "?type=AdminKeyRevoked");
        Assert.That(typed.Select(e => e.Type()), Is.EqualTo(new[] { "AdminKeyRevoked" }));
        Assert.That(typed[0].Data.GetProperty("data").GetProperty("admin").GetString(), Is.EqualTo(_admin));
        Assert.That(await (await client.GetAsync("/.well-known/best/admin")).Content.ReadAsStringAsync(), Does.Contain("AdminKeyRevoked"));
    }

    [Test]
    public async Task An_administrator_hears_an_agent_key_issued_and_an_agent_registration_decided_by_type_and_the_manifest_names_them()
    {
        Tell("AdminRegistrationChanged", new JsonObject { ["status"] = "claimed", ["agent"] = "Claude Code", ["event"] = "AdminRegistrationClaimed" }, _admin);
        Tell("AdminKeyIssued", new JsonObject { ["admin"] = _admin }, _admin);

        using var client = _factory.WithAdminSession(_admin);
        var typed = await Read(client, e => e.Count >= 2, lastEventId: "0", query: "?type=AdminKeyIssued,AdminRegistrationChanged");
        Assert.That(typed.Select(e => e.Type()), Is.EqualTo(new[] { "AdminRegistrationChanged", "AdminKeyIssued" }));
        var manifest = await (await client.GetAsync("/.well-known/best/admin")).Content.ReadAsStringAsync();
        Assert.That(manifest, Does.Contain("AdminKeyIssued").And.Contain("AdminRegistrationChanged"));
    }

    [Test]
    public async Task An_administrator_hears_a_waiting_persons_account_closed_by_type_and_the_manifest_names_the_event()
    {
        Tell("SupportThreadClosed", new JsonObject { ["account"] = "a-1" }, "a-1");

        using var client = _factory.WithAdminSession(_admin);
        var typed = await Read(client, e => e.Count >= 1, lastEventId: "0", query: "?type=SupportThreadClosed");
        Assert.That(typed.Select(e => e.Type()), Is.EqualTo(new[] { "SupportThreadClosed" }));
        Assert.That(typed[0].Data.GetProperty("data").GetProperty("account").GetString(), Is.EqualTo("a-1"));
        Assert.That(await (await client.GetAsync("/.well-known/best/admin")).Content.ReadAsStringAsync(), Does.Contain("SupportThreadClosed"));
    }

    [Test]
    public async Task An_administrators_agent_watches_an_accounts_price_by_type()
    {
        Tell("AccountPriceSet", new JsonObject { ["account"] = "a-1", ["name"] = "price.small.consumer.base", ["value"] = "20000", ["set_by"] = _admin }, "price.small.consumer.base");

        using var client = _factory.WithAdminSession(_admin);
        var typed = await Read(client, e => e.Count >= 1, lastEventId: "0", query: "?type=AccountPriceSet");
        Assert.That(typed.Select(e => e.Type()), Is.EqualTo(new[] { "AccountPriceSet" }));
    }

    [Test]
    public async Task An_administrators_agent_watches_the_platforms_settings_by_type_and_the_manifest_names_the_event()
    {
        Tell("NodeRegistered", new JsonObject { ["node_id"] = "n-1" }, "n-1");
        Tell("PlatformSettingSet", new JsonObject { ["name"] = "registry.quota_bytes", ["value"] = "107374182400", ["set_by"] = _admin }, "registry.quota_bytes");

        using var client = _factory.WithAdminSession(_admin);
        var typed = await Read(client, e => e.Count >= 1, lastEventId: "0", query: "?type=PlatformSettingSet");
        Assert.That(typed.Select(e => e.Type()), Is.EqualTo(new[] { "PlatformSettingSet" }));
        Assert.That(typed[0].Data.GetProperty("data").GetProperty("value").GetString(), Is.EqualTo("107374182400"));
        var logged = await Testbed.Json(await client.GetAsync($"{Lane}/events?type=PlatformSettingSet"));
        Assert.That(logged.GetProperty("events").GetArrayLength(), Is.EqualTo(1));
        Assert.That(await (await client.GetAsync("/.well-known/best/admin")).Content.ReadAsStringAsync(), Does.Contain("PlatformSettingSet"));
    }

    [Test]
    public async Task The_admin_log_answers_the_newest_events_of_the_feed_newest_first_and_its_filters_cut_the_log_before_the_page_does()
    {
        Tell("NodeRegistered", new JsonObject { ["node_id"] = "n-1" }, "n-1");
        for (var i = 0; i < 250; i++) Tell("JobQueued", new JsonObject { ["order"] = $"o-{i}" }, $"o-{i}");
        Tell("JobQueued", new JsonObject { ["order"] = "o-theirs" }, "o-theirs", "some-account");

        using var client = _factory.WithAdminSession(_admin);
        var typed = await Testbed.Json(await client.GetAsync($"{Lane}/events?type=NodeRegistered"));
        Assert.That(typed.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("type").GetString()), Is.EqualTo(new[] { "NodeRegistered" }), "found though 250 newer events of another type follow it");
        var correlated = await Testbed.Json(await client.GetAsync($"{Lane}/events?correlationId=n-1&limit=200"));
        Assert.That(correlated.GetProperty("events").GetArrayLength(), Is.EqualTo(1));
        var page = await Testbed.Json(await client.GetAsync($"{Lane}/events?type=JobQueued&limit=200"));
        Assert.That(page.GetProperty("events").GetArrayLength(), Is.EqualTo(200), "a page of the newest matches");
        Assert.That(page.GetProperty("events")[0].GetProperty("data").GetProperty("order").GetString(), Is.EqualTo("o-249"), "newest first, and not the account's");
        Assert.That((await client.GetAsync($"{Lane}/events?limit=0")).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
    }

    [Test]
    public async Task The_account_log_cuts_its_page_after_its_filters_too()
    {
        var account = Guid.NewGuid().ToString();
        Tell("NodeStateChanged", new JsonObject { ["node"] = "lab-a", ["state"] = "up" }, "n-1", account);
        for (var i = 0; i < 250; i++) Tell("JobQueued", new JsonObject { ["order"] = $"o-{i}" }, $"o-{i}", account);

        using var agent = _factory.WithKey(await Testbed.KeyFor(_factory, account));
        var typed = await Testbed.Json(await agent.GetAsync($"/api/best/tenants/{account}/events?type=NodeStateChanged"));
        Assert.That(typed.GetProperty("events").GetArrayLength(), Is.EqualTo(1));
    }

    [Test]
    public async Task No_credential_but_an_administrators_reads_the_platform_tenants_events()
    {
        Tell("JobQueued", new JsonObject { ["order"] = "o-1" }, "o-1");
        var account = Guid.NewGuid().ToString();
        var (nodeKey, _, _) = await Testbed.NodeKeyFor(_factory, account, "lab-a");
        using var person = _factory.WithSession(account);
        using var agent = _factory.WithKey(await Testbed.KeyFor(_factory, account));
        using var node = _factory.WithKey(nodeKey);
        using var anonymous = _factory.CreateClient();
        foreach (var client in new[] { person, agent, node, anonymous })
            foreach (var path in new[] { $"{Lane}/events", $"{Lane}/events/stream" })
                Assert.That((int)(await client.GetAsync(path)).StatusCode, Is.AnyOf(401, 403), path);
        foreach (var path in new[] { $"{Lane}/events", $"{Lane}/events/stream" })
            Assert.That((await _factory.AsPlatform().GetAsync(path)).StatusCode, Is.EqualTo(HttpStatusCode.NotFound), $"the platform's own credential has no events: {path}");
    }

    [Test]
    public async Task The_admin_feeds_id_is_no_accounts_route_whatever_the_credential_and_however_it_is_spelled()
    {
        var feed = AdminFeed.Tenant;
        using var session = _factory.WithSession(feed);
        using var admin = _factory.WithAdminSession(_admin);
        Assert.That((await Testbed.Json(await KeyOf(feed))).GetProperty("error").GetProperty("code").GetString(), Is.EqualTo("FORBIDDEN"), "no account of that id is opened, so no key of it is minted");
        foreach (var client in new[] { session, admin, _factory.AsPlatform() })
            foreach (var path in new[] { $"/api/best/tenants/{feed}/queries/get-account", $"/api/best/tenants/{feed}/commands", $"/api/best/tenants/{feed}/events/stream", $"/api/best/tenants/{feed}/events",
                         $"/api/best/tenants/{feed.ToUpperInvariant()}/events", $"/api/best/tenants/{feed}%20/events" })
                Assert.That((await client.GetAsync(path)).StatusCode, Is.EqualTo(client == admin ? HttpStatusCode.Unauthorized : HttpStatusCode.Forbidden), path);
    }

    private async Task<HttpResponseMessage> KeyOf(string account)
    {
        using var person = _factory.WithSession(account);
        return await person.PostAsync($"/api/best/tenants/{account}/commands", Testbed.Envelope("generate-api-key", "GenerateApiKey", new { TenantId = account, Label = "tests" }));
    }

    [Test]
    [NonParallelizable] // it changes a process-wide static the other fixtures read (Windlet.Ui#193)
    public async Task The_admin_stream_closes_when_the_session_that_opened_it_ends()
    {
        var was = EventsController.KeepAlive;
        EventsController.KeepAlive = TimeSpan.FromMilliseconds(200);
        try
        {
            using var client = _factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Testbed.AdminSession(_admin, expires: DateTime.UtcNow.AddSeconds(1)));
            var started = DateTime.UtcNow;
            Assert.That(await Read(client, _ => false), Is.Empty);
            Assert.That(DateTime.UtcNow - started, Is.LessThan(TimeSpan.FromSeconds(6)), "the stream ended by itself once the sign-in had");
        }
        finally
        {
            EventsController.KeepAlive = was;
        }
    }

    [Test]
    public async Task An_administrator_holds_four_streams_at_most()
    {
        using var client = _factory.WithAdminSession(_admin);
        var held = new List<HttpResponseMessage>();
        try
        {
            for (var i = 0; i < EventStreams.PerPerson; i++)
            {
                var open = await client.SendAsync(new HttpRequestMessage(HttpMethod.Get, $"{Lane}/events/stream"), HttpCompletionOption.ResponseHeadersRead);
                Assert.That(open.StatusCode, Is.EqualTo(HttpStatusCode.OK));
                held.Add(open);
            }
            var fifth = await client.GetAsync($"{Lane}/events/stream");
            Assert.That(fifth.StatusCode, Is.EqualTo(HttpStatusCode.TooManyRequests));
            Assert.That((await Testbed.Json(fifth)).GetProperty("error").GetProperty("code").GetString(), Is.EqualTo("TOO_MANY_STREAMS"));
        }
        finally
        {
            foreach (var open in held) open.Dispose();
        }
    }
}
