using Microsoft.Extensions.DependencyInjection;
using Api.Baas.Auth;
using Contracts.Model.Accounting;
using Services;
using System.Net;
using System.Text;
using System.Text.Json;
using Tests.Fakes;

namespace Tests;

/// <summary>
/// Agent self-onboarding end to end over the real BaaS pipeline: an agent
/// that knows only the public manifest discovers the onboarding surface, starts a registration, polls
/// it, and — after the human's approval (simulated in the fake store, the way the Accounting
/// projection would land it) — exchanges its device code for a key that authenticates on the tenant
/// surface. Plus every RFC 8628 error state, single use, scope isolation and the rate limit.
/// </summary>
[TestFixture]
public class OnboardingFlowTests
{
    private const string Tenant = "tenant-a";
    private const string PublicBase = "/api/best/tenants/public";

    private BaasServerFactory _factory = null!;
    private HttpClient _anon = null!;

    [SetUp]
    public void SetUp()
    {
        _factory = new BaasServerFactory(new FakeDataReader { FakeUserProfile = new UserProfile { Id = Tenant, LicenseName = "Beta", Email = "a@example.com" } });
        _anon = _factory.CreateClient();
    }

    [TearDown]
    public void TearDown()
    {
        _anon.Dispose();
        _factory.Dispose();
    }

    private static async Task<JsonElement> Json(HttpResponseMessage r) =>
        JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;

    private static StringContent Request(string registrationId, string label = "Claude Desktop on a laptop", string? email = null) =>
        new(JsonSerializer.Serialize(new
        {
            specversion = "1.0",
            id = Guid.NewGuid().ToString(),
            source = "urn:agent:test",
            type = "RequestRegistration",
            datacontenttype = "application/json",
            dataschema = $"http://localhost{PublicBase}/commands/request-registration/1.0",
            data = new { CorrelationId = registrationId, AgentLabel = label, Email = email }
        }), Encoding.UTF8, "application/json");

    private Task<HttpResponseMessage> Exchange(string deviceCode) =>
        _anon.PostAsync("/api/best/auth/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code",
            ["device_code"] = deviceCode
        }));

    private RegistrationDto Seed(string id, string status, DateTime? expiresAt = null, string? tenantId = null)
    {
        var r = new RegistrationDto
        {
            Id = id, Status = status, UserCode = UserCode.Mint(), AgentLabel = "Claude Desktop on a laptop",
            ExpiresAt = expiresAt ?? DateTime.UtcNow.AddMinutes(15), CreatedAt = DateTime.UtcNow, TenantId = tenantId
        };
        _factory.Reader.Registrations.Add(r);
        return r;
    }

    // ── Discovery ─────────────────────────────────────────────────────────────

    [Test]
    public async Task A_first_contact_without_a_key_is_told_where_to_get_one()
    {
        // "Sign me up for Synion." The agent reads the manifest, finds the tenant endpoint, and calls it with the
        // credential it does not have yet. An empty 401 is where that agent stops — so the 401 carries the way forward.
        var r = await _anon.GetAsync($"/api/best/tenants/6f2a1c4e-1111-4bbb-9ccc-000000000001/commands");
        Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That(r.Headers.WwwAuthenticate.ToString(), Does.Contain("X-Api-Key"), "and the header it wants is named the way HTTP names it");

        var body = await Json(r);
        var error = body.GetProperty("error");
        Assert.That(error.GetProperty("code").GetString(), Is.EqualTo("NO_API_KEY"));
        var message = error.GetProperty("message").GetString()!;
        Assert.That(message, Does.Contain("/api/best/auth/device"), "the ONE endpoint that gets a key, as a URL to POST");
        Assert.That(message, Does.Contain("authentication.deviceAuthorizationUrl"), "named the way the manifest names it (BEST 0.9.11)");
        Assert.That(message, Does.Contain("signing in or signing up is THEIR act"), "whose act is whose, said once");
        Assert.That(message, Does.Not.Contain("create-an-account").And.Not.Contain("workflows.sign-in"), "the agent's registration is never named after the person's acts");
        Assert.That(message, Does.Contain("You cannot obtain a key by yourself"),
            "and plainly that the person's approval is the point, so the agent stops looking for a way around it");
        var details = error.GetProperty("details");
        Assert.That(details.GetProperty("manifest").GetString(), Does.EndWith("/.well-known/best"));
        Assert.That(details.GetProperty("deviceAuthorizationUrl").GetString(), Does.EndWith("/api/best/auth/device"));
        Assert.That(details.GetProperty("tokenUrl").GetString(), Does.EndWith("/api/best/auth/token"));

        // A key that is simply wrong is a different problem and says so: nobody should re-run onboarding over a typo.
        var withKey = _factory.CreateClient();
        withKey.DefaultRequestHeaders.Add("X-Api-Key", "not-a-real-key");
        var bad = await withKey.GetAsync($"/api/best/tenants/6f2a1c4e-1111-4bbb-9ccc-000000000001/commands");
        Assert.That(bad.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        var badError = (await Json(bad)).GetProperty("error");
        Assert.That(badError.GetProperty("code").GetString(), Is.EqualTo("INVALID_API_KEY"));

        // The case that actually happens (2026-09-17): one person, two machines, one key per account. The key at home
        // stopped working because the office minted a new one. An agent told to "run create-an-account" argues with the
        // person instead - it can see they have an account. The 401 must name the real cause and the real way back.
        var badMessage = badError.GetProperty("message").GetString()!;
        Assert.That(badMessage, Does.Contain("OTHER MACHINE"), "the usual cause, named");
        Assert.That(badMessage, Does.Contain("Register yourself again"), "and the way back: the agent registers again");
        Assert.That(badMessage, Does.Contain("Do NOT suggest a new account"),
            "said plainly, because an agent that proposes one wastes the person's time arguing");
        Assert.That(badError.GetProperty("details").GetProperty("existingAccount").GetString(),
            Does.Contain("signs in on the activation page instead of signing up"), "and a machine-readable form of the same thing");
        Assert.That(badMessage, Does.Contain("/api/best/auth/device").And.Contain("authentication.deviceAuthorizationUrl"));
        Assert.That(badError.GetProperty("details").GetProperty("deviceAuthorizationUrl").GetString(), Does.EndWith("/api/best/auth/device"));
    }

    [Test]
    public async Task Global_manifest_advertises_the_onboarding_service_with_resolved_capabilities()
    {
        // BEST 0.9.11: the public surface is a root-level service that says so itself, at a path of its own - not a
        // surface under a constant tenant id. What it offers is one query; registering is the device authorization endpoint.
        var best = (await Json(await _anon.GetAsync("/.well-known/best"))).GetProperty("best");
        var onboarding = best.GetProperty("services").GetProperty("io.synion.onboarding");
        Assert.That(onboarding.GetProperty("http").GetProperty("endpoint").GetString(), Does.EndWith("/api/best/public"));
        Assert.That(onboarding.GetProperty("authentication").GetProperty("type").GetString(), Is.EqualTo("none"));
        var caps = best.GetProperty("capabilities").EnumerateArray().ToArray();
        Assert.That(caps.Select(c => (c.GetProperty("service").GetString(), c.GetProperty("name").GetString())), Is.EquivalentTo(new[]
        {
            ("io.synion.onboarding", "io.best.agents.queries"), ("io.synion.studio.shared", "io.best.agents.queries")
        }));
        Assert.That(best.GetProperty("authentication").GetProperty("tokenUrl").GetString(), Does.EndWith("/api/best/auth/token"));
        Assert.That(best.GetProperty("authentication").GetProperty("deviceAuthorizationUrl").GetString(), Does.EndWith("/api/best/auth/device"));
        Assert.That(best.GetProperty("authentication").GetProperty("note").GetString(), Is.EqualTo(global::Services.Queries.SignInGuidance.Manifest), "BEST 0.9.14: the sign-in guidance, verbatim");
        Assert.That(best.EnumerateObject().Select(p => p.Name), Is.SubsetOf(new[] { "version", "authentication", "services", "capabilities", "tenants", "extensions" }), "no root key the protocol does not define");

        var queries = (await Json(await _anon.GetAsync("/api/best/public/queries"))).GetProperty("queries").EnumerateArray().Select(q => q.GetProperty("schema").GetString());
        Assert.That(queries, Is.EqualTo(new[] { "get-onboarding-info" }));
        Assert.That((await _anon.GetAsync("/api/best/public/queries/get-onboarding-info")).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That((await _anon.GetAsync("/api/best/public/queries/get-registration?registrationId=" + Guid.NewGuid())).StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "the older grant's query stays with the older surface");
    }

    [Test]
    public async Task Public_manifest_and_catalogues_are_anonymous_and_carry_only_onboarding_operations()
    {
        var manifest = await _anon.GetAsync("/.well-known/best/public");
        Assert.That(manifest.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        var commands = (await Json(await _anon.GetAsync($"{PublicBase}/commands"))).GetProperty("commands").EnumerateArray().Select(c => c.GetProperty("schema").GetString()).ToArray();
        Assert.That(commands, Is.EquivalentTo(new[] { "request-registration" }));

        var queries = (await Json(await _anon.GetAsync($"{PublicBase}/queries"))).GetProperty("queries").EnumerateArray().Select(q => q.GetProperty("schema").GetString()).ToArray();
        Assert.That(queries, Is.EquivalentTo(new[] { "get-onboarding-info", "get-registration" }));

        var workflows = (await Json(await _anon.GetAsync($"{PublicBase}/workflows"))).GetProperty("workflows").EnumerateArray().Select(w => w.GetProperty("id").GetString()).ToArray();
        Assert.That(workflows, Is.EqualTo(new[] { "io.synion.workflows.register-an-agent" }), "ONE recipe: what the agent does is the same whether the person has an account or not");

        var recipe = await Json(await _anon.GetAsync($"{PublicBase}/workflows/io.synion.workflows.register-an-agent"));
        var steps = recipe.GetProperty("steps").EnumerateArray().Select(s => s.GetProperty("dataschema").GetString()!).ToArray();
        Assert.That(steps[1], Does.EndWith($"{PublicBase}/commands/request-registration/1.0"));
        Assert.That(recipe.GetProperty("description").GetString(), Does.Contain("device_code"));
    }

    [Test]
    public async Task Whatever_the_person_said_the_manifest_leads_to_the_agents_registration_and_never_names_it_after_the_persons_acts()
    {
        // 2026-09-20. Signing in and signing up are the PERSON'S, on the website; registering is the AGENT'S. For a day this
        // surface had a recipe called sign-in and one called create-an-account: the agent's registration named after acts it
        // never performs, and the agent left to decide which of them it was performing.
        var best = (await Json(await _anon.GetAsync("/.well-known/best"))).GetProperty("best");
        var service = best.GetProperty("services").GetProperty("io.synion.onboarding").GetProperty("description").GetString()!;
        // BEST 0.9.11: a manifest description says what a thing IS. How an agent registers is structure
        // (authentication.deviceAuthorizationUrl); whose act is whose is said where a cold reader will meet it - the 401
        // and get-onboarding-info - and no operation is named after the person's acts.
        Assert.That(service, Has.Length.LessThanOrEqualTo(500).And.Not.Contain("http").And.Not.Contain("request-registration"));
        var told = (await Json(await _anon.GetAsync("/api/best/public/queries/get-onboarding-info"))).GetProperty("registration").GetString()!;
        Assert.That(told, Does.Contain("You register yourself; the person signs in or signs up and approves"));
        Assert.That(told, Does.Contain("authentication.deviceAuthorizationUrl").And.Contain("the same page offers both"));

        var index = await Json(await _anon.GetAsync(PublicBase));
        Assert.That(index.GetProperty("register").GetString(), Does.EndWith("/workflows/io.synion.workflows.register-an-agent"));
        Assert.That(index.TryGetProperty("signIn", out _) || index.TryGetProperty("createAccount", out _), Is.False);

        var recipe = await Json(await _anon.GetAsync($"{PublicBase}/workflows/io.synion.workflows.register-an-agent"));
        Assert.That(recipe.GetProperty("name").GetString(), Does.StartWith("Register yourself as the person's agent"));
        var description = recipe.GetProperty("description").GetString()!;
        Assert.That(description, Does.Contain("you never sign anyone in or up, never create an account and never ask for a password"));
        Assert.That(description, Does.Contain("the same page offers both"), "so the agent does not need to know whether the person has an account");
        Assert.That(description, Does.Contain("device_code"), "and it stands alone: the key exchange is in it");
        var steps = recipe.GetProperty("steps").EnumerateArray().Select(s => s.GetProperty("dataschema").GetString()!).ToArray();
        Assert.That(steps.Select(s => s.Split('/')[^2]), Is.EqualTo(new[] { "get-onboarding-info", "request-registration", "get-registration" }), "every step on this surface; what follows the key is the tenant's");
        Assert.That(description, Does.EndWith("endpoint + /workflows/io.synion.workflows.welcome."), "and it hands over to the tenant's welcome");

        // The two ids the recipe was split into for a day still answer - a link or a client holding one lands on the recipe - and are never listed.
        foreach (var former in new[] { "io.synion.workflows.sign-in", "io.synion.workflows.create-an-account" })
            Assert.That((await Json(await _anon.GetAsync($"{PublicBase}/workflows/{former}"))).GetProperty("id").GetString(), Is.EqualTo("io.synion.workflows.register-an-agent"));

        // The command's own catalogue entry names the recipe, and says whose act it is.
        var command = (await Json(await _anon.GetAsync($"{PublicBase}/commands"))).GetProperty("commands").EnumerateArray().Single();
        Assert.That(command.GetProperty("workflows").EnumerateArray().Select(w => w.GetString()), Is.EquivalentTo(new[] { "io.synion.workflows.register-an-agent" }));
        Assert.That(command.GetProperty("description").GetString(), Does.Contain("signs nobody in and creates no account"));
    }

    [Test]
    public async Task Sign_out_is_a_recipe_on_the_tenant_surface_and_ends_in_revoke_api_key()
    {
        using var platform = _factory.CreateClient();
        platform.DefaultRequestHeaders.Add(AuthConstants.ApiKeyHeaderName, "dev-platform-secret-synion");
        // Named for what it does (BEST 0.9.11): signing out is the person's, in their browser; this ends the AGENT's key. The former id still answers.
        var recipe = await Json(await platform.GetAsync($"/api/best/tenants/{Tenant}/workflows/io.synion.workflows.sign-out"));
        Assert.That(recipe.GetProperty("id").GetString(), Is.EqualTo("io.synion.workflows.revoke-this-agent"));
        Assert.That(recipe.GetProperty("name").GetString(), Does.StartWith("Revoke this agent"));
        var listed = (await Json(await platform.GetAsync($"/api/best/tenants/{Tenant}/workflows"))).GetProperty("workflows").EnumerateArray().Select(w => w.GetProperty("id").GetString()).ToArray();
        Assert.That(listed, Does.Contain("io.synion.workflows.revoke-this-agent").And.Not.Contain("io.synion.workflows.sign-out"));
        var steps = recipe.GetProperty("steps").EnumerateArray().Select(s => s.GetProperty("dataschema").GetString()!.Split('/')[^2]).ToArray();
        Assert.That(steps, Is.EqualTo(new[] { "get-tenant-profile", "revoke-api-key", "get-tenant-profile" }));
        Assert.That(recipe.GetProperty("description").GetString(), Does.Contain("The way back is registering again"), "and it names the way back");

        var revoke = (await Json(await platform.GetAsync($"/api/best/tenants/{Tenant}/commands"))).GetProperty("commands").EnumerateArray()
            .Single(c => c.GetProperty("schema").GetString() == "revoke-api-key");
        Assert.That(revoke.GetProperty("workflows").EnumerateArray().Select(w => w.GetString()), Does.Contain("io.synion.workflows.revoke-this-agent"));
        Assert.That(revoke.GetProperty("description").GetString(), Does.StartWith("USE THIS WHEN THE PERSON SAYS sign out"));

        // It is not on the anonymous surface: there is nobody to sign out there.
        var anon = await _anon.GetAsync($"{PublicBase}/workflows/io.synion.workflows.sign-out");
        Assert.That(anon.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    [Test]
    public async Task Tenant_surfaces_never_list_the_public_command_and_the_public_surface_never_lists_tenant_commands()
    {
        using var platform = _factory.CreateClient();
        platform.DefaultRequestHeaders.Add(AuthConstants.ApiKeyHeaderName, "dev-platform-secret-synion");
        var tenantCommands = (await Json(await platform.GetAsync($"/api/best/tenants/{Tenant}/commands"))).GetProperty("commands").EnumerateArray().Select(c => c.GetProperty("schema").GetString()).ToArray();
        Assert.That(tenantCommands, Does.Not.Contain("request-registration"));
        Assert.That(tenantCommands, Does.Contain("start-project"));

        var tenantWorkflows = (await Json(await platform.GetAsync($"/api/best/tenants/{Tenant}/workflows"))).GetProperty("workflows").EnumerateArray().Select(w => w.GetProperty("id").GetString()).ToArray();
        Assert.That(tenantWorkflows, Does.Not.Contain("io.synion.workflows.create-an-account"));
    }

    // ── The flow ──────────────────────────────────────────────────────────────

    [Test]
    public async Task An_agent_requests_polls_is_approved_and_exchanges_its_device_code_for_a_working_key()
    {
        var deviceCode = Guid.NewGuid().ToString();

        // 1. request-registration, anonymously
        var r = await _anon.PostAsync($"{PublicBase}/commands", Request(deviceCode));
        Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.Created), await r.Content.ReadAsStringAsync());
        Assert.That((await Json(r)).GetProperty("correlationId").GetString(), Is.EqualTo(deviceCode));
        var sent = InMemoryMessageSender.GetAllRequests().Last();
        Assert.That(sent.Source!.ToString(), Is.EqualTo("accounting"));
        Assert.That(sent.DataSchema!.ToString(), Is.EqualTo("request-registration/1.0"));

        // 2. the projection lands (simulated) — pending, with a user code
        var reg = Seed(deviceCode, RegistrationStatus.Pending);
        var pending = await Json(await _anon.GetAsync($"{PublicBase}/queries/get-registration?registrationId={deviceCode}"));
        Assert.That(pending.GetProperty("status").GetString(), Is.EqualTo("pending"));
        Assert.That(pending.GetProperty("userCode").GetString(), Does.Match(@"^[A-Z0-9]{4}-[A-Z0-9]{4}$"));
        Assert.That(pending.GetProperty("verificationUriComplete").GetString(), Does.Contain("/activate?code="));
        Assert.That(pending.TryGetProperty("tenantId", out var t) && t.ValueKind == JsonValueKind.Null, Is.True, "no tenant before approval");

        // 3. exchanging too early → authorization_pending
        var early = await Exchange(deviceCode);
        Assert.That(early.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That((await Json(early)).GetProperty("error").GetString(), Is.EqualTo("authorization_pending"));
        Assert.That(early.Headers.CacheControl!.NoStore, Is.True);

        // 4. the human approves (the Accounting projection lands: approved + tenant)
        reg.Status = RegistrationStatus.Approved;
        reg.TenantId = Tenant;
        reg.ApprovedAt = DateTime.UtcNow;
        await Task.Delay(TimeSpan.FromSeconds(_factory.Services.GetRequiredService<Contracts.Model.AppSettings>().Onboarding.PollIntervalSeconds));

        var approved = await Json(await _anon.GetAsync($"{PublicBase}/queries/get-registration?registrationId={deviceCode}"));
        Assert.That(approved.GetProperty("status").GetString(), Is.EqualTo("approved"));
        Assert.That(approved.GetProperty("tenantId").GetString(), Is.EqualTo(Tenant));

        // 5. exchange → the key, once
        var ok = await Exchange(deviceCode);
        Assert.That(ok.StatusCode, Is.EqualTo(HttpStatusCode.OK), await ok.Content.ReadAsStringAsync());
        var token = await Json(ok);
        var key = token.GetProperty("access_token").GetString()!;
        Assert.That(token.GetProperty("token_type").GetString(), Is.EqualTo("apikey"));
        Assert.That(token.GetProperty("tenant_id").GetString(), Is.EqualTo(Tenant));
        Assert.That(token.GetProperty("endpoint").GetString(), Does.EndWith($"/api/best/tenants/{Tenant}"));
        // the credential block: the rule that comes with the key, and a ready-made MCP entry beside the plain-HTTP one
        Assert.That(token.GetProperty("note").GetString(), Does.StartWith(global::Services.Queries.SignInGuidance.Token), "the older way answers the spec's token text too");
        Assert.That(token.GetProperty("note").GetString(), Does.Contain(global::Services.Queries.OnboardingText.KeySecrecy));
        Assert.That(token.GetProperty("mcp").GetProperty("mcpServers").GetProperty("localhost").GetProperty("env").GetProperty("BEST_SYNION_API_KEY").GetString(), Is.EqualTo(key),
            "the generic reference server, run by the client with the key in its environment");
        Assert.That(token.GetProperty("http").GetProperty("header").GetString(), Does.EndWith("<access_token>"));

        // the claim went to accounting with the HASH, never the key
        var claim = InMemoryMessageSender.GetAllRequests().Last();
        Assert.That(claim.Type, Is.EqualTo("ClaimRegistration"));
        var claimJson = claim.Data!.ToString();
        Assert.That(claimJson, Does.Contain(AuthConstants.Sha256Hex(key)).And.Not.Contain(key));

        // 6. the projection lands the hash on the profile → the key authenticates on the tenant surface
        _factory.Reader.FakeUserProfile!.Hash = AuthConstants.Sha256Hex(key);
        using var agent = _factory.CreateClient();
        agent.DefaultRequestHeaders.Add(AuthConstants.ApiKeyHeaderName, key);
        var profile = await agent.GetAsync($"/api/best/tenants/{Tenant}/queries/get-tenant-profile");
        Assert.That(profile.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That((await Json(profile)).GetProperty("tenantId").GetString(), Is.EqualTo(Tenant));

        // 7. single use — even before the claimed projection lands
        await Task.Delay(TimeSpan.FromSeconds(_factory.Services.GetRequiredService<Contracts.Model.AppSettings>().Onboarding.PollIntervalSeconds));
        var again = await Exchange(deviceCode);
        Assert.That(again.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That((await Json(again)).GetProperty("error").GetString(), Is.EqualTo("invalid_grant"));
    }

    // ── RFC 8628 error states ─────────────────────────────────────────────────

    [Test]
    public async Task Expired_denied_claimed_and_unknown_answer_the_rfc_error_codes()
    {
        var expired = Seed(Guid.NewGuid().ToString(), RegistrationStatus.Pending, expiresAt: DateTime.UtcNow.AddMinutes(-1));
        var denied = Seed(Guid.NewGuid().ToString(), RegistrationStatus.Denied);
        var claimed = Seed(Guid.NewGuid().ToString(), RegistrationStatus.Claimed, tenantId: Tenant);

        Assert.That((await Json(await Exchange(expired.Id))).GetProperty("error").GetString(), Is.EqualTo("expired_token"));
        Assert.That((await Json(await Exchange(denied.Id))).GetProperty("error").GetString(), Is.EqualTo("access_denied"));
        Assert.That((await Json(await Exchange(claimed.Id))).GetProperty("error").GetString(), Is.EqualTo("invalid_grant"));
        Assert.That((await Json(await Exchange(Guid.NewGuid().ToString()))).GetProperty("error").GetString(), Is.EqualTo("invalid_grant"), "unknown is indistinguishable from gone");
        // Since BEST 0.9.11 a device code is whatever the device authorization endpoint generated, so a code that is not an id is an unknown code like any other.
        Assert.That((await Json(await Exchange("not-a-uuid"))).GetProperty("error").GetString(), Is.EqualTo("invalid_grant"));

        var status = await Json(await _anon.GetAsync($"{PublicBase}/queries/get-registration?registrationId={expired.Id}"));
        Assert.That(status.GetProperty("status").GetString(), Is.EqualTo("expired"), "expiry is derived at read time");
    }

    [Test]
    public async Task Polling_the_token_endpoint_faster_than_the_interval_is_slowed_down()
    {
        var reg = Seed(Guid.NewGuid().ToString(), RegistrationStatus.Pending);
        Assert.That((await Json(await Exchange(reg.Id))).GetProperty("error").GetString(), Is.EqualTo("authorization_pending"));
        Assert.That((await Json(await Exchange(reg.Id))).GetProperty("error").GetString(), Is.EqualTo("slow_down"));
    }

    // ── Isolation ─────────────────────────────────────────────────────────────

    [Test]
    public async Task A_tenant_command_is_refused_on_the_public_surface()
    {
        var body = new StringContent(JsonSerializer.Serialize(new
        {
            specversion = "1.0", id = Guid.NewGuid().ToString(), source = "urn:agent", type = "StartProject", datacontenttype = "application/json",
            dataschema = "start-project/1.0",
            data = new { CorrelationId = Guid.NewGuid().ToString(), TenantId = Tenant, Name = "smuggled-onto-the-public-surface" }
        }), Encoding.UTF8, "application/json");
        var r = await _anon.PostAsync($"{PublicBase}/commands", body);
        Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That((await Json(r)).GetProperty("error").GetProperty("code").GetString(), Is.EqualTo("OPERATION_NOT_ALLOWED"));
        Assert.That(InMemoryMessageSender.GetAllRequests().All(m => m.Type != "StartProject" || !m.Data!.ToString()!.Contains("smuggled-onto-the-public-surface")), Is.True);
    }

    [Test]
    public async Task The_public_command_is_refused_on_a_tenant_route_even_for_the_platform_key()
    {
        using var platform = _factory.CreateClient();
        platform.DefaultRequestHeaders.Add(AuthConstants.ApiKeyHeaderName, "dev-platform-secret-synion");
        var r = await platform.PostAsync($"/api/best/tenants/{Tenant}/commands", Request(Guid.NewGuid().ToString()));
        Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That((await Json(r)).GetProperty("error").GetProperty("message").GetString(), Does.Contain("public onboarding surface"));
    }

    [Test]
    public async Task Schema_violations_and_control_characters_are_refused_at_the_edge()
    {
        var notV4 = await _anon.PostAsync($"{PublicBase}/commands", Request("11111111-1111-1111-1111-111111111111"));
        Assert.That(notV4.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "a non-random-looking id is not a device code");

        var control = await _anon.PostAsync($"{PublicBase}/commands", Request(Guid.NewGuid().ToString(), label: "evillabel"));
        Assert.That(control.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));

        var badEmail = await _anon.PostAsync($"{PublicBase}/commands", Request(Guid.NewGuid().ToString(), email: "not-an-email"));
        Assert.That(badEmail.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
    }

    [Test]
    public async Task Registrations_are_rate_limited_per_ip_on_the_public_surface()
    {
        var limit = _factory.Services.GetRequiredService<Contracts.Model.AppSettings>().RateLimit.PublicWritePermitLimit;
        HttpResponseMessage? last = null;
        for (var i = 0; i <= limit; i++)
            last = await _anon.PostAsync($"{PublicBase}/commands", Request(Guid.NewGuid().ToString()));
        Assert.That(last!.StatusCode, Is.EqualTo(HttpStatusCode.TooManyRequests));
        Assert.That(last.Headers.RetryAfter, Is.Not.Null);
    }

    [Test]
    public async Task Onboarding_info_tells_the_human_what_they_approve()
    {
        var info = await Json(await _anon.GetAsync($"{PublicBase}/queries/get-onboarding-info"));
        Assert.That(info.GetProperty("defaultLicense").GetString(), Is.EqualTo("Beta"));
        Assert.That(info.GetProperty("keyModel").GetString(), Does.Contain("replaces"));
        Assert.That(info.GetProperty("registration").GetString(), Does.Contain("authentication.deviceAuthorizationUrl"));
        Assert.That(info.TryGetProperty("secrecy", out _) || info.TryGetProperty("howBestWorks", out _), Is.False);
        Assert.That(info.GetProperty("existingAccount").GetString(), Does.Contain("sign in"));
        Assert.That(info.GetProperty("pollIntervalSeconds").GetInt32(), Is.GreaterThan(0));
    }

    [Test]
    public void User_codes_are_unambiguous_and_normalise()
    {
        var code = UserCode.Mint();
        Assert.That(code, Does.Match(@"^[CDFGHJKMNPQRTVWXY34679]{4}-[CDFGHJKMNPQRTVWXY34679]{4}$"));
        Assert.That(UserCode.Normalize(code.ToLowerInvariant().Replace('-', ' ')), Is.EqualTo(code.Replace("-", "")));
        Assert.That(UserCode.IsValid("abcd-1234"), Is.False, "excluded glyphs");
        Assert.That(UserCode.IsValid(code), Is.True);
    }
}
