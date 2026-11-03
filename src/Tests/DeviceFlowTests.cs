using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Windlet.Services;

namespace Windlet.Tests;

/// <summary>
/// Agent registration the BEST way (RFC 8628) over the real pipeline: the agent asks at the device endpoint with no credential
/// and is answered a device code, a short code and a link; the person, signed in with Hanko on their own account, reads what the
/// code names and approves; the token endpoint redeems the device code once for the account's key. What must never hold: an
/// agent approving itself, or a key opening another account.
/// </summary>
[TestFixture]
public class DeviceFlowTests
{
    private const string Grant = "urn:ietf:params:oauth:grant-type:device_code";
    private WindletServerFactory _factory = null!;
    private HttpClient _http = null!;

    [SetUp]
    public void SetUp()
    {
        _factory = new WindletServerFactory();
        _http = _factory.CreateClient();
    }

    [TearDown]
    public void TearDown()
    {
        _http.Dispose();
        _factory.Dispose();
    }

    private Task<HttpResponseMessage> Ask(params (string Key, string Value)[] form) => _http.PostAsync("/api/best/auth/device", Testbed.Form(form));

    private Task<HttpResponseMessage> Redeem(string deviceCode) =>
        _http.PostAsync("/api/best/auth/token", Testbed.Form(("grant_type", Grant), ("device_code", deviceCode), ("client_id", "best-mcp")));

    private async Task<HttpResponseMessage> Decide(string person, string schema, string type, string registrationId, string code)
    {
        using var session = _factory.WithSession(person);
        return await session.PostAsync($"/api/best/tenants/{person}/commands",
            Testbed.Envelope(schema, type, new { CorrelationId = registrationId, TenantId = person, UserCode = code }));
    }

    [Test]
    public async Task An_agent_registers_the_person_approves_and_the_device_code_is_redeemed_once_for_a_key_that_opens_that_account_alone()
    {
        var person = Guid.NewGuid().ToString();

        // 1. the agent asks, with no credential, naming the connection the person chose
        var asked = await Ask(("client_id", "best-mcp"), ("connection", "windlet-dev"), ("agent_label", "Claude on Ada's laptop"));
        Assert.That(asked.StatusCode, Is.EqualTo(HttpStatusCode.OK), await asked.Content.ReadAsStringAsync());
        Assert.That(asked.Headers.CacheControl!.NoStore, Is.True);
        var answer = await Testbed.Json(asked);
        var deviceCode = answer.GetProperty("device_code").GetString()!;
        var userCode = answer.GetProperty("user_code").GetString()!;
        Assert.That(answer.GetProperty("note").GetString(), Is.EqualTo(SignInGuidance.Device), "the spec's device text, untouched");
        Assert.That(answer.GetProperty("verification_uri_complete").GetString(), Does.StartWith("https://windlet.test/activate?code=").And.Not.Contain(deviceCode));
        Assert.That(answer.GetProperty("interval").GetInt32(), Is.EqualTo(1));
        Assert.That(deviceCode, Has.Length.GreaterThanOrEqualTo(40).And.Not.EqualTo(userCode));
        Assert.That(UserCode.IsValid(userCode), Is.True);

        // 2. before the approval the poll says pending, and a poll faster than the interval is slowed down
        var pending = await Testbed.Json(await Redeem(deviceCode));
        Assert.That(pending.GetProperty("error").GetString(), Is.EqualTo("authorization_pending"));
        Assert.That((await Testbed.Json(await Redeem(deviceCode))).GetProperty("error").GetString(), Is.EqualTo("slow_down"));

        // 3. the person, signed in on their own account, reads what the code names and approves
        using var session = _factory.WithSession(person);
        var shown = await session.GetAsync($"/api/best/tenants/{person}/queries/get-registration?userCode={userCode}");
        Assert.That(shown.StatusCode, Is.EqualTo(HttpStatusCode.OK), await shown.Content.ReadAsStringAsync());
        var registration = await Testbed.Json(shown);
        Assert.That(registration.GetProperty("agentLabel").GetString(), Is.EqualTo("Claude on Ada's laptop"));
        Assert.That(registration.GetProperty("connection").GetString(), Is.EqualTo("windlet-dev"));
        var registrationId = registration.GetProperty("registrationId").GetString()!;
        var approved = await Decide(person, "approve-registration", "ApproveRegistration", registrationId, userCode);
        Assert.That(approved.StatusCode, Is.EqualTo(HttpStatusCode.Created), await approved.Content.ReadAsStringAsync());

        // 4. the token endpoint answers the key once, with the credential block
        await Task.Delay(1100);
        var redeemed = await Redeem(deviceCode);
        Assert.That(redeemed.StatusCode, Is.EqualTo(HttpStatusCode.OK), await redeemed.Content.ReadAsStringAsync());
        var token = await Testbed.Json(redeemed);
        var key = token.GetProperty("access_token").GetString()!;
        Assert.That(token.GetProperty("token_type").GetString(), Is.EqualTo("apikey"));
        Assert.That(token.GetProperty("auth_header").GetString(), Is.EqualTo("X-Api-Key"));
        Assert.That(token.GetProperty("tenant_id").GetString(), Is.EqualTo(person));
        Assert.That(token.GetProperty("name").GetString(), Is.EqualTo("windlet-dev"), "the connection's name, given back");
        Assert.That(token.GetProperty("note").GetString(), Does.StartWith(SignInGuidance.Token));
        Assert.That(token.GetProperty("mcp").GetProperty("mcpServers").TryGetProperty("windlet-dev", out var entry), Is.True, "the mcp entry is keyed by the name");
        Assert.That(entry.GetProperty("env").GetProperty("BEST_WINDLET_API_KEY").GetString(), Is.EqualTo("<access_token>"), "the mcp block names where the key goes, never the key");
        Assert.That(token.GetProperty("note").GetString(), Does.Not.Contain(key));
        Assert.That(token.GetProperty("note").GetString(), Does.Contain("<access_token>").And.Contain("never appears in a command").And.Contain("reads the credential from where you saved it and puts it in that place"));
        Assert.That(Regex.Matches(token.GetRawText(), Regex.Escape(key)).Count, Is.EqualTo(1), "the key appears in access_token alone");
        Assert.That(token.GetProperty("http").GetRawText(), Does.Not.Contain(key));

        await Task.Delay(1100);
        Assert.That((await Testbed.Json(await Redeem(deviceCode))).GetProperty("error").GetString(), Is.EqualTo("invalid_grant"), "redeemed once");

        // 5. the key opens that account, and that account alone
        using var agent = _factory.WithKey(key);
        var account = await agent.GetAsync($"/api/best/tenants/{person}/queries/get-account");
        Assert.That(account.StatusCode, Is.EqualTo(HttpStatusCode.OK), await account.Content.ReadAsStringAsync());
        var view = await Testbed.Json(account);
        Assert.That(view.GetProperty("account_id").GetString(), Is.EqualTo(person));
        Assert.That(view.GetProperty("keys").EnumerateArray().Single(k => k.GetProperty("kind").GetString() == "agent").GetProperty("label").GetString(), Is.EqualTo("Claude on Ada's laptop"), "named for what holds it: two machines can share a connection's name");
        Assert.That((await agent.GetAsync($"/api/best/tenants/{Guid.NewGuid()}/queries/get-account")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), "a key resolves against the route's account alone");
    }

    private async Task<(string DeviceCode, string RegistrationId, string UserCode)> Asked(string person, string label)
    {
        var answer = await Testbed.Json(await Ask(("client_id", "best-mcp"), ("connection", "windlet-dev"), ("agent_label", label)));
        var userCode = answer.GetProperty("user_code").GetString()!;
        using var session = _factory.WithSession(person);
        var registrationId = (await Testbed.Json(await session.GetAsync($"/api/best/tenants/{person}/queries/get-registration?userCode={userCode}"))).GetProperty("registrationId").GetString()!;
        return (answer.GetProperty("device_code").GetString()!, registrationId, userCode);
    }

    private async Task<string> SignedIn(string person, string label)
    {
        var (deviceCode, registrationId, userCode) = await Asked(person, label);
        var approved = await Decide(person, "approve-registration", "ApproveRegistration", registrationId, userCode);
        Assert.That(approved.StatusCode, Is.EqualTo(HttpStatusCode.Created), await approved.Content.ReadAsStringAsync());
        var token = await Redeem(deviceCode);
        Assert.That(token.StatusCode, Is.EqualTo(HttpStatusCode.OK), await token.Content.ReadAsStringAsync());
        return (await Testbed.Json(token)).GetProperty("access_token").GetString()!;
    }

    [Test]
    public async Task Two_machines_under_one_connection_name_each_sign_in_and_neither_cuts_off_the_other()
    {
        var person = Guid.NewGuid().ToString();
        var one = await SignedIn(person, "best-cli on one");
        var two = await SignedIn(person, "best-cli on two");

        using var withOne = _factory.WithKey(one);
        using var withTwo = _factory.WithKey(two);
        Assert.That((await withOne.GetAsync($"/api/best/tenants/{person}/queries/get-orders")).StatusCode, Is.EqualTo(HttpStatusCode.OK), "the earlier sign-in still opens the account");
        Assert.That((await withTwo.GetAsync($"/api/best/tenants/{person}/queries/get-orders")).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var view = await Testbed.Json(await withTwo.GetAsync($"/api/best/tenants/{person}/queries/get-account"));
        var agents = view.GetProperty("keys").EnumerateArray().Where(k => k.GetProperty("kind").GetString() == "agent").ToList();
        Assert.That(agents.Select(k => k.GetProperty("label").GetString()), Is.EquivalentTo(new[] { "best-cli on one", "best-cli on two" }));
        Assert.That(agents.Select(k => k.GetProperty("id").GetString()).Distinct().Count(), Is.EqualTo(2));
    }

    [Test]
    public async Task A_sign_in_past_the_most_keys_is_refused_at_approval_saying_what_to_do_and_a_person_still_holds_their_place()
    {
        var person = Guid.NewGuid().ToString();
        for (var i = 0; i < Windlet.Contracts.Model.Platform.Account.MaxAgentKeys; i++) await Testbed.KeyFor(_factory, person, $"key {i}");

        var (_, registrationId, userCode) = await Asked(person, "one too many");
        var refused = await Decide(person, "approve-registration", "ApproveRegistration", registrationId, userCode);
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), await refused.Content.ReadAsStringAsync());
        Assert.That(await refused.Content.ReadAsStringAsync(), Does.Contain("Revoke one first"));

        using var session = _factory.WithSession(person);
        var revoked = await session.PostAsync($"/api/best/tenants/{person}/commands",
            Testbed.Envelope("revoke-api-key", "RevokeApiKey", new { TenantId = person, KeyId = _factory.Accounting.Account(person)!.ApiKeys[0].Id }));
        Assert.That(revoked.StatusCode, Is.EqualTo(HttpStatusCode.Created), await revoked.Content.ReadAsStringAsync());
        var approved = await Decide(person, "approve-registration", "ApproveRegistration", registrationId, userCode);
        Assert.That(approved.StatusCode, Is.EqualTo(HttpStatusCode.Created), "room made, the same code goes through: " + await approved.Content.ReadAsStringAsync());
    }

    [Test]
    public async Task An_account_that_filled_up_after_approving_is_told_at_the_token_and_no_key_is_minted()
    {
        var person = Guid.NewGuid().ToString();
        var (deviceCode, registrationId, userCode) = await Asked(person, "approved in time");
        var approved = await Decide(person, "approve-registration", "ApproveRegistration", registrationId, userCode);
        Assert.That(approved.StatusCode, Is.EqualTo(HttpStatusCode.Created), await approved.Content.ReadAsStringAsync());
        for (var i = 0; i < Windlet.Contracts.Model.Platform.Account.MaxAgentKeys; i++) await Testbed.KeyFor(_factory, person, $"key {i}");

        var refused = await Redeem(deviceCode);
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), await refused.Content.ReadAsStringAsync());
        var body = await Testbed.Json(refused);
        Assert.That(body.GetProperty("error").GetString(), Is.EqualTo("access_denied"));
        Assert.That(body.GetProperty("error_description").GetString(), Does.Contain("Revoke one first"));
        Assert.That(_factory.Accounting.Account(person)!.ApiKeys, Has.Count.EqualTo(Windlet.Contracts.Model.Platform.Account.MaxAgentKeys), "no claim went");
    }

    [Test]
    public async Task A_claim_that_found_the_account_full_ends_the_polling_saying_to_revoke_one()
    {
        var person = Guid.NewGuid().ToString();
        var (deviceCode, registrationId, userCode) = await Asked(person, "raced to the last place");
        var approved = await Decide(person, "approve-registration", "ApproveRegistration", registrationId, userCode);
        Assert.That(approved.StatusCode, Is.EqualTo(HttpStatusCode.Created), await approved.Content.ReadAsStringAsync());

        // The claim waits in Accounting's queue while the account fills, so it lands on an account with no room.
        _factory.Accounting.Applies = false;
        var waiting = await Testbed.Json(await Redeem(deviceCode));
        Assert.That(waiting.GetProperty("error").GetString(), Is.EqualTo("authorization_pending"));
        _factory.Accounting.FillKeys(person);
        _factory.Accounting.Deliver();

        await Task.Delay(1100);
        var refused = await Testbed.Json(await Redeem(deviceCode));
        Assert.That(refused.GetProperty("error").GetString(), Is.EqualTo("access_denied"), refused.GetRawText());
        Assert.That(refused.GetProperty("error_description").GetString(), Does.Contain("Revoke one first"));
        Assert.That(_factory.Accounting.Registration(registrationId)!.Status, Is.EqualTo(Windlet.Contracts.Model.Platform.RegistrationStatus.Approved));
    }

    [Test]
    public async Task A_denied_registration_ends_in_access_denied_and_a_wrong_code_is_counted_against_the_person()
    {
        var person = Guid.NewGuid().ToString();
        var answer = await Testbed.Json(await Ask(("client_id", "best-mcp")));
        var deviceCode = answer.GetProperty("device_code").GetString()!;
        var userCode = answer.GetProperty("user_code").GetString()!;
        using var session = _factory.WithSession(person);
        var registrationId = (await Testbed.Json(await session.GetAsync($"/api/best/tenants/{person}/queries/get-registration?userCode={userCode}"))).GetProperty("registrationId").GetString()!;

        var wrong = await Decide(person, "approve-registration", "ApproveRegistration", registrationId, "CDFG-HJKM");
        Assert.That(wrong.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "a code that is not the registration's is a wrong code, and says nothing more");

        var denied = await Decide(person, "deny-registration", "DenyRegistration", registrationId, userCode);
        Assert.That(denied.StatusCode, Is.EqualTo(HttpStatusCode.Created), await denied.Content.ReadAsStringAsync());
        Assert.That((await Testbed.Json(await Redeem(deviceCode))).GetProperty("error").GetString(), Is.EqualTo("access_denied"));
    }

    [Test]
    public async Task An_agent_never_approves_an_agent_and_the_catalogue_does_not_offer_it_the_decision()
    {
        var person = Guid.NewGuid().ToString();
        var key = await Testbed.KeyFor(_factory, person);
        var answer = await Testbed.Json(await Ask(("client_id", "best-mcp")));
        var userCode = answer.GetProperty("user_code").GetString()!;
        using var session = _factory.WithSession(person);
        var registrationId = (await Testbed.Json(await session.GetAsync($"/api/best/tenants/{person}/queries/get-registration?userCode={userCode}"))).GetProperty("registrationId").GetString()!;

        using var agent = _factory.WithKey(key);
        var refused = await agent.PostAsync($"/api/best/tenants/{person}/commands",
            Testbed.Envelope("approve-registration", "ApproveRegistration", new { CorrelationId = registrationId, TenantId = person, UserCode = userCode }));
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), await refused.Content.ReadAsStringAsync());
        Assert.That((await Testbed.Json(refused)).GetProperty("error").GetProperty("code").GetString(), Is.EqualTo("OPERATION_NOT_ALLOWED"));

        var names = (await Testbed.Json(await agent.GetAsync($"/api/best/tenants/{person}/commands"))).GetProperty("commands").EnumerateArray().Select(c => c.GetProperty("schema").GetString()).ToList();
        Assert.That(names, Does.Not.Contain("approve-registration").And.Not.Contain("generate-api-key").And.Not.Contain("register-node"));
        Assert.That(names, Does.Contain("run-job").And.Contain("stop-job").And.Contain("revoke-api-key"));
        var personSees = (await Testbed.Json(await session.GetAsync($"/api/best/tenants/{person}/commands"))).GetProperty("commands").EnumerateArray().Select(c => c.GetProperty("schema").GetString()).ToList();
        Assert.That(personSees, Does.Contain("approve-registration").And.Contain("register-node").And.Not.Contain("report-facts").And.Not.Contain("claim-registration"));
    }

    [Test]
    public async Task The_endpoints_refuse_what_is_not_theirs_in_RFC_words()
    {
        var unknown = await Redeem("not-a-code-anyone-was-given");
        Assert.That(unknown.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That((await Testbed.Json(unknown)).GetProperty("error").GetString(), Is.EqualTo("invalid_grant"));

        var json = await _http.PostAsync("/api/best/auth/device", new StringContent("{\"client_id\":\"x\"}", System.Text.Encoding.UTF8, "application/json"));
        Assert.That(json.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That((await Testbed.Json(json)).GetProperty("error").GetString(), Is.EqualTo("invalid_request"));

        var badName = await Ask(("client_id", "best-mcp"), ("connection", "Not A Name"));
        Assert.That(badName.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That((await Testbed.Json(badName)).GetProperty("error_description").GetString(), Does.Contain("lowercase"));

        var noClient = await Ask(("agent_label", "x"));
        Assert.That((await Testbed.Json(noClient)).GetProperty("error").GetString(), Is.EqualTo("invalid_request"));
    }

    [Test]
    public async Task The_exchanged_token_reads_and_never_writes()
    {
        var person = Guid.NewGuid().ToString();
        var key = await Testbed.KeyFor(_factory, person);
        var exchanged = await _http.PostAsync("/api/best/auth/token", Testbed.Form(("grant_type", "client_credentials"), ("client_id", person), ("client_secret", key)));
        Assert.That(exchanged.StatusCode, Is.EqualTo(HttpStatusCode.OK), await exchanged.Content.ReadAsStringAsync());
        var token = (await Testbed.Json(exchanged)).GetProperty("access_token").GetString()!;

        var read = await _http.GetAsync($"/api/best/tenants/{person}/queries/get-account?access_token={token}");
        Assert.That(read.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(read.Headers.CacheControl!.NoStore, Is.True);

        using var bearer = _factory.CreateClient();
        bearer.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        var write = await bearer.PostAsync($"/api/best/tenants/{person}/commands", Testbed.Envelope("revoke-api-key", "RevokeApiKey", new { TenantId = person }));
        Assert.That(write.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
    }
}
