using Api.Auth;
using Contracts.Model.Accounting;
using Services;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Tests.Fakes;

namespace Tests;

/// <summary>
/// The guest's surface on the Api host (2026-09-15): what /shared/{shareId} pages read with the guest token, end to end
/// over the real scheme, controller and wire — and what a guest token opens nowhere else.
/// </summary>
[TestFixture]
public class SharedSurfaceTests
{
    private const string Tenant = "6f2a1c4e-1111-4bbb-9ccc-000000000001";
    private const string ProjectA = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f";
    private const string ProjectB = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c40";
    private const string ProductionA = "5c1d9e2a-7b3f-4a8c-9d0e-1f2a3b4c5d6e";
    private const string ProductionB = "5c1d9e2a-7b3f-4a8c-9d0e-1f2a3b4c5d6f";
    private const string RenderA = "asset://render/9a1b2c3d-4e5f-4a6b-8c7d-0e1f2a3b4c5d";
    private const string PendingA = "asset://capture/9a1b2c3d-4e5f-4a6b-8c7d-0e1f2a3b4c5e";
    private const string ImageB = "asset://image/9a1b2c3d-4e5f-4a6b-8c7d-0e1f2a3b4c5f";
    private const string BriefRequest = "Show a new developer how to make their first key.";
    private const string BriefSummary = "Goal: the keys page, for developers. Clean look, no music, about ninety seconds.";
    private const string BriefDecision = "Warmer look: clean felt cold on the first cut.";
    private const string ShareA = "eeeeeeee-0000-4000-8000-000000000001";
    private const string ShareB = "eeeeeeee-0000-4000-8000-000000000002";
    private const string RevokedA = "eeeeeeee-0000-4000-8000-000000000003";
    private const string ExpiredA = "eeeeeeee-0000-4000-8000-000000000004";

    private ApiServerFactory _factory = null!;

    private static FakeDataReader Seed() => new()
    {
        FakeUserProfile = new UserProfile { Id = Tenant, LicenseName = "Beta", Email = "a@example.com" },
        Projects =
        [
            new Contracts.Model.Composing.ProjectDto { Id = ProjectA, TenantId = Tenant, Name = "Acme Cloud", Accent = "#2563eb", LogoAssetId = null, StartedAt = DateTime.UtcNow.AddDays(-2), UpdatedAt = DateTime.UtcNow },
            new Contracts.Model.Composing.ProjectDto { Id = ProjectB, TenantId = Tenant, Name = "Other Product", StartedAt = DateTime.UtcNow.AddDays(-1), UpdatedAt = DateTime.UtcNow }
        ],
        Productions =
        [
            new Contracts.Model.Composing.ProductionDto { Id = ProductionA, TenantId = Tenant, ProjectId = ProjectA, Name = "Getting started", Purpose = "tutorial", Preset = "warm", StartedAt = DateTime.UtcNow.AddHours(-3), UpdatedAt = DateTime.UtcNow,
                Brief = new Contracts.Model.Composing.BriefDto { Request = BriefRequest, Summary = BriefSummary, RecordedAt = DateTime.UtcNow.AddHours(-2),
                    Decisions = [new Contracts.Model.Composing.BriefDecisionDto { At = DateTime.UtcNow.AddHours(-2), Text = BriefDecision }] } },
            new Contracts.Model.Composing.ProductionDto { Id = ProductionB, TenantId = Tenant, ProjectId = ProjectB, Name = "Not yours", Purpose = "demo", StartedAt = DateTime.UtcNow.AddHours(-2), UpdatedAt = DateTime.UtcNow }
        ],
        Assets =
        [
            new Contracts.Model.Composing.AssetDto { Id = RenderA, TenantId = Tenant, ProjectId = ProjectA, ProductionId = ProductionA, Kind = "render", Status = "ready", StorageKey = $"{Tenant}/{ProjectA}/render/1", Bytes = 42, CreatedAt = DateTime.UtcNow.AddHours(-1), ReadyAt = DateTime.UtcNow },
            new Contracts.Model.Composing.AssetDto { Id = PendingA, TenantId = Tenant, ProjectId = ProjectA, Kind = "capture", Status = "pending", UploadUrl = "https://minio.test/put?X-Amz-Signature=secret", UploadUrlExpiresAt = DateTime.UtcNow.AddMinutes(10), SourceUrl = "https://acme.io/logo.png?token=1", CreatedAt = DateTime.UtcNow },
            new Contracts.Model.Composing.AssetDto { Id = ImageB, TenantId = Tenant, ProjectId = ProjectB, Kind = "image", Status = "ready", StorageKey = "k", Bytes = 7, CreatedAt = DateTime.UtcNow }
        ],
        Scripts =
        [
            new Contracts.Model.Writing.ScriptDto { Id = "aaaaaaaa-0000-4000-8000-000000000001", TenantId = Tenant, ProjectId = ProjectA, Intent = "the director's brief", Status = "ready", CreatedAt = DateTime.UtcNow.AddMinutes(-10), UpdatedAt = DateTime.UtcNow, Scenes = [new Contracts.Model.Writing.SceneDto { Index = 0, Title = "Open", InMs = 0, OutMs = 4000, Narration = "We open the site.", WordBudget = 10 }] }
        ],
        Shares =
        [
            new ShareDto { Id = ShareA, TenantId = Tenant, ProjectId = ProjectA, Label = "Marta", CreatedAt = DateTime.UtcNow.AddHours(-1), ExpiresAt = DateTime.UtcNow.AddDays(29) },
            new ShareDto { Id = ShareB, TenantId = Tenant, ProjectId = ProjectB, CreatedAt = DateTime.UtcNow.AddHours(-1), ExpiresAt = DateTime.UtcNow.AddDays(29) },
            new ShareDto { Id = RevokedA, TenantId = Tenant, ProjectId = ProjectA, Status = ShareStatus.Revoked, CreatedAt = DateTime.UtcNow.AddDays(-2), ExpiresAt = DateTime.UtcNow.AddDays(28), RevokedAt = DateTime.UtcNow },
            new ShareDto { Id = ExpiredA, TenantId = Tenant, ProjectId = ProjectA, CreatedAt = DateTime.UtcNow.AddDays(-40), ExpiresAt = DateTime.UtcNow.AddDays(-10) }
        ]
    };

    [SetUp]
    public void SetUp() => _factory = new ApiServerFactory(Seed());

    [TearDown]
    public void TearDown() => _factory.Dispose();

    private static string Token(string project, string share, DateTime? expires = null, string secret = ApiServerFactory.Secret) =>
        GuestAccessToken.Issue(Tenant, project, share, expires ?? DateTime.UtcNow.AddDays(29), secret);

    private HttpClient Guest(string token)
    {
        var c = _factory.CreateClient();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage r) => JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;

    [Test]
    public async Task A_guest_reads_its_project_and_the_owners_and_the_agents_fields_are_not_on_the_wire()
    {
        using var g = Guest(Token(ProjectA, ShareA));

        var share = await Json(await g.GetAsync("/api/synion/shared/share"));
        Assert.That((share.GetProperty("projectId").GetString(), share.GetProperty("projectName").GetString(), share.GetProperty("shareId").GetString()), Is.EqualTo((ProjectA, "Acme Cloud", ShareA)));
        Assert.That(share.TryGetProperty("label", out _), Is.False, "the label is the owner's note");

        var project = await Json(await g.GetAsync("/api/synion/shared/project"));
        Assert.That(project.GetProperty("name").GetString(), Is.EqualTo("Acme Cloud"));
        Assert.That(project.GetProperty("accent").GetString(), Is.EqualTo("#2563eb"), "the brand kit is the product's public identity");
        Assert.That(project.TryGetProperty("pageUrl", out _), Is.False, "the owner's page needs the owner's sign-in");

        var productions = (await Json(await g.GetAsync("/api/synion/shared/productions"))).GetProperty("productions").EnumerateArray().ToArray();
        Assert.That(productions.Select(p => p.GetProperty("id").GetString()), Is.EqualTo(new[] { ProductionA }), "project B's production is not in project A");
        Assert.That(productions[0].TryGetProperty("pageUrl", out _), Is.False);

        var one = await g.GetAsync($"/api/synion/shared/productions/{ProductionA}");
        Assert.That(one.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That((await Json(one)).GetProperty("name").GetString(), Is.EqualTo("Getting started"));

        var assets = await Json(await g.GetAsync("/api/synion/shared/assets"));
        var ids = assets.GetProperty("assets").EnumerateArray().Select(a => a.GetProperty("id").GetString()).ToArray();
        Assert.That(ids, Is.EquivalentTo(new[] { RenderA, PendingA }));
        var text = assets.GetRawText();
        Assert.That(text, Does.Not.Contain("uploadUrl").And.Not.Contain("sourceUrl").And.Not.Contain("X-Amz-Signature").And.Not.Contain("token=1"), "a pending upload's capability and an import URL never reach a guest");
        Assert.That(assets.GetProperty("total").GetInt32(), Is.EqualTo(2));

        var byId = await g.GetAsync($"/api/synion/shared/assets/by-id?assetId={Uri.EscapeDataString(RenderA)}");
        Assert.That(byId.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        var scripts = await Json(await g.GetAsync("/api/synion/shared/scripts"));
        Assert.That(scripts.GetRawText(), Does.Not.Contain("intent").And.Not.Contain("director's brief"), "the brief to the agent is not the video");
        Assert.That(scripts.GetProperty("scripts")[0].GetProperty("scenes")[0].GetProperty("narration").GetString(), Is.EqualTo("We open the site."));
    }

    [Test]
    public async Task A_guest_of_one_project_reads_nothing_of_another_even_on_the_same_account()
    {
        using var g = Guest(Token(ProjectA, ShareA));
        Assert.That((await g.GetAsync($"/api/synion/shared/productions/{ProductionB}")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That((await g.GetAsync($"/api/synion/shared/assets/by-id?assetId={Uri.EscapeDataString(ImageB)}")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That((await g.GetAsync("/api/synion/shared/productions/not-a-uuid")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));

        using var other = Guest(Token(ProjectB, ShareB));
        Assert.That((await Json(await other.GetAsync("/api/synion/shared/project"))).GetProperty("name").GetString(), Is.EqualTo("Other Product"));
        var assets = (await Json(await other.GetAsync("/api/synion/shared/assets"))).GetProperty("assets").EnumerateArray().Select(a => a.GetProperty("id").GetString()).ToArray();
        Assert.That(assets, Is.EqualTo(new[] { ImageB }));
    }

    [Test]
    public async Task A_guest_gets_the_brief_as_the_prompt_the_page_copies_not_a_retelling_of_it()
    {
        // A guest reading through the API had the brief's fields but not the prompt the page puts on the clipboard, so an
        // agent handed a share link paraphrased the brief in its own voice (2026-09-17). The wording is the GUEST one: it
        // must never suggest BasedOn, because the source production is in someone else's account.
        using var g = Guest(Token(ProjectA, ShareA));
        var prompt = (await Json(await g.GetAsync($"/api/synion/shared/productions/{ProductionA}"))).GetProperty("prompt").GetString()!;

        Assert.That(prompt, Does.Contain("do NOT use BasedOn"), "the source is not in the reader's account");
        Assert.That(prompt, Does.Contain("start-production in my own project"), "so it starts afresh in theirs");
        Assert.That(prompt, Does.Contain("Confirm with me before you spend anything"), "a brief you did not write is a confirm");
        Assert.That(prompt, Does.Contain(BriefRequest), "the person's words, verbatim, not a retelling");
        Assert.That(prompt, Does.Contain(BriefSummary), "and the recap, verbatim");
        Assert.That(prompt, Does.Contain(BriefDecision), "and every steering decision");
        Assert.That(prompt, Does.Contain("What I want different this time:"), "with the space the reader fills in");
    }

    [Test]
    public async Task The_query_parameters_a_guest_controls_can_only_NARROW_its_project_never_widen_it()
    {
        // list-assets is the one guest route that forwards caller-supplied parameters (productionId, kind, status,
        // cursor) into the store. projectId is forced to the token's project and the store ANDs the terms, so a
        // production of ANOTHER project intersects to nothing rather than reaching past the share. Reasoned safe on
        // 2026-09-17 while auditing the surface; untested until now, which is not the same thing.
        using var g = Guest(Token(ProjectA, ShareA));

        var mine = (await Json(await g.GetAsync("/api/synion/shared/assets"))).GetProperty("assets").EnumerateArray()
            .Select(a => a.GetProperty("id").GetString()).ToArray();
        Assert.That(mine, Does.Contain(RenderA), "its own project's assets, to prove the query works at all");
        Assert.That(mine, Does.Not.Contain(ImageB), "and never the other project's");

        // A production of the OTHER project, named by a guest of this one.
        var foreign = await Json(await g.GetAsync($"/api/synion/shared/assets?productionId={ProductionB}"));
        Assert.That(foreign.GetProperty("assets").EnumerateArray().Count(), Is.Zero,
            "a foreign productionId narrows to nothing; it does not reach past the share");

        // The production of THIS project still works through the same parameter, so the filter is real, not ignored.
        var ours = await Json(await g.GetAsync($"/api/synion/shared/assets?productionId={ProductionA}"));
        Assert.That(ours.GetProperty("assets").EnumerateArray().Select(a => a.GetProperty("id").GetString()),
            Does.Contain(RenderA), "and the parameter is honoured for its own production");

        // A cursor is a position, not a filter: nonsense in it must not drop the project term.
        var cursored = await g.GetAsync("/api/synion/shared/assets?cursor=" + Uri.EscapeDataString("{\"projectId\":\"" + ProjectB + "\"}"));
        if (cursored.StatusCode == HttpStatusCode.OK)
            Assert.That((await Json(cursored)).GetProperty("assets").EnumerateArray()
                .Select(a => a.GetProperty("id").GetString()), Does.Not.Contain(ImageB),
                "a crafted cursor cannot carry the reader into another project");
        else
            Assert.That((int)cursored.StatusCode, Is.AnyOf(400, 404), "or it is simply refused");
    }

    [Test]
    public async Task Unknown_expired_revoked_forged_and_missing_tokens_answer_the_same_401()
    {
        var expected = new { error = GuestTokenAuthenticationHandler.Message };
        async Task Refused(HttpClient c, string why)
        {
            var r = await c.GetAsync("/api/synion/shared/project");
            Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), why);
            Assert.That((await Json(r)).GetProperty("error").GetString(), Is.EqualTo(expected.error), why);
            Assert.That(r.Headers.CacheControl?.NoStore, Is.True, why);
        }

        using (var c = Guest(Token(ProjectA, RevokedA))) await Refused(c, "revoked: the document is the authority");
        using (var c = Guest(Token(ProjectA, ExpiredA, DateTime.UtcNow.AddDays(29)))) await Refused(c, "expired share, even under a token that claims longer");
        using (var c = Guest(Token(ProjectA, ShareA, DateTime.UtcNow.AddMinutes(-1)))) await Refused(c, "an expired token");
        using (var c = Guest(Token(ProjectA, ShareA, secret: "not-this-hosts-secret"))) await Refused(c, "forged");
        using (var c = Guest(Token(ProjectB, ShareA))) await Refused(c, "a token whose project is not the share's");
        using (var c = Guest(Token(ProjectA, "eeeeeeee-0000-4000-8000-00000000ffff"))) await Refused(c, "a share that does not exist");
        using (var c = Guest("gt1.garbage")) await Refused(c, "not a token");
        using (var c = _factory.CreateClient()) await Refused(c, "no token at all");

        using var off = new ApiServerFactory(Seed(), sharingSecret: "");
        using var offClient = off.CreateClient();
        offClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token(ProjectA, ShareA));
        Assert.That((await offClient.GetAsync("/api/synion/shared/project")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), "the lane off refuses every guest");
    }

    [Test]
    public async Task A_guest_token_opens_no_account_endpoint_and_sends_no_command()
    {
        using var g = Guest(Token(ProjectA, ShareA));
        Assert.That((await g.GetAsync($"/api/synion/tenants/{Tenant}")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), "the account");
        Assert.That((await g.GetAsync($"/api/synion/tenants/{Tenant}/projects/{ProjectA}")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), "the owner's project route");
        Assert.That((await g.GetAsync($"/api/synion/tenants/{Tenant}/projects/{ProjectA}/shares")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), "the shares and their links");

        var before = InMemoryMessageSender.GetAllRequests().Count;
        var command = new StringContent(JsonSerializer.Serialize(new
        {
            specversion = "1.0", id = Guid.NewGuid().ToString(), source = "accounting", type = "RevokeShare", datacontenttype = "application/json",
            dataschema = "revoke-share/1.0", data = new { CorrelationId = ShareA, TenantId = Tenant }
        }), Encoding.UTF8, "application/json");
        var r = await g.PostAsync("/api/synion", command);
        Assert.That((int)r.StatusCode, Is.AnyOf(401, 403), "a share link is read-only by construction");
        Assert.That(InMemoryMessageSender.GetAllRequests().Count, Is.EqualTo(before), "nothing was queued");
    }
}
