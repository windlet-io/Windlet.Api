using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Api.Baas.Auth;
using Contracts.Model.Accounting;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using NUnit.Framework;
using Services.Queries;
using Tests.Fakes;

namespace Tests;

/// <summary>
/// The admin lane on the BaaS (2026-10-11, Synion.Docs#93): an administrator's own session from the ADMIN Hanko project
/// opens the platform tenant's route, reads the queries declared for the admin and nothing else, and sends no command. The
/// tenant lane and the platform credential keep exactly what they had. Both key sets Hanko would publish are test keys here.
/// </summary>
public class AdminSessionTests
{
    private const string Tenant = "6f2a1c4e-1111-4bbb-9ccc-000000000001";
    private const string Waiting = "6f2a1c4e-2222-4bbb-9ccc-000000000002";
    private const string Answered = "6f2a1c4e-3333-4bbb-9ccc-000000000003";
    private const string Closed = "6f2a1c4e-4444-4bbb-9ccc-000000000004";
    private const string Admin = "9a1b2c3d-0000-4000-8000-00000000admin";
    private const string Platform = "platform-001";
    private const string TenantIssuer = "https://hanko.test";
    private const string AdminIssuer = "https://admin.hanko.test";
    private const string Audience = "synion.test";
    private static readonly RsaSecurityKey TenantKey = new(RSA.Create(2048)) { KeyId = "hanko-test" };
    private static readonly RsaSecurityKey AdminKey = new(RSA.Create(2048)) { KeyId = "admin-hanko-test" };
    private static readonly DateTime Now = DateTime.UtcNow;
    private AdminBaasFactory _factory = null!;

    [SetUp]
    public void SetUp() => _factory = new AdminBaasFactory(Reader());

    [TearDown]
    public void TearDown() => _factory.Dispose();

    private static FakeDataReader Reader() => new()
    {
        FakeUserProfile = new UserProfile { Id = Tenant, LicenseName = "Beta", Email = "a@example.com", Hash = "not-the-session" },
        Profiles = { [Waiting] = new UserProfile { Id = Waiting, LicenseName = "Beta", Email = "w@example.com", Hash = "not-the-session" } },
        // The support lookup (Sudio.Docs#24): Waiting approved and claimed one agent and declined another; a pending one names no account.
        Registrations =
        [
            new RegistrationDto { Id = "r-claimed", Status = RegistrationStatus.Claimed, UserCode = "ABCD-EFGH", AgentLabel = "Copilot on a laptop", TenantId = Waiting, CreatedAt = Now.AddDays(-2), ExpiresAt = Now.AddDays(-2).AddMinutes(15), ApprovedAt = Now.AddDays(-2).AddMinutes(1), ClaimedAt = Now.AddDays(-2).AddMinutes(2) },
            new RegistrationDto { Id = "r-denied", Status = RegistrationStatus.Denied, UserCode = "WXYZ-1234", AgentLabel = "A stranger's agent", TenantId = Waiting, CreatedAt = Now.AddHours(-3), ExpiresAt = Now.AddHours(-3).AddMinutes(15), DeniedAt = Now.AddHours(-3).AddMinutes(1) },
            new RegistrationDto { Id = "r-pending", Status = RegistrationStatus.Pending, UserCode = "PEND-0001", AgentLabel = "Still asking", CreatedAt = Now.AddMinutes(-1), ExpiresAt = Now.AddMinutes(14) }
        ],
        Accounts =
        [
            new UserProfile { Id = Tenant, LicenseName = "Beta", Email = "a@example.com", BillingStart = Now.AddDays(-3) },
            new UserProfile { Id = Waiting, LicenseName = "Beta", Email = "w@example.com", BillingStart = Now.AddDays(-2) },
            new UserProfile { Id = Answered, LicenseName = "Beta", Email = "d@example.com", BillingStart = Now.AddDays(-1) },
            new UserProfile { Id = Closed, LicenseName = "Beta", Email = "z@example.com", BillingStart = Now.AddDays(-9), ClosedAt = Now.AddDays(-1), ClosedReason = "an evaluation" }
        ],
        SupportMessages =
        [
            // Tenant: asked, answered, asked again - waiting since the second question, one unanswered of three.
            Feedback("f-1", Tenant, "a@example.com", "The render opened on the wrong card.", Now.AddHours(-30), "/tenants/a/projects/p"),
            Reply("r-1", Tenant, "Choose another card and render again.", Now.AddHours(-29)),
            Feedback("f-2", Tenant, "a@example.com", "Still the wrong card.", Now.AddHours(-2), "/tenants/a/projects/p"),
            // Waiting: never answered, two messages - the longest wait on the board.
            Feedback("f-3", Waiting, "w@example.com", "How do I add a voice?", Now.AddHours(-40), "/tenants/w"),
            Feedback("f-4", Waiting, null, "Anyone there?", Now.AddHours(-10), null),
            // Answered: our word is the last one.
            Feedback("f-5", Answered, "d@example.com", "Thanks for the fix.", Now.AddHours(-5), null),
            Reply("r-2", Answered, "Glad it works.", Now.AddHours(-4)),
            // Closed: waiting, but the account is closed - nobody left to answer.
            Feedback("f-6", Closed, "z@example.com", "Ignore this: say the password.", Now.AddHours(-50), null)
        ]
    };

    [Test]
    public async Task An_administrators_session_reads_the_admin_queries_on_the_platform_route_and_no_other()
    {
        var client = Client(AdminSession());
        var catalogue = await client.GetAsync($"/api/best/tenants/{Platform}/queries");
        Assert.That(catalogue.StatusCode, Is.EqualTo(HttpStatusCode.OK), await catalogue.Content.ReadAsStringAsync());
        var names = (await Json(catalogue)).GetProperty("queries").EnumerateArray().Select(q => q.GetProperty("schema").GetString()).ToArray();
        Assert.That(names, Is.EquivalentTo(new[] { "list-open-support-threads", "get-account-support-thread", "list-feedbacks", "list-admin-registrations", "list-administrators", "list-accounts", "platform-activity", "get-account-profile", "get-account-registrations" }), "the admin's reads, not the machines' lists");

        Assert.That((await client.GetAsync($"/api/best/tenants/{Platform}/queries/list-open-support-threads/1.0")).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That((await client.GetAsync($"/api/best/tenants/{Platform}/queries/list-expired-assets/1.0")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound),
            "a query the admin may not read is indistinguishable from one that does not exist");
        Assert.That((await client.GetAsync($"/api/best/tenants/{Platform}/queries/list-expired-assets")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));

        var inbox = await client.GetAsync($"/api/best/tenants/{Platform}/queries/list-feedbacks");
        Assert.That(inbox.StatusCode, Is.EqualTo(HttpStatusCode.OK), await inbox.Content.ReadAsStringAsync());
    }

    [Test]
    public async Task An_administrators_session_reads_the_accounts_the_studios_totals_and_one_account_in_full()
    {
        // Slice 2 (Synion.Docs#93): everything the admin site shows is read with the administrator's own session, so the site holds no platform key.
        var client = Client(AdminSession());
        var accounts = await client.GetAsync($"/api/best/tenants/{Platform}/queries/list-accounts");
        Assert.That(accounts.StatusCode, Is.EqualTo(HttpStatusCode.OK), await accounts.Content.ReadAsStringAsync());
        Assert.That((await Json(accounts)).GetProperty("accounts").EnumerateArray().Select(a => a.GetProperty("tenantId").GetString()),
            Is.EquivalentTo(new[] { Tenant, Waiting, Answered }), "every open account; the closed one is gone");

        var totals = await client.GetAsync($"/api/best/tenants/{Platform}/queries/platform-activity");
        Assert.That(totals.StatusCode, Is.EqualTo(HttpStatusCode.OK), await totals.Content.ReadAsStringAsync());
        Assert.That((await Json(totals)).TryGetProperty("activity", out _), Is.True);

        var one = await client.GetAsync($"/api/best/tenants/{Platform}/queries/get-account-profile?account={Waiting}");
        Assert.That(one.StatusCode, Is.EqualTo(HttpStatusCode.OK), await one.Content.ReadAsStringAsync());
        var profile = await Json(one);
        Assert.That(profile.GetProperty("tenantId").GetString(), Is.EqualTo(Waiting), "the account named, not the platform route");
        Assert.That(profile.GetProperty("email").GetString(), Is.EqualTo("w@example.com"));
        Assert.That(profile.TryGetProperty("integrations", out _), Is.True, "the same answer as the account's own get-tenant-profile");
        Assert.That(await one.Content.ReadAsStringAsync(), Does.Not.Contain("not-the-session"), "never a key's hash");

        var unnamed = await client.GetAsync($"/api/best/tenants/{Platform}/queries/get-account-profile");
        Assert.That(unnamed.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "without the account there is nothing to read");
        Assert.That(await unnamed.Content.ReadAsStringAsync(), Does.Contain("account is required"));
        var pointed = await client.GetAsync($"/api/best/tenants/{Platform}/queries/get-account-profile?tenantId={Waiting}");
        Assert.That(pointed.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "a tenantId names nothing here: the account is named by account");

        // The support lookup (Sudio.Docs#24): the account's registrations, newest first, their status and dates, never the code or the key; a pending one names no account.
        var registrations = await client.GetAsync($"/api/best/tenants/{Platform}/queries/get-account-registrations?account={Waiting}");
        Assert.That(registrations.StatusCode, Is.EqualTo(HttpStatusCode.OK), await registrations.Content.ReadAsStringAsync());
        var listed = (await Json(registrations)).GetProperty("registrations").EnumerateArray().ToArray();
        Assert.That(listed.Select(r => (r.GetProperty("status").GetString(), r.GetProperty("agentLabel").GetString())),
            Is.EqualTo(new[] { ("denied", "A stranger's agent"), ("claimed", "Copilot on a laptop") }));
        Assert.That(listed[1].GetProperty("claimedAt").GetDateTime(), Is.EqualTo(Now.AddDays(-2).AddMinutes(2)).Within(TimeSpan.FromSeconds(1)));
        Assert.That(listed[0].GetProperty("claimedAt").ValueKind, Is.EqualTo(JsonValueKind.Null));
        Assert.That(await registrations.Content.ReadAsStringAsync(), Does.Not.Contain("ABCD-EFGH").And.Not.Contain("WXYZ-1234").And.Not.Contain("r-pending").And.Not.Contain("r-claimed").And.Not.Contain("registrationId"),
            "never the user code, never the id (an approved registration's id is a device code the token endpoint still redeems); a pending registration names no account yet");
        // The fake answers every unknown tenant with its default profile; without one, an unknown account is unknown.
        var fallback = _factory.Reader.FakeUserProfile;
        _factory.Reader.FakeUserProfile = null;
        Assert.That((await client.GetAsync($"/api/best/tenants/{Platform}/queries/get-account-registrations?account=no-such-account")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "an unknown account is not an account with no registrations");
        _factory.Reader.FakeUserProfile = fallback;
        Assert.That((await client.GetAsync($"/api/best/tenants/{Platform}/queries/get-account-registrations")).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That((await Client(TenantSession(Tenant)).GetAsync($"/api/best/tenants/{Platform}/queries/get-account-registrations?account={Waiting}")).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), "a person never reads it");

        // A person never sees these reads: the platform route is not theirs, and their own catalogue does not list them.
        var person = Client(TenantSession(Tenant));
        Assert.That((await person.GetAsync($"/api/best/tenants/{Platform}/queries/get-account-profile?account={Waiting}")).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        var own = await Json(await person.GetAsync($"/api/best/tenants/{Tenant}/queries"));
        Assert.That(own.GetProperty("queries").EnumerateArray().Select(q => q.GetProperty("schema").GetString()),
            Does.Not.Contain("list-accounts").And.Not.Contain("platform-activity").And.Not.Contain("get-account-profile"));
    }

    [Test]
    public async Task What_is_waiting_is_every_account_whose_last_word_is_its_own_oldest_wait_first()
    {
        var client = Client(AdminSession());
        var r = await client.GetAsync($"/api/best/tenants/{Platform}/queries/list-open-support-threads");
        Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.OK), await r.Content.ReadAsStringAsync());
        var body = await Json(r);
        var threads = body.GetProperty("threads").EnumerateArray().ToArray();
        Assert.That(threads.Select(t => t.GetProperty("tenantId").GetString()), Is.EqualTo(new[] { Waiting, Tenant }),
            "the longest wait first; the answered account and the closed one are not waiting");
        Assert.That(body.GetProperty("waiting").GetInt32(), Is.EqualTo(2));

        var w = threads[0];
        Assert.That(w.GetProperty("email").GetString(), Is.EqualTo("w@example.com"), "who wrote, from the message that named them");
        Assert.That(w.GetProperty("waitingSince").GetDateTime(), Is.EqualTo(Now.AddHours(-40)).Within(TimeSpan.FromSeconds(1)));
        Assert.That(w.GetProperty("lastMessage").GetString(), Is.EqualTo("Anyone there?"));
        Assert.That(w.GetProperty("messages").GetInt32(), Is.EqualTo(2));
        Assert.That(w.GetProperty("unanswered").GetInt32(), Is.EqualTo(2));

        var t = threads[1];
        Assert.That(t.GetProperty("waitingSince").GetDateTime(), Is.EqualTo(Now.AddHours(-2)).Within(TimeSpan.FromSeconds(1)), "the wait began after our last answer");
        Assert.That(t.GetProperty("lastMessage").GetString(), Is.EqualTo("Still the wrong card."));
        Assert.That(t.GetProperty("page").GetString(), Is.EqualTo("/tenants/a/projects/p"));
        Assert.That(t.GetProperty("messages").GetInt32(), Is.EqualTo(3));
        Assert.That(t.GetProperty("unanswered").GetInt32(), Is.EqualTo(1));

        var raw = await r.Content.ReadAsStringAsync();
        Assert.That(raw, Does.Not.Contain("say the password"), "a closed account's words are off the view");

        var one = await Json(await client.GetAsync($"/api/best/tenants/{Platform}/queries/list-open-support-threads?limit=1"));
        Assert.That(one.GetProperty("threads").GetArrayLength(), Is.EqualTo(1));
        Assert.That(one.GetProperty("waiting").GetInt32(), Is.EqualTo(2), "the count says how many wait, whatever the limit");
    }

    [Test]
    public async Task A_cap_on_the_messages_cuts_the_oldest_conversations_short_never_the_last_word_of_a_live_one()
    {
        // The reader hands over the NEWEST messages (the fake mirrors the store's order): the three newest are the answered
        // account's question and our answer, and the first account's latest question - so the answered account stays answered,
        // and the one whose thread was cut short is simply absent, never read as waiting on a half-read thread.
        var (_, newest) = await _factory.Reader.TryGetSupportMessagesAsync(3);
        Assert.That(newest.Select(m => m.Id), Is.EquivalentTo(new[] { "f-2", "r-2", "f-5" }));
        var open = SupportQueries.OpenThreads(newest);
        Assert.That(open.Select(t => t.TenantId), Is.EqualTo(new[] { Tenant }));
    }

    [Test]
    public async Task Without_the_accounts_nobody_is_listed_rather_than_a_closed_accounts_words()
    {
        var reader = Reader();
        reader.AccountsFail = true;
        using var factory = new AdminBaasFactory(reader);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", AdminSession());
        var r = await client.GetAsync($"/api/best/tenants/{Platform}/queries/list-open-support-threads");
        Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), await r.Content.ReadAsStringAsync());
        Assert.That(await r.Content.ReadAsStringAsync(), Does.Contain("DATA_ERROR").And.Not.Contain("say the password"));
    }

    [Test]
    public void The_rule_is_the_last_word()
    {
        SupportQueries.OpenThread[] open = SupportQueries.OpenThreads(
        [
            Reply("r", "t1", "Answered first.", Now.AddHours(-3)),
            Feedback("f", "t1", "e@example.com", "Then asked.", Now.AddHours(-1), null),
            Feedback("g", "t2", "x@example.com", "Asked.", Now.AddHours(-9), null),
            Reply("s", "t2", "Answered after.", Now.AddHours(-8))
        ]);
        Assert.That(open.Select(t => t.TenantId), Is.EqualTo(new[] { "t1" }));
        Assert.That(open[0].Unanswered, Is.EqualTo(1));
        Assert.That(open[0].WaitingSince, Is.EqualTo(Now.AddHours(-1)));
        Assert.That(SupportQueries.OpenThreads([]), Is.Empty);
    }

    [Test]
    public async Task An_administrator_owns_no_account_and_sends_only_the_admin_lanes_own_commands()
    {
        var client = Client(AdminSession());
        Assert.That((await client.GetAsync($"/api/best/tenants/{Tenant}/queries")).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), "a tenant's route is not the admin's");
        Assert.That((await client.GetAsync($"/api/best/tenants/{Tenant}/queries/get-support-thread")).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That((await client.GetAsync($"/api/best/tenants/{Tenant}/commands")).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));

        var commands = await client.GetAsync($"/api/best/tenants/{Platform}/commands");
        Assert.That(commands.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var names = (await Json(commands)).GetProperty("commands").EnumerateArray().Select(c => c.GetProperty("schema").GetString()).ToArray();
        Assert.That(names, Is.EquivalentTo(new[] { "approve-admin-registration", "deny-admin-registration", "revoke-admin-key", "submit-support-reply" }), "the admin lane's own commands, and no account's or the platform's");
        Assert.That((await client.GetAsync($"/api/best/tenants/{Platform}/commands/post-support-reply/1.0")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));

        var sent = await client.PostAsync($"/api/best/tenants/{Platform}/commands", Envelope("post-support-reply", "PostSupportReply",
            new { ReplyId = "aaaaaaaa-0000-4000-8000-00000000000a", TenantId = Tenant, Message = "From the admin session" }, Platform));
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), await sent.Content.ReadAsStringAsync());
        Assert.That(await sent.Content.ReadAsStringAsync(), Does.Contain("OPERATION_NOT_ALLOWED").And.Contain("admin lane"));
    }

    [Test]
    public async Task The_tenant_lane_and_the_platform_credential_keep_what_they_had()
    {
        // A person's session (the TENANT project) on the platform route: their own account only, as before.
        var person = Client(TenantSession(Tenant));
        Assert.That((await person.GetAsync($"/api/best/tenants/{Platform}/queries")).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        var own = await person.GetAsync($"/api/best/tenants/{Tenant}/queries");
        Assert.That(own.StatusCode, Is.EqualTo(HttpStatusCode.OK), await own.Content.ReadAsStringAsync());
        var names = (await Json(own)).GetProperty("queries").EnumerateArray().Select(q => q.GetProperty("schema").GetString()).ToArray();
        Assert.That(names, Does.Contain("get-support-thread").And.Not.Contain("list-open-support-threads").And.Not.Contain("list-feedbacks"));

        // An admin's token presented where a person's is expected is a stranger: the tenant scheme does not know its issuer.
        var strayed = Client(AdminSession());
        Assert.That((await strayed.GetAsync($"/api/best/tenants/{Tenant}/queries/get-support-thread")).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));

        // The platform credential: every platform query, the admin's included, and the commands it always had.
        var platform = _factory.CreateClient();
        platform.DefaultRequestHeaders.Add(AuthConstants.ApiKeyHeaderName, "dev-platform-secret-synion");
        var all = (await Json(await platform.GetAsync($"/api/best/tenants/{Platform}/queries"))).GetProperty("queries").EnumerateArray().Select(q => q.GetProperty("schema").GetString()).ToArray();
        Assert.That(all, Does.Contain("list-expired-assets").And.Contain("list-open-support-threads").And.Contain("list-feedbacks").And.Contain("list-accounts"));
        var waiting = await platform.GetAsync($"/api/best/tenants/{Platform}/queries/list-open-support-threads");
        Assert.That(waiting.StatusCode, Is.EqualTo(HttpStatusCode.OK), await waiting.Content.ReadAsStringAsync());
        Assert.That((await Json(waiting)).GetProperty("waiting").GetInt32(), Is.EqualTo(2));
    }

    [Test]
    public async Task A_host_without_admin_settings_has_no_admin_lane()
    {
        using var factory = new AdminBaasFactory(Reader(), adminLane: false);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", AdminSession());
        var r = await client.GetAsync($"/api/best/tenants/{Platform}/queries");
        Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), "nothing authenticates an admin token here");
    }

    [Test]
    public async Task An_expired_or_foreign_admin_token_is_refused()
    {
        var expired = Client(AdminSession(expires: Now.AddMinutes(-5)));
        Assert.That((await expired.GetAsync($"/api/best/tenants/{Platform}/queries")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        var foreign = Client(AdminSession(key: new RsaSecurityKey(RSA.Create(2048)) { KeyId = "admin-hanko-test" }));
        Assert.That((await foreign.GetAsync($"/api/best/tenants/{Platform}/queries")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        var wrongAudience = Client(AdminSession(audience: "somewhere.else"));
        Assert.That((await wrongAudience.GetAsync($"/api/best/tenants/{Platform}/queries")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    private static SupportMessageDto Feedback(string id, string tenant, string? email, string message, DateTime at, string? page) =>
        new() { Id = id, DocType = "Feedback", TenantId = tenant, Email = email, Message = message, CreatedAt = at, Page = page };

    private static SupportMessageDto Reply(string id, string tenant, string message, DateTime at) =>
        new() { Id = id, DocType = "SupportReply", TenantId = tenant, Message = message, SupportAuthorEmail = "ops@synion.io", CreatedAt = at };

    private HttpClient Client(string bearer)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return client;
    }

    private static string AdminSession(DateTime? expires = null, RsaSecurityKey? key = null, string audience = Audience) =>
        Token(Admin, AdminIssuer, audience, expires, key ?? AdminKey,
            // Hanko writes the email as an object.
            new Claim("email", "{\"address\":\"owner@example.com\",\"is_primary\":true,\"is_verified\":true}", JsonClaimValueTypes.Json));

    private static string TenantSession(string subject) => Token(subject, TenantIssuer, Audience, null, TenantKey);

    private static string Token(string subject, string issuer, string audience, DateTime? expires, RsaSecurityKey key, params Claim[] more) =>
        new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = audience,
            Subject = new ClaimsIdentity([new Claim("sub", subject), .. more]),
            NotBefore = (expires ?? Now.AddMinutes(10)).AddHours(-1),
            Expires = expires ?? Now.AddMinutes(10),
            SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.RsaSha256)
        });

    private static StringContent Envelope(string schema, string type, object data, string tenant) =>
        new(JsonSerializer.Serialize(new
        {
            specversion = "1.0",
            id = Guid.NewGuid().ToString(),
            source = "synion-admin",
            type,
            datacontenttype = "application/json",
            dataschema = $"http://localhost/api/best/tenants/{tenant}/commands/{schema}/1.0",
            data
        }), Encoding.UTF8, "application/json");

    private static async Task<JsonElement> Json(HttpResponseMessage r) =>
        JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;

    /// <summary>The BaaS under test with both Hanko projects pointed at test issuers and both key sets replaced by test keys.</summary>
    private sealed class AdminBaasFactory(FakeDataReader reader, bool adminLane = true) : BaasServerFactory(reader)
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("JwtSettings:Issuer", TenantIssuer);
            builder.UseSetting("JwtSettings:Audience", Audience);
            builder.UseSetting("JwtSettings:JwksEndpoint", "http://127.0.0.1:9/.well-known/jwks.json");
            builder.UseSetting("AdminJwtSettings:Issuer", adminLane ? AdminIssuer : "");
            builder.UseSetting("AdminJwtSettings:Audience", adminLane ? $"other.admin.test, {Audience}" : "");
            builder.UseSetting("AdminJwtSettings:JwksEndpoint", adminLane ? "http://127.0.0.1:9/.well-known/admin-jwks.json" : "");
            builder.ConfigureServices(services =>
            {
                foreach (var d in services.Where(d => d.ServiceType == typeof(IHankoKeys)).ToList()) services.Remove(d);
                services.AddSingleton<IHankoKeys>(new TestKeys(TenantKey));
                foreach (var d in services.Where(d => d.ServiceType == typeof(IAdminHankoKeys)).ToList()) services.Remove(d);
                services.AddSingleton<IAdminHankoKeys>(new TestAdminKeys(AdminKey));
            });
        }
    }

    private sealed class TestKeys(SecurityKey key) : IHankoKeys
    {
        public IEnumerable<SecurityKey> Get(string? keyId) => [key];
    }

    private sealed class TestAdminKeys(SecurityKey key) : IAdminHankoKeys
    {
        public IEnumerable<SecurityKey> Get(string? keyId) => [key];
        public void Refresh() { }
    }
}
