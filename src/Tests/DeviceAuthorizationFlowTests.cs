using Api.Baas.Auth;
using Contracts.Model.Accounting;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Services;
using System.Net;
using System.Text.Json;
using Tests.Fakes;

namespace Tests;

/// <summary>
/// Agent registration the BEST 0.9.11 way, over the real BaaS pipeline: the manifest declares the device authorization
/// endpoint; an agent with no credential posts there and is answered at once with a device code THIS service generated,
/// a short code and a link; the person approves on the activation page (simulated the way the Accounting projection
/// lands it); the token endpoint redeems the device code, once, for the account's key and its tenant id.
/// What must never hold: the registration's id working as the secret.
/// </summary>
[TestFixture]
public class DeviceAuthorizationFlowTests
{
    private const string Tenant = "0b9d2f6e-7c1a-4e58-9a3b-5d4c3b2a1f00";
    private const string Grant = "urn:ietf:params:oauth:grant-type:device_code";

    private BaasServerFactory _factory = null!;
    private HttpClient _http = null!;

    [SetUp]
    public void SetUp()
    {
        _factory = new BaasServerFactory(new FakeDataReader { FakeUserProfile = new UserProfile { Id = Tenant, LicenseName = "Beta", Email = "a@example.com" } });
        _http = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
    }

    [TearDown]
    public void TearDown()
    {
        _http.Dispose();
        _factory.Dispose();
    }

    private static async Task<JsonElement> Json(HttpResponseMessage r) => JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;

    private static FormUrlEncodedContent Form(params (string Key, string Value)[] pairs) => new(pairs.ToDictionary(p => p.Key, p => p.Value));

    /// <summary>Every string value in a JSON document, depth first (the raw text would escape characters).</summary>
    private static IEnumerable<string> StringValues(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.String => new[] { e.GetString()! },
        JsonValueKind.Object => e.EnumerateObject().SelectMany(p => StringValues(p.Value)),
        JsonValueKind.Array => e.EnumerateArray().SelectMany(StringValues),
        _ => Array.Empty<string>()
    };

    /// <summary>The endpoint waits for the registration to be readable: land it (pending, with a user code) as the projection would.</summary>
    private async Task<(HttpResponseMessage Response, RegistrationDto Registration)> Ask(params (string Key, string Value)[] form)
    {
        var before = InMemoryMessageSender.GetAllRequests().Count;
        var asked = _http.PostAsync("/api/best/auth/device", Form(form));
        CloudEventData.CloudEventRequest? sent = null;
        for (var i = 0; i < 100 && sent is null; i++)
        {
            await Task.Delay(50);
            sent = InMemoryMessageSender.GetAllRequests().Skip(before).LastOrDefault(m => m.Type == "RequestRegistration");
        }
        Assert.That(sent, Is.Not.Null, "the endpoint makes the SAME registration request-registration makes");
        var data = JsonDocument.Parse(sent!.Data!.ToString()!).RootElement;
        var registration = new RegistrationDto
        {
            Id = data.GetProperty("CorrelationId").GetString()!, Status = RegistrationStatus.Pending, UserCode = UserCode.Mint(),
            AgentLabel = data.GetProperty("AgentLabel").GetString()!, ExpiresAt = DateTime.UtcNow.AddMinutes(15), CreatedAt = DateTime.UtcNow
        };
        _factory.Reader.Registrations.Add(registration);
        return (await asked, registration);
    }

    private Task<HttpResponseMessage> Redeem(string deviceCode) =>
        _http.PostAsync("/api/best/auth/token", Form(("grant_type", Grant), ("device_code", deviceCode), ("client_id", "best-mcp")));

    // Measured 2026-09-24: an assistant saves the token answer unread, so what it must do with the key - wire its client's MCP
    // configuration - is said in the answer it does read, with the key as a placeholder to fill from the saved answer.
    [Test]
    public async Task The_device_answer_says_how_to_make_the_connection_last_with_the_key_as_a_placeholder()
    {
        var (asked, _) = await Ask(("client_id", "test"));
        Assert.That(asked.StatusCode, Is.EqualTo(HttpStatusCode.OK), await asked.Content.ReadAsStringAsync());
        var body = JsonDocument.Parse(await asked.Content.ReadAsStringAsync()).RootElement;
        Assert.That(body.GetProperty("note").GetString(), Is.EqualTo(global::Services.Queries.SignInGuidance.Device), "the spec's device text, untouched");
        var then = body.GetProperty("then");
        Assert.That(then.GetProperty("note").GetString(), Does.Contain("~/.copilot/mcp-config.json").And.Contain("replacing <access_token>").And.Contain("restart"));
        Assert.That(then.GetProperty("note").GetString(), Does.Contain(global::Services.Queries.OnboardingText.ClientConfigurations), "the person's own files, never the project's");
        Assert.That(then.GetProperty("note").GetString(), Does.StartWith("Save the token answer outside the project"), "said before the poll that saves it");
        Assert.That(then.GetProperty("note").GetString(), Does.EndWith("/workflows/io.synion.workflows.welcome)."), "the sign-in ends in the welcome");
        var entry = then.GetProperty("mcpServers").GetProperty("localhost");
        Assert.That(entry.GetProperty("command").GetString(), Is.EqualTo("npx"), "the generic reference server");
        Assert.That(entry.GetProperty("env").GetProperty("BEST_SYNION_API_KEY").GetString(), Is.EqualTo("<access_token>"), "a placeholder: no secret exists yet");
        Assert.That(then.GetProperty("remote").GetProperty("url").GetString(), Does.EndWith("/mcp"));
        Assert.That(then.GetProperty("note").GetString(), Does.Not.Contain("--header"), "no command line ever carries the key");
    }

    [Test]
    public async Task The_manifest_declares_the_endpoint_beside_the_token_endpoint()
    {
        var auth = (await Json(await _http.GetAsync("/.well-known/best"))).GetProperty("best").GetProperty("authentication");
        Assert.That(auth.GetProperty("deviceAuthorizationUrl").GetString(), Does.EndWith("/api/best/auth/device"));
        Assert.That(auth.GetProperty("tokenUrl").GetString(), Does.EndWith("/api/best/auth/token"));
        // BEST 0.9.14: wherever the device flow is declared the sign-in guidance comes with it, verbatim - root and tenant.
        Assert.That(auth.GetProperty("note").GetString(), Is.EqualTo(global::Services.Queries.SignInGuidance.Manifest));
        var tenant = (await Json(await _http.GetAsync($"/.well-known/best/{Tenant}"))).GetProperty("best").GetProperty("authentication");
        Assert.That(tenant.GetProperty("deviceAuthorizationUrl").GetString(), Does.EndWith("/api/best/auth/device"));
        Assert.That(tenant.GetProperty("note").GetString(), Is.EqualTo(global::Services.Queries.SignInGuidance.Manifest));
    }

    [Test]
    public async Task An_agent_registers_the_person_approves_and_the_device_code_is_redeemed_once()
    {
        // 1. the agent asks — no credential
        var (response, registration) = await Ask(("client_id", "best-mcp"), ("agent_label", "Claude on Ada's laptop"));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), await response.Content.ReadAsStringAsync());
        Assert.That(response.Headers.CacheControl!.NoStore, Is.True);
        var answer = await Json(response);
        var deviceCode = answer.GetProperty("device_code").GetString()!;
        Assert.That(registration.AgentLabel, Is.EqualTo("Claude on Ada's laptop"), "the person reads the label the agent gave");

        // 2. what the person is shown carries the user code and nothing that redeems
        Assert.That(answer.GetProperty("user_code").GetString(), Is.EqualTo(registration.UserCode));
        Assert.That(answer.GetProperty("verification_uri_complete").GetString(), Does.Contain(Uri.EscapeDataString(registration.UserCode)).And.Not.Contain(deviceCode));
        Assert.That(answer.GetProperty("expires_in").GetInt32(), Is.InRange(1, 15 * 60));
        Assert.That(answer.GetProperty("interval").GetInt32(), Is.GreaterThan(0));
        Assert.That(answer.GetProperty("note").GetString(), Is.EqualTo(global::Services.Queries.SignInGuidance.Device),
            "BEST 0.9.14: give the person the link, never open it, save the token answer unprinted - in the spec's words");

        // 3. the device code is a secret of its own: long, not the user code, and nothing to do with the registration's id
        Assert.That(deviceCode, Has.Length.GreaterThanOrEqualTo(40));
        Assert.That(deviceCode, Is.Not.EqualTo(registration.UserCode).And.Not.Contain(registration.Id));
        Assert.That(Guid.TryParse(deviceCode, out _), Is.False);

        // 4. before the person acts: pending, and a second poll inside the interval is told to slow down
        Assert.That((await Json(await Redeem(deviceCode))).GetProperty("error").GetString(), Is.EqualTo("authorization_pending"));
        Assert.That((await Json(await Redeem(deviceCode))).GetProperty("error").GetString(), Is.EqualTo("slow_down"));

        // 5. the registration's id is an identifier, not a credential: it redeems nothing, approved or not
        registration.Status = RegistrationStatus.Approved; registration.TenantId = Tenant; registration.ApprovedAt = DateTime.UtcNow;
        Assert.That((await Json(await Redeem(registration.Id))).GetProperty("error").GetString(), Is.EqualTo("invalid_grant"));
        Assert.That(InMemoryMessageSender.GetAllRequests().Any(m => m.Type == "ClaimRegistration" && m.Data!.ToString()!.Contains(registration.Id)), Is.False, "no key was minted for the id");

        // 6. the device code, after the approval: the account's key and its tenant id. The hash lands while the exchange waits for it.
        await Task.Delay(1100);
        var before = InMemoryMessageSender.GetAllRequests().Count;
        var exchange = Redeem(deviceCode);
        CloudEventData.CloudEventRequest? claim = null;
        for (var i = 0; i < 100 && claim is null; i++)
        {
            await Task.Delay(50);
            claim = InMemoryMessageSender.GetAllRequests().Skip(before).LastOrDefault(m => m.Type == "ClaimRegistration");
        }
        Assert.That(claim, Is.Not.Null);
        _factory.Reader.FakeUserProfile!.Hash = JsonDocument.Parse(claim!.Data!.ToString()!).RootElement.GetProperty("KeyHash").GetString()!;
        var issued = await exchange;
        Assert.That(issued.StatusCode, Is.EqualTo(HttpStatusCode.OK), await issued.Content.ReadAsStringAsync());
        var token = await Json(issued);
        Assert.That(AuthConstants.Sha256Hex(token.GetProperty("access_token").GetString()!), Is.EqualTo(_factory.Reader.FakeUserProfile.Hash));
        Assert.That(token.GetProperty("tenant_id").GetString(), Is.EqualTo(Tenant));
        Assert.That(token.GetProperty("token_type").GetString(), Is.EqualTo("apikey"));
        Assert.That(token.GetProperty("auth_header").GetString(), Is.EqualTo(AuthConstants.ApiKeyHeaderName));

        // 7. the answer is the credential block: the rule that comes with the key, and both ways to use it (an MCP
        //    client's configuration, direct HTTP) — the consumer decides which
        var key = token.GetProperty("access_token").GetString()!;
        Assert.That(token.EnumerateObject().Select(p => p.Name), Is.EquivalentTo(new[]
            { "access_token", "token_type", "auth_header", "tenant_id", "endpoint", "manifest", "ready_check", "note", "mcp", "http" }));
        Assert.That(token.GetProperty("note").GetString(), Does.StartWith(global::Services.Queries.SignInGuidance.Token), "the spec's token text, verbatim and first");
        Assert.That(token.GetProperty("note").GetString(), Does.Contain(global::Services.Queries.OnboardingText.KeySecrecy));
        Assert.That(token.GetProperty("note").GetString(), Does.Contain("never by pasting the key").And.Contain("FIRST, MAKE IT LAST").And.Contain("~/.copilot/mcp-config.json"),
            "offered a choice, every plain assistant took http and the connection died with the conversation");
        Assert.That(token.GetProperty("mcp").GetProperty("note").GetString(), Does.Contain("never by pasting the key"), "the MCP entry is written from the saved answer");
        Assert.That(token.GetProperty("http").GetProperty("note").GetString(), Does.Contain("never written into the command"), "direct calls read the key, never paste it");
        Assert.That(token.GetProperty("mcp").GetProperty("mcpServers").EnumerateObject().Select(p => p.Name), Is.EqualTo(new[] { "localhost" }),
            "0.9.15: one entry, named after this host");
        Assert.That(token.GetProperty("note").GetString(), Does.Contain("under the name the person gave this service"), "0.9.15: the entry is kept under the person's name");
        // the entry is the GENERIC reference server, run by the client with the key in its environment (what worked before 21-09)
        var env = token.GetProperty("mcp").GetProperty("mcpServers").GetProperty("localhost").GetProperty("env");
        Assert.That(env.GetProperty("BEST_SYNION_API_KEY").GetString(), Is.EqualTo(key));
        Assert.That(env.GetProperty("BEST_SYNION_TENANT_ID").GetString(), Is.EqualTo(Tenant));
        Assert.That(token.GetProperty("mcp").GetProperty("remote").GetProperty("headers").GetProperty(AuthConstants.ApiKeyHeaderName).GetString(), Is.EqualTo("<access_token>"),
            "the hosted door is the alternative, with a placeholder: the key is written exactly twice");
        Assert.That(token.GetProperty("mcp").GetProperty("note").GetString(), Does.Contain("~/.copilot/mcp-config.json").And.Contain("MAKE IT LAST"),
            "the note says WHERE the client's configuration is: told only to add it, Copilot kept the key in a file of its own");
        foreach (var note in new[] { token.GetProperty("note").GetString(), token.GetProperty("mcp").GetProperty("note").GetString() })
            Assert.That(note, Does.Contain(global::Services.Queries.OnboardingText.ClientConfigurations), "the person's own files, never the project's");
        Assert.That(token.GetProperty("note").GetString(), Does.Contain($"/api/best/tenants/{Tenant}/workflows/io.synion.workflows.welcome"), "then the welcome");
        Assert.That(token.GetProperty("http").GetProperty("header").GetString(), Is.EqualTo($"{AuthConstants.ApiKeyHeaderName}: <access_token>"));
        Assert.That(token.GetProperty("http").GetProperty("docs").GetString(), Is.EqualTo(new Uri(token.GetProperty("endpoint").GetString()!).GetLeftPart(UriPartial.Authority) + "/docs"),
            "the documentation is on the host that answered, as every other address of the answer: an agent signed in on either name stays on it");
        Assert.That(StringValues(token).Where(v => v.Contains(key)).ToList(), Is.EqualTo(new[] { key, key }),
            "the key appears where it is used — the credential and the MCP entry — never in the prose or the examples");

        // 8. a device code is redeemed once
        await Task.Delay(1100);
        Assert.That((await Json(await Redeem(deviceCode))).GetProperty("error").GetString(), Is.EqualTo("invalid_grant"));
    }

    [Test]
    public async Task A_denied_registration_ends_the_device_code()
    {
        var (response, registration) = await Ask(("client_id", "best-mcp"));
        var deviceCode = (await Json(response)).GetProperty("device_code").GetString()!;
        Assert.That(registration.AgentLabel, Is.EqualTo("best-mcp"), "an agent that gives no label is named by its software");
        registration.Status = RegistrationStatus.Denied; registration.DeniedAt = DateTime.UtcNow;
        Assert.That((await Json(await Redeem(deviceCode))).GetProperty("error").GetString(), Is.EqualTo("access_denied"));
    }

    [Test]
    public async Task An_unknown_device_code_is_a_bad_grant_and_the_grant_type_is_served()
    {
        var unknown = await Redeem("best-validate-unknown-1758450000000");
        Assert.That(unknown.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That((await Json(unknown)).GetProperty("error").GetString(), Is.EqualTo("invalid_grant"));
    }

    [Test]
    public async Task The_request_is_refused_without_a_client_id_or_with_an_unknown_lifetime()
    {
        var before = InMemoryMessageSender.GetAllRequests().Count;
        var nameless = await _http.PostAsync("/api/best/auth/device", Form(("agent_label", "x")));
        Assert.That((await Json(nameless)).GetProperty("error").GetString(), Is.EqualTo("invalid_request"));
        var forever = await _http.PostAsync("/api/best/auth/device", Form(("client_id", "best-mcp"), ("credential_lifetime", "forever")));
        Assert.That((await Json(forever)).GetProperty("error").GetString(), Is.EqualTo("invalid_request"));
        Assert.That(InMemoryMessageSender.GetAllRequests().Skip(before).Any(m => m.Type == "RequestRegistration"), Is.False, "nothing was opened");
    }

    /// <summary>
    /// A model's first try is often JSON. The endpoints are form-encoded (RFC 8628), and a bare 415 with an empty
    /// body gave it nothing to correct itself from: BEST (Agent Registration, "Errors") asks for a JSON
    /// invalid_request that says what is wrong — and nothing is opened.
    /// </summary>
    [TestCase("/api/best/auth/device", "client_id=")]
    [TestCase("/api/best/auth/token", "grant_type=")]
    public async Task A_json_body_gets_invalid_request_not_a_bare_415(string path, string example)
    {
        var before = InMemoryMessageSender.GetAllRequests().Count;
        var response = await _http.PostAsync(path, new StringContent("{\"client_id\":\"best-mcp\"}", System.Text.Encoding.UTF8, "application/json"));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), await response.Content.ReadAsStringAsync());
        var body = await Json(response);
        Assert.That(body.GetProperty("error").GetString(), Is.EqualTo("invalid_request"));
        Assert.That(body.GetProperty("error_description").GetString(), Does.Contain("form-encoded").And.Contain("sent as application/json"));
        Assert.That(body.GetProperty("error_description").GetString(), Does.Contain(example), "the example is the endpoint's own");
        Assert.That(InMemoryMessageSender.GetAllRequests().Skip(before).Any(m => m.Type == "RequestRegistration"), Is.False, "nothing was opened");
    }

    [Test]
    public async Task A_request_with_no_content_type_is_told_exactly_that()
    {
        var headerless = new ByteArrayContent(System.Text.Encoding.UTF8.GetBytes("client_id=best-mcp"));   // a body, but no Content-Type
        var response = await _http.PostAsync("/api/best/auth/device", headerless);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), await response.Content.ReadAsStringAsync());
        Assert.That((await Json(response)).GetProperty("error_description").GetString(), Does.Contain("declared no Content-Type"));
    }

    /// <summary>
    /// The token endpoint has no endpoint budget; the device endpoint has public-write. JSON calls to the token
    /// endpoint must not spend it: whatever the body, each route keeps its own. (Development's budget is 200;
    /// this host gets 3, so four token calls would exhaust a shared one.)
    /// </summary>
    [Test]
    public async Task A_json_call_to_the_token_endpoint_does_not_spend_the_device_budget()
    {
        using var factory = new BaasServerFactory(new FakeDataReader()).WithWebHostBuilder(b => b.UseSetting("RateLimit:PublicWritePermitLimit", "3"));
        using var http = factory.CreateClient();
        for (var i = 0; i < 4; i++)
        {
            var token = await http.PostAsync("/api/best/auth/token", new StringContent("{}", System.Text.Encoding.UTF8, "application/json"));
            Assert.That(token.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), await token.Content.ReadAsStringAsync());
        }
        var device = await http.PostAsync("/api/best/auth/device", Form(("agent_label", "x")));   // refused for its missing client_id — IF it gets that far
        Assert.That(device.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "the device endpoint's budget was spent by token calls: " + await device.Content.ReadAsStringAsync());
        Assert.That((await Json(device)).GetProperty("error").GetString(), Is.EqualTo("invalid_request"));
    }

    [Test]
    public void The_fallbacks_are_not_in_the_api_description()
    {
        var actions = _factory.Services.GetRequiredService<Microsoft.AspNetCore.Mvc.ApiExplorer.IApiDescriptionGroupCollectionProvider>()
            .ApiDescriptionGroups.Items.SelectMany(g => g.Items).Select(d => d.ActionDescriptor.DisplayName ?? string.Empty).ToList();
        Assert.That(actions, Has.Some.Contains("Exchange"), "the check means something: the real token action is described");
        Assert.That(actions, Has.None.Contains("NotFormEncoded"), "a routing-only fallback would list each route twice");
    }

    [Test]
    public async Task A_label_is_cleaned_and_cut_to_what_the_registration_takes()
    {
        var (response, registration) = await Ask(("client_id", "best-mcp"), ("agent_label", "  " + new string('a', 120) + "  "), ("credential_lifetime", "session"));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), await response.Content.ReadAsStringAsync());
        Assert.That(registration.AgentLabel, Is.EqualTo(new string('a', 80)));
    }

    [Test]
    public async Task The_older_grant_still_redeems_a_registration_the_agent_opened_itself()
    {
        var registration = new RegistrationDto
        {
            Id = Guid.NewGuid().ToString(), Status = RegistrationStatus.Pending, UserCode = UserCode.Mint(),
            AgentLabel = "An older client", ExpiresAt = DateTime.UtcNow.AddMinutes(15), CreatedAt = DateTime.UtcNow
        };
        _factory.Reader.Registrations.Add(registration);
        Assert.That((await Json(await Redeem(registration.Id))).GetProperty("error").GetString(), Is.EqualTo("authorization_pending"));
    }
}
