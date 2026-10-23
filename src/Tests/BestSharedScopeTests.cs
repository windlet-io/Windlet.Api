using Contracts.Model.Accounting;
using Services;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Tests.Fakes;

namespace Tests;

/// <summary>
/// A SHARED PROJECT AS A BEST SCOPE (2026-09-17): /api/best/shares/{shareId} over the real BaaS pipeline.
///
/// The point of doing it in BEST rather than as an endpoint of our own is discovery: an agent handed a link reads
/// /.well-known/best, finds the service, and asks — the same protocol, the same query names, the same envelopes as a
/// tenant, with the link's own credential and a catalogue narrowed to what a share opens. These tests hold that shape,
/// and hold the scope: a share reaches its own project and nothing else, and can change nothing at all.
/// </summary>
[TestFixture]
public class BestSharedScopeTests
{
    private const string Tenant = "tenant-a";
    private const string ApiKey = "tenant-a-secret-key";
    private const string ProjectA = "cccccccc-0000-4000-8000-000000000001";
    private const string ProjectB = "cccccccc-0000-4000-8000-000000000002";
    private const string ProductionA = "5c1d9e2a-7b3f-4a8c-9d0e-1f2a3b4c5d6e";
    private const string ProductionB = "5c1d9e2a-7b3f-4a8c-9d0e-1f2a3b4c5d6f";
    private const string ArchivedProductionA = "5c1d9e2a-7b3f-4a8c-9d0e-1f2a3b4c5d70";
    private const string RenderA = "asset://render/9a1b2c3d-4e5f-4a6b-8c7d-0e1f2a3b4c5d";
    private const string ImageB = "asset://image/9a1b2c3d-4e5f-4a6b-8c7d-0e1f2a3b4c5f";
    private const string ShareA = "eeeeeeee-0000-4000-8000-00000000aaaa";
    private const string RevokedA = "eeeeeeee-0000-4000-8000-00000000bbbb";

    private BaasServerFactory _factory = null!;

    [SetUp]
    public void SetUp() => _factory = new BaasServerFactory(new FakeDataReader
    {
        FakeUserProfile = new UserProfile { Id = Tenant, LicenseName = "Beta", Email = "a@example.com", Hash = Api.Baas.Auth.AuthConstants.Sha256Hex(ApiKey) },
        Projects =
        [
            new Contracts.Model.Composing.ProjectDto { Id = ProjectA, TenantId = Tenant, Name = "Acme Cloud", StartedAt = DateTime.UtcNow.AddDays(-2), UpdatedAt = DateTime.UtcNow },
            new Contracts.Model.Composing.ProjectDto { Id = ProjectB, TenantId = Tenant, Name = "Other Product", StartedAt = DateTime.UtcNow.AddDays(-1), UpdatedAt = DateTime.UtcNow }
        ],
        Productions =
        [
            new Contracts.Model.Composing.ProductionDto { Id = ProductionA, TenantId = Tenant, ProjectId = ProjectA, Name = "Getting started", Purpose = "tutorial", StartedAt = DateTime.UtcNow.AddHours(-3), UpdatedAt = DateTime.UtcNow, BriefJson = FakeDataReader.SomeBriefJson },
            new Contracts.Model.Composing.ProductionDto { Id = ProductionB, TenantId = Tenant, ProjectId = ProjectB, Name = "Not yours", Purpose = "demo", StartedAt = DateTime.UtcNow.AddHours(-2), UpdatedAt = DateTime.UtcNow },
            // Closed, inside the shared project: a guest agent gets the same default the owner's agent does.
            new Contracts.Model.Composing.ProductionDto { Id = ArchivedProductionA, TenantId = Tenant, ProjectId = ProjectA, Name = "The old cut", Purpose = "tutorial", Status = "archived", StartedAt = DateTime.UtcNow.AddHours(-1), UpdatedAt = DateTime.UtcNow, ArchivedAt = DateTime.UtcNow.AddMinutes(-30) }
        ],
        Assets =
        [
            new Contracts.Model.Composing.AssetDto { Id = RenderA, TenantId = Tenant, ProjectId = ProjectA, ProductionId = ProductionA, Kind = "render", Status = "ready", StorageKey = $"{Tenant}/{ProjectA}/render/1", Bytes = 42, CreatedAt = DateTime.UtcNow.AddHours(-1), ReadyAt = DateTime.UtcNow },
            new Contracts.Model.Composing.AssetDto { Id = ImageB, TenantId = Tenant, ProjectId = ProjectB, Kind = "image", Status = "ready", StorageKey = "k", Bytes = 7, CreatedAt = DateTime.UtcNow }
        ],
        Shares =
        [
            new ShareDto { Id = ShareA, TenantId = Tenant, ProjectId = ProjectA, CreatedAt = DateTime.UtcNow.AddHours(-1), ExpiresAt = DateTime.UtcNow.AddDays(29) },
            new ShareDto { Id = RevokedA, TenantId = Tenant, ProjectId = ProjectA, Status = ShareStatus.Revoked, CreatedAt = DateTime.UtcNow.AddHours(-1), ExpiresAt = DateTime.UtcNow.AddDays(29), RevokedAt = DateTime.UtcNow.AddMinutes(-5) }
        ]
    });

    [TearDown]
    public void TearDown() => _factory.Dispose();

    private static string Token(string project, string share, DateTime? expires = null, string secret = BaasServerFactory.SharingSecret) =>
        GuestAccessToken.Issue(Tenant, project, share, expires ?? DateTime.UtcNow.AddDays(29), secret);

    private HttpClient Guest(string token)
    {
        var c = _factory.CreateClient();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage r) => JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;

    [Test]
    public async Task The_manifest_declares_the_share_as_a_service_and_a_scope_not_as_an_annex()
    {
        // The whole reason to do this in BEST: an agent finds it the ordinary way. It was briefly a `sharedProjects`
        // block bolted beside `services` — an endpoint of ours advertised from inside the protocol's own discovery
        // document, which MCP could not carry. That shape must not come back.
        var best = (await Json(await _factory.CreateClient().GetAsync("/.well-known/best"))).GetProperty("best");

        // BEST 0.9.11: a surface opened by a different credential is a service with an authentication block of its own
        // and ordinary capabilities. The token names the share, so the endpoint carries no share id and no template.
        var service = best.GetProperty("services").GetProperty("io.synion.studio.shared");
        Assert.That(service.GetProperty("http").GetProperty("endpoint").GetString(), Does.EndWith("/api/best/shared"));
        Assert.That(service.GetProperty("authentication").GetProperty("type").GetString(), Is.EqualTo("bearer"));
        var description = service.GetProperty("description").GetString()!;
        Assert.That(description, Does.Contain("read-only"));
        Assert.That(description, Has.Length.LessThanOrEqualTo(500).And.Not.Contain("http").And.Not.Contain("Bearer").And.Not.Contain("{"), "what it is, not how to reach it");
        Assert.That(best.GetProperty("capabilities").EnumerateArray().Any(c => c.GetProperty("service").GetString() == "io.synion.studio.shared" && c.GetProperty("name").GetString() == "io.best.agents.queries"), Is.True, "reachable by structure");

        Assert.That(best.TryGetProperty("shares", out _), Is.False, "no root key the protocol does not define");
        Assert.That(best.TryGetProperty("sharedProjects", out _), Is.False, "the annex is gone and does not come back");
    }

    [Test]
    public async Task A_share_answers_its_own_catalogue_and_opens_only_the_read_queries()
    {
        using var g = Guest(Token(ProjectA, ShareA));

        var index = await Json(await g.GetAsync($"/api/best/shares/{ShareA}"));
        Assert.That(index.GetProperty("service").GetString(), Is.EqualTo("io.synion.studio.shared"));
        Assert.That(index.GetProperty("readOnly").GetBoolean(), Is.True);

        var catalogue = (await Json(await g.GetAsync($"/api/best/shares/{ShareA}/queries")))
            .GetProperty("queries").EnumerateArray().Select(q => q.GetProperty("schema").GetString()).ToArray();
        Assert.That(catalogue, Is.EquivalentTo(GuestSurface.Queries), "exactly what a share opens, no more");

        // A query the studio answers for a tenant but a share does not open.
        Assert.That((await g.GetAsync($"/api/best/shares/{ShareA}/queries/get-tenant-profile")).StatusCode,
            Is.EqualTo(HttpStatusCode.NotFound), "a share reaches no account-level query");
    }

    [Test]
    public async Task A_share_reads_its_own_project_and_nothing_of_another()
    {
        using var g = Guest(Token(ProjectA, ShareA));
        var root = $"/api/best/shares/{ShareA}/queries";

        Assert.That((await Json(await g.GetAsync($"{root}/get-project"))).GetProperty("name").GetString(), Is.EqualTo("Acme Cloud"));

        var productions = (await Json(await g.GetAsync($"{root}/list-productions")))
            .GetProperty("productions").EnumerateArray().Select(p => p.GetProperty("id").GetString()).ToArray();
        Assert.That(productions, Is.EqualTo(new[] { ProductionA }), "its project's videos still in play, and only those: the archived one is left out as it is for the owner");

        // status narrows INSIDE the share, never out of it: the closed one is the shared project's, never the other project's.
        var closed = (await Json(await g.GetAsync($"{root}/list-productions?status=archived")))
            .GetProperty("productions").EnumerateArray().Select(p => p.GetProperty("id").GetString()).ToArray();
        Assert.That(closed, Is.EqualTo(new[] { ArchivedProductionA }));
        var every = (await Json(await g.GetAsync($"{root}/list-productions?status=all")))
            .GetProperty("productions").EnumerateArray().Select(p => p.GetProperty("id").GetString()).ToArray();
        Assert.That(every, Is.EquivalentTo(new[] { ProductionA, ArchivedProductionA }), "and all still cannot reach the other project");

        // The other project, named directly — not found, so the answer says nothing about it existing.
        Assert.That((await g.GetAsync($"{root}/get-production?productionId={ProductionB}")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That((await g.GetAsync($"{root}/get-asset?assetId={Uri.EscapeDataString(ImageB)}")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));

        // A caller-supplied projectId is not listened to: the grant's is set after it is dropped.
        var pointed = (await Json(await g.GetAsync($"{root}/list-assets?projectId={ProjectB}")))
            .GetProperty("assets").EnumerateArray().Select(a => a.GetProperty("id").GetString()).ToArray();
        Assert.That(pointed, Does.Contain(RenderA), "still its own project");
        Assert.That(pointed, Does.Not.Contain(ImageB), "never the one the caller asked for");
    }

    [Test]
    public async Task A_shared_production_carries_the_brief_as_a_prompt()
    {
        using var g = Guest(Token(ProjectA, ShareA));
        var production = await Json(await g.GetAsync($"/api/best/shares/{ShareA}/queries/get-production?productionId={ProductionA}"));
        var prompt = production.GetProperty("prompt").GetString()!;
        Assert.That(prompt, Does.Contain("do NOT use BasedOn"), "the source is not in the reader's account");
        Assert.That(prompt, Does.Contain("What was asked last time:"), "and the brief is written out, not retold");
    }

    [Test]
    public async Task A_share_sends_no_command_and_a_tenant_key_opens_no_share()
    {
        using var g = Guest(Token(ProjectA, ShareA));

        // There is no command surface on the scope at all — not a 403, a 404: it does not exist.
        var command = new StringContent("{}", Encoding.UTF8, "application/json");
        var posted = await g.PostAsync($"/api/best/shares/{ShareA}/commands", command);
        Assert.That((int)posted.StatusCode, Is.AnyOf(404, 405), "a share is read-only by construction");
        Assert.That((await g.GetAsync($"/api/best/shares/{ShareA}/workflows")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "and runs no recipe");

        // The two credentials do not cross.
        var tenantKey = _factory.CreateClient();
        tenantKey.DefaultRequestHeaders.Add("X-Api-Key", ApiKey);
        Assert.That((int)(await tenantKey.GetAsync($"/api/best/shares/{ShareA}/queries")).StatusCode, Is.AnyOf(401, 403), "a tenant key opens no share");

        using var shareToken = Guest(Token(ProjectA, ShareA));
        Assert.That((int)(await shareToken.GetAsync($"/api/best/tenants/{Tenant}/queries")).StatusCode, Is.AnyOf(401, 403), "and a share token opens no tenant");
    }

    [Test]
    public async Task A_revoked_or_forged_link_and_a_shareId_that_is_not_the_tokens_are_all_refused()
    {
        async Task Refused(HttpClient c, string path, string why) =>
            Assert.That((int)(await c.GetAsync(path)).StatusCode, Is.AnyOf(401, 403, 404), why);

        using (var c = Guest(Token(ProjectA, RevokedA))) await Refused(c, $"/api/best/shares/{RevokedA}/queries", "revoked: the document is the authority, every request");
        using (var c = Guest(Token(ProjectA, ShareA, DateTime.UtcNow.AddMinutes(-1)))) await Refused(c, $"/api/best/shares/{ShareA}/queries", "an expired token");
        using (var c = Guest(Token(ProjectA, ShareA, secret: "not-this-hosts-secret"))) await Refused(c, $"/api/best/shares/{ShareA}/queries", "forged");
        using (var c = _factory.CreateClient()) await Refused(c, $"/api/best/shares/{ShareA}/queries", "no token at all");

        // A valid token for share A, pointed at another share by editing the URL.
        using var mismatched = Guest(Token(ProjectA, ShareA));
        await Refused(mismatched, $"/api/best/shares/{RevokedA}/queries", "the route share must be the token's own");
    }
}
