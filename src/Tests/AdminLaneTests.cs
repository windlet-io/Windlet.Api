using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Windlet.Api.Auth;
using Windlet.Contracts.Model;
using Windlet.Services;

namespace Windlet.Tests;

/// <summary>
/// The admin lane (spec#129): the platform tenant's route opened by an administrator's own session or their agent's admin key,
/// and the admin device flow that gets the agent that key. The route picks the lane, the credential opens it: neither lane's
/// credential opens the other's route, and approving an agent stays the administrator's own act.
/// </summary>
[TestFixture]
public class AdminLaneTests
{
    private const string Grant = "urn:ietf:params:oauth:grant-type:device_code";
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

    private static async Task<string[]> Names(HttpResponseMessage response, string list, string field)
    {
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), await response.Content.ReadAsStringAsync());
        return (await Testbed.Json(response)).GetProperty(list).EnumerateArray().Select(e => e.GetProperty(field).GetString()!).ToArray();
    }

    /// <summary>The admin device flow to its end: the agent asks, the administrator approves in person, the agent collects its key.</summary>
    private async Task<string> AdminKeyAsync(string label = "Claude on the admin's laptop", string? email = null, string? admin = null)
    {
        using var http = _factory.CreateClient();
        var asked = await http.PostAsync("/api/best/admin/auth/device", Testbed.Form(("client_id", "best-mcp"), ("agent_label", label)));
        Assert.That(asked.StatusCode, Is.EqualTo(HttpStatusCode.OK), await asked.Content.ReadAsStringAsync());
        var answer = await Testbed.Json(asked);
        var deviceCode = answer.GetProperty("device_code").GetString()!;
        var userCode = answer.GetProperty("user_code").GetString()!;

        using var session = _factory.WithAdminSession(admin ?? _admin, email: email);
        var shown = await Testbed.Json(await session.GetAsync($"{Lane}/queries/get-admin-registration?userCode={userCode}"));
        var approved = await session.PostAsync($"{Lane}/commands", Testbed.Envelope("approve-admin-registration", "ApproveAdminRegistration",
            new { CorrelationId = shown.GetProperty("registrationId").GetString(), UserCode = userCode }));
        Assert.That(approved.StatusCode, Is.EqualTo(HttpStatusCode.Created), await approved.Content.ReadAsStringAsync());

        var redeemed = await http.PostAsync("/api/best/auth/token", Testbed.Form(("grant_type", Grant), ("device_code", deviceCode), ("client_id", "best-mcp")));
        Assert.That(redeemed.StatusCode, Is.EqualTo(HttpStatusCode.OK), await redeemed.Content.ReadAsStringAsync());
        return (await Testbed.Json(redeemed)).GetProperty("access_token").GetString()!;
    }

    [Test]
    public async Task An_administrators_agent_registers_the_administrator_approves_in_person_and_the_key_opens_the_admin_lane_alone()
    {
        using var http = _factory.CreateClient();

        // 1. the agent asks at the admin device endpoint: a link to the admin site, the spec's device text and who approves
        var asked = await http.PostAsync("/api/best/admin/auth/device", Testbed.Form(("client_id", "best-mcp"), ("agent_label", "Claude on the admin's laptop")));
        Assert.That(asked.StatusCode, Is.EqualTo(HttpStatusCode.OK), await asked.Content.ReadAsStringAsync());
        Assert.That(asked.Headers.CacheControl!.NoStore, Is.True);
        var answer = await Testbed.Json(asked);
        var deviceCode = answer.GetProperty("device_code").GetString()!;
        var userCode = answer.GetProperty("user_code").GetString()!;
        Assert.That(answer.GetProperty("verification_uri").GetString(), Is.EqualTo("https://admin.windlet.io/activate"));
        Assert.That(answer.GetProperty("note").GetString(), Does.StartWith(SignInGuidance.Device).And.Contain("ADMINISTRATOR"));
        Assert.That(_factory.Services.GetRequiredService<DeviceAuthorizations>().Resolve(deviceCode), Is.Null, "an admin device code is no account's");

        // 2. pending until the administrator decides
        var redeem = () => http.PostAsync("/api/best/auth/token", Testbed.Form(("grant_type", Grant), ("device_code", deviceCode), ("client_id", "best-mcp")));
        Assert.That((await Testbed.Json(await redeem())).GetProperty("error").GetString(), Is.EqualTo("authorization_pending"));

        // 3. the administrator, signed in, reads what the code names and approves; the approver is their credential, not the payload
        using var session = _factory.WithAdminSession(_admin);
        var shown = await session.GetAsync($"{Lane}/queries/get-admin-registration?userCode={userCode}");
        Assert.That(shown.StatusCode, Is.EqualTo(HttpStatusCode.OK), await shown.Content.ReadAsStringAsync());
        var registration = await Testbed.Json(shown);
        Assert.That(registration.GetProperty("agentLabel").GetString(), Is.EqualTo("Claude on the admin's laptop"));
        var approved = await session.PostAsync($"{Lane}/commands", Testbed.Envelope("approve-admin-registration", "ApproveAdminRegistration",
            new { CorrelationId = registration.GetProperty("registrationId").GetString(), UserCode = userCode }));
        Assert.That(approved.StatusCode, Is.EqualTo(HttpStatusCode.Created), await approved.Content.ReadAsStringAsync());
        Assert.That(_factory.Accounting.AdminRegistration(registration.GetProperty("registrationId").GetString()!)!.AdminId, Is.EqualTo(_admin));

        // 4. the agent collects an admin key, once, with the admin lane's credential block
        await Task.Delay(1100);
        var redeemed = await redeem();
        Assert.That(redeemed.StatusCode, Is.EqualTo(HttpStatusCode.OK), await redeemed.Content.ReadAsStringAsync());
        var block = await Testbed.Json(redeemed);
        var key = block.GetProperty("access_token").GetString()!;
        Assert.That(block.GetProperty("tenant_id").GetString(), Is.EqualTo("platform-001"));
        Assert.That(block.GetProperty("manifest").GetString(), Does.EndWith("/.well-known/best/admin"));
        Assert.That(block.GetProperty("name").GetString(), Does.StartWith("admin."));
        var entry = block.GetProperty("mcp").GetProperty("mcpServers").EnumerateObject().Single().Value;
        Assert.That(entry.GetProperty("env").GetProperty("BEST_WINDLET_ADMIN_API_KEY").GetString(), Is.EqualTo("<access_token>"), "the mcp block names where the key goes, never the key");
        Assert.That(block.GetProperty("note").GetString(), Does.Contain("<access_token>").And.Contain("never appears in a command").And.Contain("reads the credential from where you saved it and puts it in that place"));
        Assert.That(Regex.Matches(block.GetRawText(), Regex.Escape(key)).Count, Is.EqualTo(1), "the key appears in access_token alone");
        Assert.That(_factory.Accounting.Administrator(_admin)!.KeyHash, Is.EqualTo(AuthConstants.Sha256Hex(key)), "only its hash, on the administrator's own record");
        await Task.Delay(1100);
        Assert.That((await Testbed.Json(await redeem())).GetProperty("error").GetString(), Is.EqualTo("invalid_grant"), "a device code redeems once");

        // 5. the key opens the admin lane, as this administrator, and no account's route
        using var agent = _factory.WithKey(key);
        var administrators = await Testbed.Json(await agent.GetAsync($"{Lane}/queries/get-administrators"));
        var me = administrators.GetProperty("administrators").EnumerateArray().Single();
        Assert.That(me.GetProperty("adminId").GetString(), Is.EqualTo(_admin));
        Assert.That(me.GetProperty("self").GetBoolean(), Is.True);
        Assert.That(JsonSerializer.Serialize(administrators), Does.Not.Contain(AuthConstants.Sha256Hex(key)).And.Not.Contain(key), "never the key nor its hash");
        Assert.That((await agent.GetAsync($"/api/best/tenants/{Guid.NewGuid()}/queries/get-account")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    [Test]
    public async Task Each_lane_lists_its_own_commands_and_queries_and_the_agent_never_sees_what_only_the_administrator_sends()
    {
        using var session = _factory.WithAdminSession(_admin);
        Assert.That(await Names(await session.GetAsync($"{Lane}/commands"), "commands", "schema"),
            Is.EquivalentTo(new[] { "approve-admin-registration", "deny-admin-registration", "revoke-admin-key", "forget-apikey", "set-platform-setting", "onboard-node", "open-node", "close-node", "retire-node" }));
        var queries = await Names(await session.GetAsync($"{Lane}/queries"), "queries", "schema");
        Assert.That(queries, Does.Contain("get-administrators").And.Contain("get-admin-registration").And.Contain("get-platform-settings").And.Not.Contain("get-account"));
        Assert.That((await Testbed.Json(await session.GetAsync(Lane))).GetProperty("lane").GetString(), Is.EqualTo("admin"));

        using var agent = _factory.WithKey(await AdminKeyAsync());
        Assert.That(await Names(await agent.GetAsync($"{Lane}/commands"), "commands", "schema"),
            Is.EquivalentTo(new[] { "revoke-admin-key", "set-platform-setting", "onboard-node", "open-node", "close-node", "retire-node" }), "the fleet is the agent's to manage; approving an agent is the administrator's alone");

        // the recipes follow the commands: the agent is shown only how to end its own key
        Assert.That(await Names(await session.GetAsync($"{Lane}/workflows"), "workflows", "id"),
            Is.EquivalentTo(new[] { "io.windlet.workflows.approve-an-admin-agent", "io.windlet.workflows.revoke-this-admin-agent", "io.windlet.workflows.onboard-a-node", "io.windlet.workflows.take-a-node-off-the-market", "io.windlet.workflows.change-a-platform-setting" }));
        Assert.That(await Names(await agent.GetAsync($"{Lane}/workflows"), "workflows", "id"),
            Is.EquivalentTo(new[] { "io.windlet.workflows.revoke-this-admin-agent", "io.windlet.workflows.onboard-a-node", "io.windlet.workflows.take-a-node-off-the-market", "io.windlet.workflows.change-a-platform-setting" }));
        // and a catalogue entry links only a recipe the caller can open
        var lookup = (await Testbed.Json(await agent.GetAsync($"{Lane}/queries"))).GetProperty("queries").EnumerateArray().Single(q => q.GetProperty("schema").GetString() == "get-admin-registration");
        Assert.That(lookup.TryGetProperty("workflows", out _), Is.False, "the agent cannot open approve-an-admin-agent");
        Assert.That(await session.GetStringAsync($"{Lane}/queries/get-admin-registration/1.0"), Does.Contain("approve-an-admin-agent"));
        Assert.That(await agent.GetStringAsync($"{Lane}/queries/get-admin-registration/1.0"), Does.Not.Contain("approve-an-admin-agent"));

        // an account's lane lists nothing of the admin lane
        var person = Guid.NewGuid().ToString();
        using var personal = _factory.WithSession(person);
        var theirs = await Names(await personal.GetAsync($"/api/best/tenants/{person}/commands"), "commands", "schema");
        Assert.That(theirs, Has.None.Contains("admin"));
        Assert.That(await Names(await personal.GetAsync($"/api/best/tenants/{person}/queries"), "queries", "schema"), Has.None.Contains("admin"));
        Assert.That(await Names(await personal.GetAsync($"/api/best/tenants/{person}/workflows"), "workflows", "id"), Has.None.Contains("admin"));
    }

    [Test]
    public async Task An_agent_with_an_admin_key_cannot_approve_an_agent_and_cannot_name_another_administrator()
    {
        using var agent = _factory.WithKey(await AdminKeyAsync());
        using var http = _factory.CreateClient();
        var asked = await Testbed.Json(await http.PostAsync("/api/best/admin/auth/device", Testbed.Form(("client_id", "best-mcp"))));
        var userCode = asked.GetProperty("user_code").GetString()!;
        var pending = _factory.Accounting.Sent.Last(s => s.DataSchema!.ToString().StartsWith("request-admin-registration"));
        var registrationId = ((System.Text.Json.Nodes.JsonObject)pending.Data!)["CorrelationId"]!.GetValue<string>();

        var approved = await agent.PostAsync($"{Lane}/commands", Testbed.Envelope("approve-admin-registration", "ApproveAdminRegistration", new { CorrelationId = registrationId, UserCode = userCode }));
        Assert.That(approved.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), await approved.Content.ReadAsStringAsync());
        Assert.That((await Testbed.Json(approved)).GetProperty("error").GetProperty("message").GetString(), Does.Contain("administrator themselves"));
        Assert.That(_factory.Accounting.AdminRegistration(registrationId)!.Status, Is.EqualTo("pending"));

        var smuggled = await agent.PostAsync($"{Lane}/commands", Testbed.Envelope("revoke-admin-key", "RevokeAdminKey", new { CorrelationId = "someone-else", AdminId = "someone-else" }));
        Assert.That(smuggled.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), "an administrator speaks for themselves");
    }

    [Test]
    public async Task The_agent_revokes_its_own_admin_key_and_is_refused_from_the_next_call()
    {
        var key = await AdminKeyAsync();
        using var agent = _factory.WithKey(key);
        Assert.That((await agent.GetAsync($"{Lane}/queries/get-administrators")).StatusCode, Is.EqualTo(HttpStatusCode.OK));

        var revoked = await agent.PostAsync($"{Lane}/commands", Testbed.Envelope("revoke-admin-key", "RevokeAdminKey", new { }));
        Assert.That(revoked.StatusCode, Is.EqualTo(HttpStatusCode.Created), await revoked.Content.ReadAsStringAsync());
        Assert.That(_factory.Accounting.Administrator(_admin)!.KeyHash, Is.Null);
        var refused = await agent.GetAsync($"{Lane}/queries/get-administrators");
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That((await Testbed.Json(refused)).GetProperty("error").GetProperty("details").GetProperty("deviceAuthorizationUrl").GetString(), Does.EndWith("/api/best/admin/auth/device"),
            "the admin lane's challenge says how an administrator's agent registers again");
    }

    [Test]
    public async Task Once_the_administrators_have_no_project_of_their_own_their_session_and_key_open_nothing_and_an_approval_redeems_nothing()
    {
        var key = await AdminKeyAsync();

        using var http = _factory.CreateClient();
        var asked = await Testbed.Json(await http.PostAsync("/api/best/admin/auth/device", Testbed.Form(("client_id", "best-mcp"))));
        var deviceCode = asked.GetProperty("device_code").GetString()!;
        var userCode = asked.GetProperty("user_code").GetString()!;
        using var session = _factory.WithAdminSession(_admin);
        var shown = await Testbed.Json(await session.GetAsync($"{Lane}/queries/get-admin-registration?userCode={userCode}"));
        Assert.That((await session.PostAsync($"{Lane}/commands", Testbed.Envelope("approve-admin-registration", "ApproveAdminRegistration",
            new { CorrelationId = shown.GetProperty("registrationId").GetString(), UserCode = userCode }))).StatusCode, Is.EqualTo(HttpStatusCode.Created));

        _factory.Services.GetRequiredService<AppSettings>().AdminJwtSettings.Issuer = "";

        using var agent = _factory.WithKey(key);
        Assert.That((await agent.GetAsync($"{Lane}/queries/get-administrators")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), "the setting is read at every request");
        Assert.That((await session.GetAsync($"{Lane}/queries/get-administrators")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        var redeemed = await http.PostAsync("/api/best/auth/token", Testbed.Form(("grant_type", Grant), ("device_code", deviceCode), ("client_id", "best-mcp")));
        Assert.That((await Testbed.Json(redeemed)).GetProperty("error").GetString(), Is.EqualTo("access_denied"));
    }

    [Test]
    public async Task Forget_apikey_ends_any_administrators_key_named_by_email_or_id_from_the_platform_or_another_administrator_in_person()
    {
        var key = await AdminKeyAsync(email: "ada.admin@example.test");
        using var platform = _factory.AsPlatform();
        var forgotten = await platform.PostAsync($"{Lane}/commands", Testbed.Envelope("forget-apikey", "ForgetApiKey", new { User = " ADA.Admin@example.test " }));
        Assert.That(forgotten.StatusCode, Is.EqualTo(HttpStatusCode.Created), await forgotten.Content.ReadAsStringAsync());
        using (var agent = _factory.WithKey(key))
            Assert.That((await agent.GetAsync($"{Lane}/queries/get-fleet")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), "forgotten by email");

        key = await AdminKeyAsync();
        using var other = _factory.WithAdminSession(Guid.NewGuid().ToString());
        forgotten = await other.PostAsync($"{Lane}/commands", Testbed.Envelope("forget-apikey", "ForgetApiKey", new { User = _admin }));
        Assert.That(forgotten.StatusCode, Is.EqualTo(HttpStatusCode.Created), await forgotten.Content.ReadAsStringAsync());
        using (var agent = _factory.WithKey(key))
            Assert.That((await agent.GetAsync($"{Lane}/queries/get-fleet")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), "forgotten by id, by another administrator");
    }

    [Test]
    public async Task Forget_apikey_refuses_an_email_two_key_holders_share_and_ends_the_one_named_by_id()
    {
        var removed = Guid.NewGuid().ToString();
        var removedKey = await AdminKeyAsync(email: "sam@example.test", admin: removed);
        var currentKey = await AdminKeyAsync(email: "sam@example.test");
        using var platform = _factory.AsPlatform();
        var shared = await platform.PostAsync($"{Lane}/commands", Testbed.Envelope("forget-apikey", "ForgetApiKey", new { User = "sam@example.test" }));
        Assert.That(shared.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await shared.Content.ReadAsStringAsync(), Does.Contain("user id"));

        Assert.That((await platform.PostAsync($"{Lane}/commands", Testbed.Envelope("forget-apikey", "ForgetApiKey", new { User = removed }))).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        using (var agent = _factory.WithKey(removedKey))
            Assert.That((await agent.GetAsync($"{Lane}/queries/get-fleet")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        using (var agent = _factory.WithKey(currentKey))
            Assert.That((await agent.GetAsync($"{Lane}/queries/get-fleet")).StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    [Test]
    public async Task An_approved_admin_registration_whose_device_code_expired_gives_no_key()
    {
        using var http = _factory.CreateClient();
        var asked = await Testbed.Json(await http.PostAsync("/api/best/admin/auth/device", Testbed.Form(("client_id", "best-mcp"))));
        var userCode = asked.GetProperty("user_code").GetString()!;
        using var session = _factory.WithAdminSession(_admin);
        var registrationId = (await Testbed.Json(await session.GetAsync($"{Lane}/queries/get-admin-registration?userCode={userCode}"))).GetProperty("registrationId").GetString()!;
        Assert.That((await session.PostAsync($"{Lane}/commands", Testbed.Envelope("approve-admin-registration", "ApproveAdminRegistration",
            new { CorrelationId = registrationId, UserCode = userCode }))).StatusCode, Is.EqualTo(HttpStatusCode.Created));

        _factory.Accounting.ExpireAdminRegistration(registrationId);
        var redeemed = await http.PostAsync("/api/best/auth/token", Testbed.Form(("grant_type", Grant), ("device_code", asked.GetProperty("device_code").GetString()!), ("client_id", "best-mcp")));
        Assert.That(redeemed.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That((await Testbed.Json(redeemed)).GetProperty("error").GetString(), Is.EqualTo("expired_token"), "an approval left unclaimed past the code's life mints nothing");
    }

    [Test]
    public async Task Forget_apikey_refuses_a_user_holding_no_admin_key_and_is_no_agents_to_send()
    {
        using var platform = _factory.AsPlatform();
        var unknown = await platform.PostAsync($"{Lane}/commands", Testbed.Envelope("forget-apikey", "ForgetApiKey", new { User = "nobody@example.test" }));
        Assert.That(unknown.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await unknown.Content.ReadAsStringAsync(), Does.Contain("User"));

        var key = await AdminKeyAsync();
        using var agent = _factory.WithKey(key);
        Assert.That(await agent.GetStringAsync($"{Lane}/commands"), Does.Not.Contain("forget-apikey"));
        Assert.That((await agent.PostAsync($"{Lane}/commands", Testbed.Envelope("forget-apikey", "ForgetApiKey", new { User = _admin }))).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That((await agent.GetAsync($"{Lane}/queries/get-fleet")).StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    [Test]
    public async Task With_no_project_of_their_own_nobody_is_an_administrator_since_every_person_would_be()
    {
        _factory.Settings["AdminJwtSettings:Issuer"] = "";
        using var person = _factory.WithSession(_admin);
        Assert.That((await person.GetAsync($"{Lane}/queries/get-fleet")).StatusCode, Is.Not.EqualTo(HttpStatusCode.OK));

        using var http = _factory.CreateClient();
        var asked = await http.PostAsync("/api/best/admin/auth/device", Testbed.Form(("client_id", "best-mcp")));
        Assert.That(asked.StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable));
    }

    [Test]
    public async Task An_administrators_agent_reads_the_admin_feed_and_its_stream_ends_when_its_key_is_revoked()
    {
        var was = Api.Controllers.EventsController.KeepAlive;
        Api.Controllers.EventsController.KeepAlive = TimeSpan.FromMilliseconds(200);
        try
        {
            var key = await AdminKeyAsync();
            _factory.Events.Tell(Contracts.AdminFeed.Tenant, "NodeStatusChanged", new System.Text.Json.Nodes.JsonObject { ["node_id"] = "n-1", ["node"] = "lab-a", ["status"] = "closed" }, "n-1");
            using var agent = _factory.WithKey(key);
            var seen = await Testbed.ReadStreamAsync(agent, $"{Lane}/events/stream", e => e.Count >= 1, TimeSpan.FromSeconds(4), "0");
            Assert.That(seen.Select(e => e.Type()), Is.EqualTo(new[] { "NodeStatusChanged" }));
            Assert.That((await agent.GetAsync($"{Lane}/events")).StatusCode, Is.EqualTo(HttpStatusCode.OK));

            var started = DateTime.UtcNow;
            var reading = Testbed.ReadStreamAsync(agent, $"{Lane}/events/stream", _ => false, TimeSpan.FromSeconds(8));
            await Task.Delay(500);
            var revoked = await agent.PostAsync($"{Lane}/commands", Testbed.Envelope("revoke-admin-key", "RevokeAdminKey", new { }));
            Assert.That(revoked.StatusCode, Is.EqualTo(HttpStatusCode.Created), await revoked.Content.ReadAsStringAsync());
            Assert.That(await reading, Is.Empty);
            Assert.That(DateTime.UtcNow - started, Is.LessThan(TimeSpan.FromSeconds(6)), "the stream ended by itself once the key was revoked");
        }
        finally
        {
            Api.Controllers.EventsController.KeepAlive = was;
        }
    }

    [Test]
    public async Task An_administrators_session_and_agent_share_four_streams()
    {
        var key = await AdminKeyAsync();
        using var agent = _factory.WithKey(key);
        using var session = _factory.WithAdminSession(_admin);
        var held = new List<HttpResponseMessage>();
        try
        {
            foreach (var client in new[] { agent, session, agent, session })
                held.Add(await client.SendAsync(new HttpRequestMessage(HttpMethod.Get, $"{Lane}/events/stream"), HttpCompletionOption.ResponseHeadersRead));
            Assert.That(held.Select(h => h.StatusCode), Is.All.EqualTo(HttpStatusCode.OK));
            Assert.That((await agent.GetAsync($"{Lane}/events/stream")).StatusCode, Is.EqualTo(HttpStatusCode.TooManyRequests));
            Assert.That((await session.GetAsync($"{Lane}/events/stream")).StatusCode, Is.EqualTo(HttpStatusCode.TooManyRequests));
        }
        finally
        {
            foreach (var open in held) open.Dispose();
        }
    }

    [Test]
    public async Task Neither_lanes_credential_opens_the_other_lanes_route()
    {
        using var session = _factory.WithAdminSession(_admin);
        var account = await session.GetAsync($"/api/best/tenants/{Guid.NewGuid()}/queries/get-account");
        Assert.That(account.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), "an administrator's session opens no account's route");

        var person = Guid.NewGuid().ToString();
        using var personal = _factory.WithSession(person);
        Assert.That((await personal.GetAsync($"{Lane}/queries/get-administrators")).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), "a person's session opens no admin lane");

        var accountKey = await Testbed.KeyFor(_factory, person, "laptop");
        using var withAccountKey = _factory.WithKey(accountKey);
        var refused = await withAccountKey.GetAsync($"{Lane}/queries/get-administrators");
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), "an account's key opens no admin lane");
        Assert.That((await Testbed.Json(refused)).GetProperty("error").GetProperty("message").GetString(), Does.Contain("account's key"));

        using var platform = _factory.AsPlatform();
        Assert.That((await platform.GetAsync($"{Lane}/queries/get-administrators")).StatusCode, Is.EqualTo(HttpStatusCode.OK), "the platform reads every lane");
    }

    [Test]
    public async Task A_wrong_code_counts_against_the_administrator_and_five_refuse_the_window()
    {
        using var http = _factory.CreateClient();
        await http.PostAsync("/api/best/admin/auth/device", Testbed.Form(("client_id", "best-mcp")));
        var pending = _factory.Accounting.Sent.Last(s => s.DataSchema!.ToString().StartsWith("request-admin-registration"));
        var registrationId = ((System.Text.Json.Nodes.JsonObject)pending.Data!)["CorrelationId"]!.GetValue<string>();

        using var session = _factory.WithAdminSession(_admin);
        for (var i = 0; i < WrongCodes.Limit; i++)
        {
            var wrong = await session.PostAsync($"{Lane}/commands", Testbed.Envelope("deny-admin-registration", "DenyAdminRegistration", new { CorrelationId = registrationId, UserCode = "CDFG-HJKM" }));
            Assert.That(wrong.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), await wrong.Content.ReadAsStringAsync());
        }
        var limited = await session.GetAsync($"{Lane}/queries/get-admin-registration?userCode=CDFG-HJKM");
        Assert.That((int)limited.StatusCode, Is.EqualTo(429));
        Assert.That(_factory.Accounting.AdminRegistration(registrationId)!.Status, Is.EqualTo("pending"));
    }

    [Test]
    public async Task A_label_longer_than_the_administrator_reads_is_refused_naming_the_field_never_cut()
    {
        using var http = _factory.CreateClient();
        var asked = await http.PostAsync("/api/best/admin/auth/device", Testbed.Form(("client_id", "best-mcp"), ("agent_label", new string('a', 81))));
        Assert.That(asked.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        var refusal = await Testbed.Json(asked);
        Assert.That(refusal.GetProperty("error").GetString(), Is.EqualTo("invalid_request"));
        Assert.That(refusal.GetProperty("error_description").GetString(), Does.StartWith("agent_label is at most 80 characters"));
        Assert.That(_factory.Accounting.Sent, Has.None.Matches<CloudEventData.CloudEventRequest>(s => s.DataSchema!.ToString().StartsWith("request-admin-registration")), "nothing opened");
    }

    [Test]
    public async Task The_admin_manifest_names_the_admin_lane_and_the_admin_device_flow()
    {
        using var http = _factory.CreateClient();
        var manifest = await http.GetAsync("/.well-known/best/admin");
        Assert.That(manifest.StatusCode, Is.EqualTo(HttpStatusCode.OK), await manifest.Content.ReadAsStringAsync());
        var best = (await Testbed.Json(manifest)).GetProperty("best");
        Assert.That(best.GetProperty("authentication").GetProperty("deviceAuthorizationUrl").GetString(), Does.EndWith("/api/best/admin/auth/device"));
        Assert.That(best.GetProperty("authentication").GetProperty("tokenUrl").GetString(), Does.EndWith("/api/best/auth/token"));
        Assert.That(best.GetProperty("services").GetProperty("io.windlet.admin").GetProperty("http").GetProperty("endpoint").GetString(), Does.EndWith(Lane));
        Assert.That(best.GetProperty("capabilities").EnumerateArray().Select(c => c.GetProperty("name").GetString()),
            Is.EquivalentTo(new[] { "io.best.agents.commands", "io.best.agents.queries", "io.best.agents.workflows", "io.best.agents.events" }));
    }
}
