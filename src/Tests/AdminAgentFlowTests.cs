using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Api.Baas.Auth;
using Contracts.Model.Accounting;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using NUnit.Framework;
using Services;
using Tests.Fakes;

namespace Tests;

/// <summary>
/// An administrator's agent signs in the BEST way (Synion.Docs#93, slice 3): the admin manifest, its device endpoint, the
/// administrator's decision with their own session and the code the agent showed them, the key from the token endpoint,
/// and what that key opens - the admin lane and nothing else. The Accounting component and the Synchroniser are played by
/// the fake reader, as the account flow's test plays them.
/// </summary>
[TestFixture]
public class AdminAgentFlowTests
{
    private const string Tenant = "6f2a1c4e-1111-4bbb-9ccc-000000000001";
    private const string Admin = "9a1b2c3d-0000-4000-8000-00000000ad01";
    private const string Platform = "platform-001";
    private const string Grant = "urn:ietf:params:oauth:grant-type:device_code";
    private const string AdminIssuer = "https://admin.hanko.test";
    private const string Audience = "synion.test";
    private static readonly RsaSecurityKey AdminKey = new(RSA.Create(2048)) { KeyId = "admin-hanko-test" };
    private AdminFlowFactory _factory = null!;
    private HttpClient _http = null!;

    [SetUp]
    public void SetUp()
    {
        _factory = new AdminFlowFactory(new FakeDataReader
        {
            FakeUserProfile = new UserProfile { Id = Tenant, LicenseName = "Beta", Email = "a@example.com", Hash = AuthConstants.Sha256Hex("tenant-key") }
        });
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

    private async Task<(JsonElement Answer, AdminRegistrationDto Registration)> Ask(string label)
    {
        var before = InMemoryMessageSender.GetAllRequests().Count;
        var asked = _http.PostAsync(AdminDevicePath, Form(("client_id", "best-mcp"), ("agent_label", label)));
        CloudEventData.CloudEventRequest? sent = null;
        for (var i = 0; i < 100 && sent is null; i++)
        {
            await Task.Delay(50);
            sent = InMemoryMessageSender.GetAllRequests().Skip(before).LastOrDefault(m => m.Type == "RequestAdminRegistration");
        }
        Assert.That(sent, Is.Not.Null, "the admin device endpoint asks the Accounting component for an ADMIN registration");
        var data = JsonDocument.Parse(sent!.Data!.ToString()!).RootElement;
        var registration = new AdminRegistrationDto
        {
            Id = data.GetProperty("CorrelationId").GetString()!, Status = RegistrationStatus.Pending, UserCode = UserCode.Mint(),
            AgentLabel = data.GetProperty("AgentLabel").GetString()!, ExpiresAt = DateTime.UtcNow.AddMinutes(15), CreatedAt = DateTime.UtcNow
        };
        _factory.Reader.AdminRegistrations.Add(registration);
        var response = await asked;
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), await response.Content.ReadAsStringAsync());
        return (await Json(response), registration);
    }

    private const string AdminDevicePath = "/api/best/admin/auth/device";

    private Task<HttpResponseMessage> Redeem(string deviceCode) =>
        _http.PostAsync("/api/best/auth/token", Form(("grant_type", Grant), ("device_code", deviceCode), ("client_id", "best-mcp")));

    private HttpClient AsAdmin()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", AdminSession());
        return client;
    }

    private HttpClient WithKey(string key)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add(AuthConstants.ApiKeyHeaderName, key);
        return client;
    }

    private static StringContent Command(string schema, string type, object data, string route) =>
        new(JsonSerializer.Serialize(new
        {
            specversion = "1.0", id = Guid.NewGuid().ToString(), source = "synion-admin-site", type, datacontenttype = "application/json",
            dataschema = $"http://localhost/api/best/tenants/{route}/commands/{schema}/1.0", data
        }), Encoding.UTF8, "application/json");

    private static async Task<CloudEventData.CloudEventRequest?> Sent(string type, int after)
    {
        CloudEventData.CloudEventRequest? sent = null;
        for (var i = 0; i < 40 && sent is null; i++)
        {
            sent = InMemoryMessageSender.GetAllRequests().Skip(after).LastOrDefault(m => m.Type == type);
            if (sent is null) await Task.Delay(50);
        }
        return sent;
    }

    [Test]
    public async Task The_admin_manifest_names_its_own_device_endpoint_and_the_tenant_manifest_does_not_point_at_it()
    {
        var admin = await Json(await _http.GetAsync("/.well-known/best/admin"));
        var best = admin.GetProperty("best");
        Assert.That(best.GetProperty("authentication").GetProperty("deviceAuthorizationUrl").GetString(), Does.EndWith(AdminDevicePath));
        Assert.That(best.GetProperty("authentication").GetProperty("tokenUrl").GetString(), Does.EndWith("/api/best/auth/token"));
        Assert.That(best.GetProperty("authentication").GetProperty("note").GetString(), Does.Contain("ADMINISTRATOR"));
        Assert.That(best.GetProperty("services").GetProperty("io.synion.studio.admin").GetProperty("http").GetProperty("endpoint").GetString(), Does.EndWith($"/api/best/tenants/{Platform}"));
        var root = await _http.GetStringAsync("/.well-known/best");
        Assert.That(root, Does.Not.Contain("io.synion.studio.admin").And.Not.Contain(AdminDevicePath), "the admin lane is not advertised to accounts' agents");
    }

    [Test]
    public async Task An_administrators_agent_registers_is_approved_with_the_code_by_the_administrators_own_session_and_takes_an_admin_key()
    {
        // 1. the agent asks at the ADMIN device endpoint: a device code, a user code, the admin site to open
        var (answer, registration) = await Ask("Claude Code on the admin laptop");
        var deviceCode = answer.GetProperty("device_code").GetString()!;
        Assert.That(answer.GetProperty("user_code").GetString(), Is.EqualTo(registration.UserCode));
        Assert.That(answer.GetProperty("verification_uri").GetString(), Does.Contain("/dashboard/agents"), "the admin site, not the account activation page");
        Assert.That(answer.GetProperty("then").GetProperty("note").GetString(), Does.Contain("ADMINISTRATOR"));
        Assert.That((await Json(await Redeem(deviceCode))).GetProperty("error").GetString(), Is.EqualTo("authorization_pending"));

        // 2. the admin site lists the request as the administrator, without its code
        var admin = AsAdmin();
        var pending = await Json(await admin.GetAsync($"/api/best/tenants/{Platform}/queries/list-admin-registrations"));
        var row = pending.GetProperty("registrations").EnumerateArray().Single();
        Assert.That(row.GetProperty("registrationId").GetString(), Is.EqualTo(registration.Id));
        Assert.That(row.GetProperty("agentLabel").GetString(), Is.EqualTo("Claude Code on the admin laptop"));
        Assert.That(pending.ToString(), Does.Not.Contain(registration.UserCode), "the code the agent showed is the second factor: never listed");

        // 3. a wrong code approves nothing and is counted; a tenant's key cannot approve at all
        var before = InMemoryMessageSender.GetAllRequests().Count;
        var wrong = await admin.PostAsync($"/api/best/tenants/{Platform}/commands", Command("approve-admin-registration", "ApproveAdminRegistration",
            new { CorrelationId = registration.Id, UserCode = "CDFG-HJKK" }, Platform));
        Assert.That(wrong.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), await wrong.Content.ReadAsStringAsync());
        Assert.That(await Sent("ApproveAdminRegistration", before), Is.Null, "nothing is sent on a wrong code");
        var tenant = WithKey("tenant-key");
        var refused = await tenant.PostAsync($"/api/best/tenants/{Tenant}/commands", Command("approve-admin-registration", "ApproveAdminRegistration",
            new { CorrelationId = registration.Id, AdminId = Admin, UserCode = UserCode.Format(registration.UserCode) }, Tenant));
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "an account's key is not an administrator's: to it the command does not exist");

        // 4. the administrator approves with the code: the decision carries who they are, from their session, never from the payload
        before = InMemoryMessageSender.GetAllRequests().Count;
        var approved = await admin.PostAsync($"/api/best/tenants/{Platform}/commands", Command("approve-admin-registration", "ApproveAdminRegistration",
            new { CorrelationId = registration.Id, AdminId = "somebody-else", UserCode = UserCode.Format(registration.UserCode) }, Platform));
        Assert.That(approved.StatusCode, Is.EqualTo(HttpStatusCode.Created), await approved.Content.ReadAsStringAsync());
        var approval = await Sent("ApproveAdminRegistration", before);
        Assert.That(approval, Is.Not.Null);
        var approvalData = JsonDocument.Parse(approval!.Data!.ToString()!).RootElement;
        Assert.That(approvalData.GetProperty("AdminId").GetString(), Is.EqualTo(Admin), "the approver is the session, whatever the payload said");
        Assert.That(approvalData.GetProperty("AdminEmail").GetString(), Is.EqualTo("owner@example.com"));
        registration.Status = RegistrationStatus.Approved; registration.AdminId = Admin; registration.Email = "owner@example.com"; registration.ApprovedAt = DateTime.UtcNow;

        // 5. the agent redeems the device code: the key is minted, its hash claimed onto the administrator, the answer is an admin credential
        await Task.Delay(1100);
        before = InMemoryMessageSender.GetAllRequests().Count;
        var exchange = Redeem(deviceCode);
        var claim = await Sent("ClaimAdminRegistration", before);
        Assert.That(claim, Is.Not.Null);
        var claimData = JsonDocument.Parse(claim!.Data!.ToString()!).RootElement;
        Assert.That(claimData.GetProperty("AdminId").GetString(), Is.EqualTo(Admin));
        Assert.That(claimData.GetProperty("AdminEmail").GetString(), Is.EqualTo("owner@example.com"));
        var holder = new AdministratorDto { Id = Admin, AdminId = Admin, Email = "owner@example.com", Hash = claimData.GetProperty("KeyHash").GetString()!, ApiKeyLabel = "Claude Code on the admin laptop", ApiKeyGeneratedAt = DateTime.UtcNow };
        _factory.Reader.Administrators.Add(holder);
        var issued = await exchange;
        Assert.That(issued.StatusCode, Is.EqualTo(HttpStatusCode.OK), await issued.Content.ReadAsStringAsync());
        var token = await Json(issued);
        var key = token.GetProperty("access_token").GetString()!;
        Assert.That(AuthConstants.Sha256Hex(key), Is.EqualTo(holder.Hash));
        Assert.That(token.GetProperty("admin_id").GetString(), Is.EqualTo(Admin));
        Assert.That(token.GetProperty("endpoint").GetString(), Does.EndWith($"/api/best/tenants/{Platform}"));
        Assert.That(token.GetProperty("manifest").GetString(), Does.EndWith("/.well-known/best/admin"));
        Assert.That((await Json(await Redeem(deviceCode))).GetProperty("error").GetString(), Is.EqualTo("invalid_grant"), "returned once");

        // 6. the key opens the admin lane, and nothing else
        var agent = WithKey(key);
        var queries = (await Json(await agent.GetAsync($"/api/best/tenants/{Platform}/queries"))).GetProperty("queries").EnumerateArray().Select(q => q.GetProperty("schema").GetString()).ToArray();
        Assert.That(queries, Is.EquivalentTo(new[] { "list-open-support-threads", "get-account-support-thread", "list-feedbacks", "list-admin-registrations", "list-administrators", "list-accounts", "platform-activity", "get-account-profile", "get-account-registrations" }));
        var commands = (await Json(await agent.GetAsync($"/api/best/tenants/{Platform}/commands"))).GetProperty("commands").EnumerateArray().Select(c => c.GetProperty("schema").GetString()).ToArray();
        Assert.That(commands, Is.EquivalentTo(new[] { "revoke-admin-key", "submit-support-reply" }), "an agent answers and ends its own key; it never approves an agent");

        // The agent answers a person AS its administrator: the author is the key's, whatever the payload said, and only the admin's read names them.
        before = InMemoryMessageSender.GetAllRequests().Count;
        var answered = await agent.PostAsync($"/api/best/tenants/{Platform}/commands", Command("submit-support-reply", "SubmitSupportReply",
            new { ReplyId = "aaaaaaaa-0000-4000-8000-00000000f004", TenantId = Tenant, Message = "Rendering again now.", AuthorId = "somebody-else", AuthorEmail = "somebody@else.example" }, Platform));
        Assert.That(answered.StatusCode, Is.EqualTo(HttpStatusCode.Created), await answered.Content.ReadAsStringAsync());
        var sentAnswer = await Sent("SubmitSupportReply", before);
        Assert.That(sentAnswer, Is.Not.Null);
        var answerData = JsonDocument.Parse(sentAnswer!.Data!.ToString()!).RootElement;
        Assert.That(answerData.GetProperty("AuthorId").GetString(), Is.EqualTo(Admin));
        Assert.That(answerData.GetProperty("AuthorEmail").GetString(), Is.EqualTo("owner@example.com"), "the administrator's own email, from the key");
        Assert.That(answerData.GetProperty("TenantId").GetString(), Is.EqualTo(Tenant), "the account answered, not the platform route");
        _factory.Reader.SupportMessages.Add(new SupportMessageDto { DocType = "Feedback", Id = "fb-1", TenantId = Tenant, Email = "a@example.com", Message = "Where is my render?", CreatedAt = DateTime.UtcNow.AddMinutes(-2) });
        _factory.Reader.SupportMessages.Add(new SupportMessageDto { DocType = "SupportReply", Id = "aaaaaaaa-0000-4000-8000-00000000f004", TenantId = Tenant, Message = "Rendering again now.", SupportAuthorId = Admin, SupportAuthorEmail = "owner@example.com", CreatedAt = DateTime.UtcNow.AddMinutes(-1) });
        var mineRead = await agent.GetAsync($"/api/best/tenants/{Platform}/queries/get-account-support-thread?account={Tenant}");
        Assert.That(mineRead.StatusCode, Is.EqualTo(HttpStatusCode.OK), await mineRead.Content.ReadAsStringAsync());
        var mine = await Json(mineRead);
        Assert.That(mine.GetProperty("lastAuthor").GetString(), Is.EqualTo("support"));
        Assert.That(mine.GetProperty("messages")[1].GetProperty("answeredBy").GetString(), Is.EqualTo("owner@example.com"), "the admin's read names who answered");
        Assert.That((await agent.GetAsync($"/api/best/tenants/{Platform}/queries/get-account-support-thread")).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "without the account there is nothing to read");
        var theirs = await WithKey("tenant-key").GetAsync($"/api/best/tenants/{Tenant}/queries/get-support-thread");
        Assert.That(theirs.StatusCode, Is.EqualTo(HttpStatusCode.OK), await theirs.Content.ReadAsStringAsync());
        var theirWords = await theirs.Content.ReadAsStringAsync();
        Assert.That(theirWords, Does.Contain("Rendering again now.").And.Not.Contain("owner@example.com").And.Not.Contain(Admin).And.Not.Contain("answeredBy"), "the person is answered by Sudio, never by a name, and their contract gains no key");
        Assert.That(token.GetProperty("mcp").GetProperty("mcpServers").TryGetProperty("admin.localhost", out _), Is.True, "the entry is named apart from an account's, so neither replaces the other");

        // An agent does not approve an agent: with the key, the next registration's code approves nothing, even though the agent holds it.
        var (second, next) = await Ask("The agent's own successor");
        var selfApproval = await agent.PostAsync($"/api/best/tenants/{Platform}/commands", Command("approve-admin-registration", "ApproveAdminRegistration",
            new { CorrelationId = next.Id, UserCode = UserCode.Format(next.UserCode) }, Platform));
        Assert.That(selfApproval.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), await selfApproval.Content.ReadAsStringAsync());
        Assert.That(await selfApproval.Content.ReadAsStringAsync(), Does.Contain("administrator decides"));
        Assert.That((await Json(await Redeem(second.GetProperty("device_code").GetString()!))).GetProperty("error").GetString(), Is.EqualTo("authorization_pending"));
        Assert.That((await agent.GetAsync($"/api/best/tenants/{Platform}/queries/list-expired-assets")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "the machines' lists are not the administrator's");
        Assert.That((await agent.GetAsync($"/api/best/tenants/{Tenant}/queries")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), "an account's route is nothing to an admin key");
        var holders = await Json(await agent.GetAsync($"/api/best/tenants/{Platform}/queries/list-administrators"));
        var me = holders.GetProperty("administrators").EnumerateArray().Single();
        Assert.That(me.GetProperty("adminId").GetString(), Is.EqualTo(Admin));
        Assert.That(me.GetProperty("hasKey").GetBoolean(), Is.True);
        Assert.That(me.GetProperty("keyLabel").GetString(), Is.EqualTo("Claude Code on the admin laptop"));
        Assert.That(holders.ToString(), Does.Not.Contain(holder.Hash), "never the hash");

        // 7. the agent ends its own key: the revocation names the administrator, whatever the payload said; the key then opens nothing
        before = InMemoryMessageSender.GetAllRequests().Count;
        var revoked = await agent.PostAsync($"/api/best/tenants/{Platform}/commands", Command("revoke-admin-key", "RevokeAdminKey",
            new { CorrelationId = "somebody-else", AdminId = "somebody-else" }, Platform));
        Assert.That(revoked.StatusCode, Is.EqualTo(HttpStatusCode.Created), await revoked.Content.ReadAsStringAsync());
        var revocation = await Sent("RevokeAdminKey", before);
        Assert.That(revocation, Is.Not.Null);
        var revocationData = JsonDocument.Parse(revocation!.Data!.ToString()!).RootElement;
        Assert.That(revocationData.GetProperty("CorrelationId").GetString(), Is.EqualTo(Admin));
        Assert.That(revocationData.GetProperty("AdminId").GetString(), Is.EqualTo(Admin));
        holder.Hash = null;
        var stranger = await agent.GetAsync($"/api/best/tenants/{Platform}/queries");
        Assert.That(stranger.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), "a revoked key is a stranger");
        var told = await stranger.Content.ReadAsStringAsync();
        Assert.That(told, Does.Contain("/.well-known/best/admin").And.Not.Contain("/api/best/auth/device"), "and is sent to the admin manifest, never to register an account");
    }

    [Test]
    public async Task A_decision_missing_its_code_is_told_so_and_a_json_ask_is_told_the_form()
    {
        var (_, registration) = await Ask("An agent");
        var admin = AsAdmin();
        var missing = await admin.PostAsync($"/api/best/tenants/{Platform}/commands", Command("approve-admin-registration", "ApproveAdminRegistration",
            new { CorrelationId = registration.Id }, Platform));
        Assert.That(missing.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), await missing.Content.ReadAsStringAsync());
        Assert.That(await missing.Content.ReadAsStringAsync(), Does.Contain("INVALID_PAYLOAD").And.Contain("UserCode"));
        var malformed = await admin.PostAsync($"/api/best/tenants/{Platform}/commands", Command("approve-admin-registration", "ApproveAdminRegistration",
            new { CorrelationId = registration.Id, UserCode = "not-a-code" }, Platform));
        Assert.That(malformed.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        // Neither counted as a wrong code: the right one still goes through at once.
        var approved = await admin.PostAsync($"/api/best/tenants/{Platform}/commands", Command("approve-admin-registration", "ApproveAdminRegistration",
            new { CorrelationId = registration.Id, UserCode = UserCode.Format(registration.UserCode) }, Platform));
        Assert.That(approved.StatusCode, Is.EqualTo(HttpStatusCode.Created), await approved.Content.ReadAsStringAsync());

        var asJson = await _http.PostAsync(AdminDevicePath, new StringContent("{\"client_id\":\"best-mcp\"}", Encoding.UTF8, "application/json"));
        Assert.That(asJson.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "told the form, not a bare 415");
        Assert.That(await asJson.Content.ReadAsStringAsync(), Does.Contain("invalid_request").And.Contain("form-encoded"));
    }

    [Test]
    public async Task A_refused_agent_is_told_access_denied_and_the_platform_credential_reads_the_requests_too()
    {
        var (answer, registration) = await Ask("An agent nobody asked for");
        var deviceCode = answer.GetProperty("device_code").GetString()!;
        var platform = WithKey("dev-platform-secret-synion");
        var listed = await Json(await platform.GetAsync($"/api/best/tenants/{Platform}/queries/list-admin-registrations"));
        Assert.That(listed.GetProperty("registrations").EnumerateArray().Single().GetProperty("registrationId").GetString(), Is.EqualTo(registration.Id));
        Assert.That(listed.ToString(), Does.Not.Contain(registration.UserCode));

        var before = InMemoryMessageSender.GetAllRequests().Count;
        var denied = await AsAdmin().PostAsync($"/api/best/tenants/{Platform}/commands", Command("deny-admin-registration", "DenyAdminRegistration",
            new { CorrelationId = registration.Id, UserCode = registration.UserCode, Reason = "not my agent" }, Platform));
        Assert.That(denied.StatusCode, Is.EqualTo(HttpStatusCode.Created), await denied.Content.ReadAsStringAsync());
        var denial = await Sent("DenyAdminRegistration", before);
        Assert.That(JsonDocument.Parse(denial!.Data!.ToString()!).RootElement.GetProperty("AdminId").GetString(), Is.EqualTo(Admin));
        registration.Status = RegistrationStatus.Denied; registration.AdminId = Admin; registration.DeniedAt = DateTime.UtcNow;
        await Task.Delay(1100);
        Assert.That((await Json(await Redeem(deviceCode))).GetProperty("error").GetString(), Is.EqualTo("access_denied"));
    }

    [Test]
    public async Task Five_wrong_codes_refuse_the_administrator_for_the_window()
    {
        var (_, registration) = await Ask("An agent");
        var admin = AsAdmin();
        for (var i = 0; i < 5; i++)
            Assert.That((await admin.PostAsync($"/api/best/tenants/{Platform}/commands", Command("deny-admin-registration", "DenyAdminRegistration",
                new { CorrelationId = registration.Id, UserCode = "CDFG-HJKK" }, Platform))).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        var sixth = await admin.PostAsync($"/api/best/tenants/{Platform}/commands", Command("approve-admin-registration", "ApproveAdminRegistration",
            new { CorrelationId = registration.Id, UserCode = UserCode.Format(registration.UserCode) }, Platform));
        Assert.That(sixth.StatusCode, Is.EqualTo(HttpStatusCode.TooManyRequests), "the right code after five wrong ones waits for the window");
    }

    private static string AdminSession() =>
        new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = AdminIssuer,
            Audience = Audience,
            Subject = new ClaimsIdentity([new Claim("sub", Admin), new Claim("email", "{\"address\":\"owner@example.com\",\"is_primary\":true,\"is_verified\":true}", JsonClaimValueTypes.Json)]),
            NotBefore = DateTime.UtcNow.AddHours(-1),
            Expires = DateTime.UtcNow.AddMinutes(10),
            SigningCredentials = new SigningCredentials(AdminKey, SecurityAlgorithms.RsaSha256)
        });

    private sealed class AdminFlowFactory(FakeDataReader reader) : BaasServerFactory(reader)
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("AdminJwtSettings:Issuer", AdminIssuer);
            builder.UseSetting("AdminJwtSettings:Audience", Audience);
            builder.UseSetting("AdminJwtSettings:JwksEndpoint", "http://127.0.0.1:9/.well-known/admin-jwks.json");
            builder.ConfigureServices(services =>
            {
                foreach (var d in services.Where(d => d.ServiceType == typeof(IAdminHankoKeys)).ToList()) services.Remove(d);
                services.AddSingleton<IAdminHankoKeys>(new TestAdminKeys());
            });
        }
    }

    private sealed class TestAdminKeys : IAdminHankoKeys
    {
        public IEnumerable<SecurityKey> Get(string? keyId) => [AdminKey];
        public void Refresh() { }
    }
}
