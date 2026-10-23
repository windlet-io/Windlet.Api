using Api.Baas.Auth;
using Contracts.Model.Accounting;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Tests.Fakes;

namespace Tests;

/// <summary>
/// End-to-end over the real BaaS pipeline: discovery, authentication, the command gates, the query
/// catalogue and the recipes — what best-mcp and a naive agent actually hit.
/// </summary>
[TestFixture]
public class BestSurfaceTests
{
    private const string CardId = "asset://clip/cccccccc-0000-4000-8000-000000000001";
    private const string FootageId = "asset://capture/cccccccc-0000-4000-8000-000000000002";
    private const string SecondCaptureId = "asset://capture/cccccccc-0000-4000-8000-000000000003";
    private const string ScriptId = "cccccccc-0000-4000-8000-000000000004";
    private const string ProjectId = "cccccccc-0000-4000-8000-000000000001";
    private const string ProductionId = "5c1d9e2a-7b3f-4a8c-9d0e-1f2a3b4c5d6e";
    private const string ArchivedProductionId = "5c1d9e2a-7b3f-4a8c-9d0e-1f2a3b4c5d6f";
    private const string Tenant = "tenant-a";
    private const string ApiKey = "tenant-a-secret-key";
    private const string PlatformKey = "dev-platform-secret-synion";
    private const string ExpiredAssetId = "asset://render/dddddddd-0000-4000-8000-000000000001";
    private const string WordlessRenderId = "asset://render/dddddddd-0000-4000-8000-000000000005";
    private const string ClosedTenant = "tenant-z";
    private const string LiveShareId = "eeeeeeee-0000-4000-8000-000000000001";
    private const string RevokedShareId = "eeeeeeee-0000-4000-8000-000000000002";
    private const string ExpiredShareId = "eeeeeeee-0000-4000-8000-000000000003";

    private BaasServerFactory _factory = null!;
    private HttpClient _anon = null!;

    [SetUp]
    public void SetUp()
    {
        var reader = new FakeDataReader
        {
            FakeUserProfile = new UserProfile { Id = Tenant, LicenseName = "Beta", Email = "a@example.com", Hash = AuthConstants.Sha256Hex(ApiKey) },
            Projects = [new Contracts.Model.Composing.ProjectDto { Id = ProjectId, TenantId = Tenant, Name = "Auth walkthrough", Accent = "#2563eb", StartedAt = DateTime.UtcNow.AddHours(-1), UpdatedAt = DateTime.UtcNow }],
            Productions =
            [
                new Contracts.Model.Composing.ProductionDto { Id = ProductionId, TenantId = Tenant, ProjectId = ProjectId, Name = "Getting started", Purpose = "tutorial", Preset = "warm", StartedAt = DateTime.UtcNow.AddMinutes(-30), UpdatedAt = DateTime.UtcNow, BriefJson = FakeDataReader.SomeBriefJson,
                    FootageAssetId = FootageId, ScriptId = ScriptId, Revision = 3, PlacementsJson = "[{\"AssetId\":\"" + CardId + "\",\"At\":\"start\",\"VoiceFromStart\":true}]" },
                // Closed with archive-production, and the NEWER of the two: it must still be absent from the default list.
                new Contracts.Model.Composing.ProductionDto { Id = ArchivedProductionId, TenantId = Tenant, ProjectId = ProjectId, Name = "The old cut", Purpose = "tutorial", Preset = "clean", Status = "archived", StartedAt = DateTime.UtcNow.AddMinutes(-10), UpdatedAt = DateTime.UtcNow, ArchivedAt = DateTime.UtcNow.AddMinutes(-5) }
            ],
            Assets =
            [
                // Expired and not purged (tenant-a), expired and not purged (tenant-b), already purged, not yet expired: the janitor's list is the first two.
                new Contracts.Model.Composing.AssetDto { Id = ExpiredAssetId, TenantId = Tenant, ProjectId = ProjectId, Kind = "render", Status = "ready", StorageKey = $"{Tenant}/{ProjectId}/render/1", Bytes = 42, CreatedAt = DateTime.UtcNow.AddDays(-3), ExpiresAt = DateTime.UtcNow.AddDays(-1) },
                new Contracts.Model.Composing.AssetDto { Id = "asset://image/dddddddd-0000-4000-8000-000000000002", TenantId = "tenant-b", ProjectId = "bbbbbbbb-0000-4000-8000-000000000009", Kind = "image", Status = "ready", StorageKey = "tenant-b/p/image/2", Bytes = 7, CreatedAt = DateTime.UtcNow.AddDays(-40), ExpiresAt = DateTime.UtcNow.AddDays(-2) },
                new Contracts.Model.Composing.AssetDto { Id = "asset://render/dddddddd-0000-4000-8000-000000000003", TenantId = Tenant, ProjectId = ProjectId, Kind = "render", Status = "ready", StorageKey = "k3", Bytes = 1, CreatedAt = DateTime.UtcNow.AddDays(-5), ExpiresAt = DateTime.UtcNow.AddDays(-4), PurgedAt = DateTime.UtcNow.AddDays(-3) },
                new Contracts.Model.Composing.AssetDto { Id = CardId, TenantId = Tenant, ProjectId = ProjectId, Kind = "clip", Source = "designer", Status = "ready", StorageKey = $"{Tenant}/{ProjectId}/clip/card", Bytes = 161542, DurationSeconds = 5, Width = 1280, Height = 720, CreatedAt = DateTime.UtcNow.AddMinutes(-20), ReadyAt = DateTime.UtcNow.AddMinutes(-19), CardJson = "{\"look\":\"broadside\",\"title\":\"Set up your key\",\"kicker\":\"Synion tutorial\",\"brand\":\"dotQuant\",\"accent\":\"#2563eb\",\"options\":{\"logoPosition\":\"bottom-left\",\"textScale\":1.2}}" },
                new Contracts.Model.Composing.AssetDto { Id = "asset://render/dddddddd-0000-4000-8000-000000000004", TenantId = Tenant, ProjectId = ProjectId, Kind = "render", Status = "ready", StorageKey = "k4", Bytes = 1, CreatedAt = DateTime.UtcNow, ExpiresAt = DateTime.UtcNow.AddDays(29) },
                new Contracts.Model.Composing.AssetDto { Id = FootageId, TenantId = Tenant, ProjectId = ProjectId, Kind = "capture", Status = "ready", StorageKey = $"{Tenant}/{ProjectId}/capture/f", Bytes = 9_000_000, DurationSeconds = 40, Width = 1280, Height = 720, CreatedAt = DateTime.UtcNow.AddMinutes(-25), ReadyAt = DateTime.UtcNow.AddMinutes(-24) },
                new Contracts.Model.Composing.AssetDto { Id = SecondCaptureId, TenantId = Tenant, ProjectId = ProjectId, Kind = "capture", Status = "ready", StorageKey = $"{Tenant}/{ProjectId}/capture/g", Bytes = 6_000_000, DurationSeconds = 20, Width = 1280, Height = 720, CreatedAt = DateTime.UtcNow.AddMinutes(-22), ReadyAt = DateTime.UtcNow.AddMinutes(-21) },
                // The words pass's work list, on tenants of their own so the tenant-scoped reads above are untouched: one
                // render nobody transcribed (the only one it should ask for), one whose .srt Synion wrote from the script,
                // and one of an account that is closed. The last two are billed by the minute and can never be worth it.
                new Contracts.Model.Composing.AssetDto { Id = WordlessRenderId, TenantId = "tenant-c", ProjectId = "cccccccc-0000-4000-8000-00000000000c", Kind = "render", Status = "ready", StorageKey = "tenant-c/p/render/5", Bytes = 11, DurationSeconds = 30, CreatedAt = DateTime.UtcNow.AddDays(-2) },
                // ...and one brought in and measured SILENT when its bytes landed (2026-09-18): nothing to hear, the edge would refuse the ask every run.
                new Contracts.Model.Composing.AssetDto { Id = "asset://render/dddddddd-0000-4000-8000-000000000008", TenantId = "tenant-c", ProjectId = "cccccccc-0000-4000-8000-00000000000c", Kind = "render", Source = "upload", Status = "ready", StorageKey = "tenant-c/p/render/8", Bytes = 14, DurationSeconds = 3, HasAudio = false, CreatedAt = DateTime.UtcNow.AddDays(-2) },
                new Contracts.Model.Composing.AssetDto { Id = "asset://render/dddddddd-0000-4000-8000-000000000006", TenantId = "tenant-c", ProjectId = "cccccccc-0000-4000-8000-00000000000c", Kind = "render", Status = "ready", StorageKey = "tenant-c/p/render/6", Bytes = 12, DurationSeconds = 30, CaptionsBytes = 503, CreatedAt = DateTime.UtcNow.AddDays(-3) },
                new Contracts.Model.Composing.AssetDto { Id = "asset://render/dddddddd-0000-4000-8000-000000000007", TenantId = ClosedTenant, ProjectId = "cccccccc-0000-4000-8000-00000000000d", Kind = "render", Status = "ready", StorageKey = "tenant-z/p/render/7", Bytes = 13, DurationSeconds = 30, CreatedAt = DateTime.UtcNow.AddDays(-4) }
            ],
            Accounts =
            [
                new UserProfile { Id = Tenant, LicenseName = "Beta", Email = "a@example.com", BillingStart = DateTime.UtcNow.AddDays(-2), Applies = DateTime.UtcNow, Hash = "deadbeef", ApiKeyLabel = "claude-desktop", ApiKeyGeneratedAt = DateTime.UtcNow.AddDays(-1), YouTubeChannelId = "UC123", YouTubeChannelTitle = "Acme", YouTubeConnectedAt = DateTime.UtcNow, YouTubeTokenCiphertext = "cipher", ModelProviderKeysJson = "{\"openai\":{\"Ciphertext\":\"cipher-openai\",\"Hint\":\"WXYZ\",\"SetAt\":\"2026-09-13T10:00:00Z\"}}" },
                new UserProfile { Id = "tenant-b", LicenseName = "Beta", Email = "b@example.com", BillingStart = DateTime.UtcNow.AddDays(-9) },
                new UserProfile { Id = ClosedTenant, LicenseName = "Beta", Email = "z@example.com", BillingStart = DateTime.UtcNow.AddDays(-30), ClosedAt = DateTime.UtcNow.AddDays(-1), ClosedReason = "an evaluation, thrown away" }
            ],
            SupportMessages =
            [
                new Contracts.Model.Accounting.SupportMessageDto { Id = "ffffffff-0000-4000-8000-000000000001", DocType = "Feedback", TenantId = Tenant, Email = "a@example.com", Message = "The render opened on the wrong card.", Page = "/tenants/a/projects/p", CreatedAt = DateTime.UtcNow.AddMinutes(-10), ContextJson = "{\"appVersion\":\"ad69e73\",\"look\":\"psycho\"}", TrailJson = "[\"13:59:41 download render\"]" },
                new Contracts.Model.Accounting.SupportMessageDto { Id = "ffffffff-0000-4000-8000-000000000002", DocType = "SupportReply", TenantId = Tenant, Email = "a@example.com", Message = "Choose another card and render again.", SupportAuthorEmail = "ops@synion.io", CreatedAt = DateTime.UtcNow.AddMinutes(-5) },
                new Contracts.Model.Accounting.SupportMessageDto { Id = "ffffffff-0000-4000-8000-000000000003", DocType = "Feedback", TenantId = "tenant-b", Email = "b@example.com", Message = "Another tenant's words.", CreatedAt = DateTime.UtcNow.AddMinutes(-1) }
            ],
            PlatformActivity = new Contracts.Model.Accounting.ActivityDto
            {
                ByType = { ["Project"] = new() { ["active"] = 3, ["archived"] = 1 }, ["Production"] = new() { ["rendered"] = 2 } },
                Totals = { ["UserProfile"] = 2, ["Project"] = 4 },
                Assets = { ["render"] = new() { ["ready"] = 2 } },
                VideoSeconds = 95
            },
            Shares =
            [
                // A live link, a revoked one and one whose time ran out: only the first carries a link.
                new ShareDto { Id = LiveShareId, TenantId = Tenant, ProjectId = ProjectId, Label = "Marta at Acme", CreatedAt = DateTime.UtcNow.AddHours(-1), ExpiresAt = DateTime.UtcNow.AddDays(29) },
                new ShareDto { Id = RevokedShareId, TenantId = Tenant, ProjectId = ProjectId, Status = ShareStatus.Revoked, CreatedAt = DateTime.UtcNow.AddDays(-2), ExpiresAt = DateTime.UtcNow.AddDays(28), RevokedAt = DateTime.UtcNow.AddDays(-1) },
                new ShareDto { Id = ExpiredShareId, TenantId = Tenant, ProjectId = ProjectId, CreatedAt = DateTime.UtcNow.AddDays(-40), ExpiresAt = DateTime.UtcNow.AddDays(-10) },
                new ShareDto { Id = "eeeeeeee-0000-4000-8000-000000000009", TenantId = "tenant-b", ProjectId = "bbbbbbbb-0000-4000-8000-000000000009", CreatedAt = DateTime.UtcNow, ExpiresAt = DateTime.UtcNow.AddDays(30) }
            ],
            Scripts =
            [
                new Contracts.Model.Writing.ScriptDto { Id = "aaaaaaaa-0000-4000-8000-000000000001", TenantId = Tenant, ProjectId = ProjectId, Intent = "show sign-in", Status = "ready", CreatedAt = DateTime.UtcNow.AddMinutes(-10), UpdatedAt = DateTime.UtcNow, Scenes = [new Contracts.Model.Writing.SceneDto { Index = 0, Title = "Open", InMs = 0, OutMs = 4000, Narration = "We open the site.", WordBudget = 10 }] },
                new Contracts.Model.Writing.ScriptDto { Id = "aaaaaaaa-0000-4000-8000-000000000002", TenantId = Tenant, ProjectId = "bbbbbbbb-0000-4000-8000-000000000009", Intent = "another project", Status = "pending", CreatedAt = DateTime.UtcNow.AddMinutes(-5), UpdatedAt = DateTime.UtcNow },
                new Contracts.Model.Writing.ScriptDto { Id = "aaaaaaaa-0000-4000-8000-000000000003", TenantId = "tenant-b", ProjectId = ProjectId, Intent = "tenant-b's", Status = "ready", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow },
                new Contracts.Model.Writing.ScriptDto { Id = ScriptId, TenantId = Tenant, ProjectId = ProjectId, CaptureId = FootageId, Intent = "two recordings", Status = "ready", CreatedAt = DateTime.UtcNow.AddMinutes(-8), UpdatedAt = DateTime.UtcNow, Scenes =
                [
                    new Contracts.Model.Writing.SceneDto { Index = 0, Title = "Sign in", InMs = 0, OutMs = 4000, Narration = "First we sign in.", WordBudget = 10 },
                    new Contracts.Model.Writing.SceneDto { Index = 1, Title = "Expenses", InMs = 0, OutMs = 5000, Narration = "Then we claim an expense.", WordBudget = 12, CaptureId = SecondCaptureId }
                ] }
            ]
        };
        _factory = new BaasServerFactory(reader);
        _anon = _factory.CreateClient();
    }

    [TearDown]
    public void TearDown()
    {
        _anon.Dispose();
        _factory.Dispose();
    }

    private HttpClient TenantClient()
    {
        var c = _factory.CreateClient();
        c.DefaultRequestHeaders.Add(AuthConstants.ApiKeyHeaderName, ApiKey);
        return c;
    }

    private HttpClient PlatformClient()
    {
        var c = _factory.CreateClient();
        c.DefaultRequestHeaders.Add(AuthConstants.ApiKeyHeaderName, PlatformKey);
        return c;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage r) =>
        JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;

    // ── Discovery ─────────────────────────────────────────────────────────────

    [Test]
    public async Task Global_manifest_is_anonymous_and_points_at_the_tenant_manifest()
    {
        var r = await _anon.GetAsync("/.well-known/best");
        Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var best = (await Json(r)).GetProperty("best");
        Assert.That(best.GetProperty("version").GetString(), Is.EqualTo("0.9.16"));
        Assert.That(best.GetProperty("tenants").GetProperty("manifest").GetString(), Does.EndWith("/.well-known/best/{tenantId}"));
        Assert.That(best.GetProperty("services").TryGetProperty("io.synion.studio", out _), Is.True);
        Assert.That(best.GetProperty("authentication").GetProperty("scheme").GetString(), Is.EqualTo("X-Api-Key"));
        Assert.That(best.GetProperty("authentication").TryGetProperty("tokenUrl", out _), Is.True, "dev config enables the token exchange");
        // Not a field of the protocol, so it rides under extensions (BEST 0.9.7) rather than as a root key of its own.
        var docs = best.GetProperty("extensions").GetProperty("io.synion.documentation");
        Assert.That(docs.GetProperty("url").GetString(), Does.EndWith("/docs"), "the documentation is advertised to agents (dev config names it)");
        Assert.That(docs.GetProperty("formats").EnumerateArray().Select(f => f.GetString()), Does.Contain("text/markdown"));
        Assert.That(docs.TryGetProperty("llms", out _), Is.False, "the manifest is the entry: no pointer file beside it (owner, 2026-09-20)");
    }

    [Test]
    public async Task Tenant_manifest_declares_the_four_capabilities_with_resolved_urls()
    {
        var best = (await Json(await _anon.GetAsync($"/.well-known/best/{Tenant}"))).GetProperty("best");
        var names = best.GetProperty("capabilities").EnumerateArray().Select(c => c.GetProperty("name").GetString()).ToArray();
        Assert.That(names, Is.EquivalentTo(new[] { "io.best.agents.commands", "io.best.agents.queries", "io.best.agents.workflows", "io.best.agents.events" }));
        Assert.That(best.GetProperty("services").GetProperty("io.synion.studio").GetProperty("http").GetProperty("endpoint").GetString(),
            Does.EndWith($"/api/best/tenants/{Tenant}"));
    }

    // ── Authentication ────────────────────────────────────────────────────────

    [Test]
    public async Task Catalogue_requires_a_credential()
    {
        var r = await _anon.GetAsync($"/api/best/tenants/{Tenant}/commands");
        Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    [Test]
    public async Task A_tenant_key_cannot_read_another_tenants_surface()
    {
        // The key resolves only inside the tenant partition it was issued for: on another tenant's route
        // it is simply not a credential (401), never a recognised-but-forbidden caller.
        using var c = TenantClient();
        var r = await c.GetAsync("/api/best/tenants/tenant-b/queries");
        Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    [Test]
    public async Task Wrong_key_is_401_not_an_enumeration_oracle()
    {
        using var c = _factory.CreateClient();
        c.DefaultRequestHeaders.Add(AuthConstants.ApiKeyHeaderName, "nope");
        Assert.That((await c.GetAsync($"/api/best/tenants/{Tenant}/queries")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That((await c.GetAsync("/api/best/tenants/no-such-tenant/queries")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    // ── Commands ──────────────────────────────────────────────────────────────

    [Test]
    public async Task Tenant_catalogue_lists_only_allow_listed_tenant_scope_commands_with_impact_and_workflows()
    {
        using var c = TenantClient();
        var commands = (await Json(await c.GetAsync($"/api/best/tenants/{Tenant}/commands"))).GetProperty("commands").EnumerateArray().ToArray();
        var names = commands.Select(x => x.GetProperty("schema").GetString()).ToArray();
        Assert.That(names, Is.EquivalentTo(new[] { "revoke-api-key", "set-voice-profile", "approve-voice-profile", "remove-voice-profile", "set-model-provider-key", "clear-model-provider-key", "set-default-voice", "choose-voice", "preview-voice", "start-project", "set-brand", "start-production", "request-upload", "complete-upload", "adopt-render", "attach-captions", "describe-asset", "submit-script", "import-asset", "archive-project", "archive-production", "rename-project", "rename-production", "record-walkthrough", "rehearse-walkthrough", "choose-footage", "change-music", "drop-music", "attach-asset", "detach-asset", "choose-preset", "set-overlays", "record-brief", "note-decision", "place-card", "remove-card", "choose-script", "choose-narration", "drop-narration", "render-production", "proof-marks", "draft-script", "revise-scene", "narrate-script", "transcribe-asset", "request-session", "drop-session", "design-card", "design-look", "choose-intro", "drop-intro", "publish-to-youtube", "disconnect-youtube", "set-youtube-defaults", "submit-feedback", "remove-asset", "close-account", "share-project", "revoke-share", "share-production", "send-share", "design-storyboard", "write-panels", "draw-panels", "move-panel", "remove-panel", "add-panel", "derive-keyframes", "make-film", "shoot-film", "stop-film", "choose-clips", "cut-film", "share-storyboard", "approve-panels", "approve-storyboard", "comment-panel", "set-feature-setting", "clear-feature-setting", "create-workspace", "accept-invitation", "decline-invitation", "set-default-project", "choose-poster", "request-uploads", "set-transitions", "set-motion" }), "on a person's own route: the commands sent ON a workspace are listed on the workspace's route");
        // The storyboard process manager's (storyboard-pm) two are ON the allow-list (the platform credential sends them) but platform-scope: an agent never sees them.
        Assert.That(names, Does.Not.Contain("check-storyboard-design").And.Not.Contain("abandon-storyboard-design").And.Not.Contain("check-film-shoot").And.Not.Contain("abandon-film-shoot"));
        // The connection itself is the Api host's after the human's consent: platform-scope, off the allow-list, invisible to any agent key.
        Assert.That(names, Does.Not.Contain("connect-youtube"));
        // The account commands are platform-scope AND off the allow-list: invisible to any agent key.
        Assert.That(names, Does.Not.Contain("onboard-individual").And.Not.Contain("generate-api-key"));
        // The janitor's command is ON the allow-list but platform-scope: an agent never sees it.
        Assert.That(names, Does.Not.Contain("purge-asset"));

        var record = commands.Single(x => x.GetProperty("schema").GetString() == "record-walkthrough");
        Assert.That(record.GetProperty("impact").GetProperty("confirmation").GetString(), Is.EqualTo("recommended"));
        // The impact annotation is reserved for what only the human can give (URL + flow, the goal); voice, look and music are inferred and mentioned.
        foreach (var essential in new[] { "record-walkthrough", "draft-script" })
        {
            var entry = commands.First(c => c.GetProperty("schema").GetString() == essential);
            Assert.That(entry.GetProperty("impact").GetProperty("categories")[0].GetString(), Is.EqualTo("financial"), $"{essential}: the agent must confirm the essentials with its human first");
            Assert.That(entry.GetProperty("description").GetString(), Does.Contain("Before sending:").And.Contain("ask"), $"{essential}'s description tells the agent to ask, not guess");
            Assert.That(entry.GetProperty("impact").GetProperty("warning").GetString(), Does.Not.Contain("ask"), $"{essential}'s warning is the person's to read (Synion.Docs#102)");
        }
        foreach (var inferable in new[] { "narrate-script", "render-production" })
            Assert.That(commands.First(c => c.GetProperty("schema").GetString() == inferable).TryGetProperty("impact", out _), Is.False, $"{inferable}: no confirmation stop - the agent infers a default and mentions it");
        Assert.That(record.GetProperty("workflows").EnumerateArray().Select(w => w.GetString()), Does.Contain("io.synion.workflows.record-a-walkthrough"));
        Assert.That(record.GetProperty("dataschema").GetString(), Does.EndWith($"/api/best/tenants/{Tenant}/commands/record-walkthrough/1.0"));
    }

    [Test]
    public async Task Served_schema_document_carries_the_same_impact_and_workflow_links_as_the_catalogue()
    {
        using var c = TenantClient();
        var r = await c.GetAsync($"/api/best/tenants/{Tenant}/commands/record-walkthrough/1.0");
        Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(r.Content.Headers.ContentType!.MediaType, Is.EqualTo("application/schema+json"));
        var doc = await Json(r);
        Assert.That(doc.GetProperty("impact").GetProperty("categories")[0].GetString(), Is.EqualTo("financial"));
        Assert.That(doc.GetProperty("workflows").EnumerateArray().Select(w => w.GetString()), Does.Contain("io.synion.workflows.record-a-walkthrough"));
        Assert.That(doc.GetProperty("commandType").GetString(), Is.EqualTo("RecordWalkthrough"), "the exact envelope type, on the document as on the catalogue entry");
        Assert.That(doc.EnumerateObject().Where(p => p.Name.StartsWith("x-")).Select(p => p.Name), Is.Empty, "the internal dialect stays behind the edge");
    }

    [Test]
    public async Task Platform_only_schema_detail_is_hidden_from_a_tenant_key_but_visible_to_the_platform_key()
    {
        using var t = TenantClient();
        Assert.That((await t.GetAsync($"/api/best/tenants/{Tenant}/commands/generate-api-key/1.0")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        // The platform key sees platform-scope schemas — but generate-api-key is ALSO off this host's
        // allow-list, so even the platform key cannot send it here (the Api host owns that lane).
        using var p = PlatformClient();
        Assert.That((await p.GetAsync($"/api/best/tenants/{Tenant}/commands/generate-api-key/1.0")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    private static StringContent Envelope(string schema, string type, object data, string tenantBase) =>
        new(JsonSerializer.Serialize(new
        {
            specversion = "1.0",
            id = Guid.NewGuid().ToString(),
            source = "urn:test:agent",
            type,
            datacontenttype = "application/json",
            dataschema = $"{tenantBase}/commands/{schema}/1.0",
            data
        }), Encoding.UTF8, "application/json");

    [Test]
    public async Task A_conformant_start_project_is_accepted_normalized_and_echoes_the_correlation_id()
    {
        using var c = TenantClient();
        var id = Guid.NewGuid().ToString();
        var body = Envelope("start-project", "StartProject",
            new { CorrelationId = id, TenantId = Tenant, Name = "Onboarding tutorial — API keys" },
            $"http://localhost/api/best/tenants/{Tenant}");

        var r = await c.PostAsync($"/api/best/tenants/{Tenant}/commands", body);

        Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.Created), await r.Content.ReadAsStringAsync());
        var json = await Json(r);
        Assert.That(json.GetProperty("correlationId").GetString(), Is.EqualTo(id));
        var sent = Services.InMemoryMessageSender.GetAllRequests().Last();
        Assert.That(sent.Source!.ToString(), Is.EqualTo("composer"), "the edge stamps routing from x-source");
        Assert.That(sent.DataSchema!.ToString(), Is.EqualTo("start-project/1.0"), "dataschema is rewritten to the internal dialect");
    }

    [Test]
    public async Task Schema_violations_are_rejected_with_the_BEST_error_envelope()
    {
        using var c = TenantClient();
        var body = Envelope("start-project", "StartProject",
            new { CorrelationId = "not-a-uuid", TenantId = Tenant, Name = "x" },
            $"http://localhost/api/best/tenants/{Tenant}");
        var r = await c.PostAsync($"/api/best/tenants/{Tenant}/commands", body);
        Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That((await Json(r)).GetProperty("error").GetProperty("code").GetString(), Is.EqualTo("INVALID_PAYLOAD"));
    }

    [Test]
    public async Task A_payload_naming_another_tenant_is_forbidden()
    {
        using var c = TenantClient();
        var body = Envelope("start-project", "StartProject",
            new { CorrelationId = Guid.NewGuid().ToString(), TenantId = "tenant-b", Name = "x" },
            $"http://localhost/api/best/tenants/{Tenant}");
        var r = await c.PostAsync($"/api/best/tenants/{Tenant}/commands", body);
        Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
    }

    [Test]
    public async Task Purge_asset_is_refused_for_a_tenant_key_and_accepted_from_the_platform_credential()
    {
        var purge = new { CorrelationId = ProjectId, TenantId = Tenant, AssetId = ExpiredAssetId, StorageKey = $"{Tenant}/{ProjectId}/render/1", Bytes = 42, Reason = "superseded" };

        using var t = TenantClient();
        var refused = await t.PostAsync($"/api/best/tenants/{Tenant}/commands", Envelope("purge-asset", "PurgeAsset", purge, $"http://localhost/api/best/tenants/{Tenant}"));
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), await refused.Content.ReadAsStringAsync());
        Assert.That((await Json(refused)).GetProperty("error").GetProperty("code").GetString(), Is.EqualTo("SCHEMA_NOT_FOUND"), "to a tenant key a platform command does not exist");

        // The Process manager posts on the platform tenant's route (the platform is one more tenant; its credential acts for any).
        using var p = PlatformClient();
        var accepted = await p.PostAsync("/api/best/tenants/platform-001/commands", Envelope("purge-asset", "PurgeAsset", purge, "http://localhost/api/best/tenants/platform-001"));
        Assert.That(accepted.StatusCode, Is.EqualTo(HttpStatusCode.Created), await accepted.Content.ReadAsStringAsync());
        Assert.That((await Json(accepted)).GetProperty("correlationId").GetString(), Is.EqualTo(ProjectId));
        var sent = Services.InMemoryMessageSender.GetAllRequests().Last();
        Assert.That(sent.Source!.ToString(), Is.EqualTo("composer"), "the project is the parent of every asset: the Composer handles the purge");
        Assert.That(sent.DataSchema!.ToString(), Is.EqualTo("purge-asset/1.0"));
    }

    [Test]
    public async Task Every_reason_the_janitor_can_name_is_accepted_by_purge_asset()
    {
        // The expiry pass says archived | superseded; the unused sweep says whatever list-unused-assets answered
        // (Assets.UnusedReasons). The schema's enum is the edge: a reason it does not know fails the whole nightly run.
        using var p = PlatformClient();
        foreach (var reason in new[] { "archived", "superseded" }.Concat(Contracts.Model.Composing.Assets.UnusedReasons))
        {
            var purge = new { CorrelationId = ProjectId, TenantId = Tenant, AssetId = ExpiredAssetId, StorageKey = $"{Tenant}/{ProjectId}/render/1", Bytes = 42, Reason = reason };
            var r = await p.PostAsync("/api/best/tenants/platform-001/commands", Envelope("purge-asset", "PurgeAsset", purge, "http://localhost/api/best/tenants/platform-001"));
            Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.Created), $"{reason}: {await r.Content.ReadAsStringAsync()}");
        }
    }

    // ── Queries ───────────────────────────────────────────────────────────────

    [Test]
    public async Task Query_catalogue_serves_the_studio_reads_and_the_identity_query()
    {
        using var c = TenantClient();
        var queries = (await Json(await c.GetAsync($"/api/best/tenants/{Tenant}/queries"))).GetProperty("queries").EnumerateArray()
            .Select(q => q.GetProperty("schema").GetString()).ToArray();
        Assert.That(queries, Is.EquivalentTo(new[] { "get-tenant-profile", "get-page-context", "list-voice-profiles", "get-sample", "tutorial-wizard", "list-music", "plan-narration", "list-projects", "get-project", "list-productions", "get-production", "list-assets", "get-asset", "get-script", "list-scripts", "get-session", "list-sessions", "list-publications", "get-publication", "get-support-thread", "list-looks", "get-look", "list-storyboard-styles", "list-shares", "get-share", "list-workspaces", "list-workspace-members", "list-invitations", "list-changes", "list-presence" }));
    }

    // ── Sharing a project by link (2026-09-15) ────────────────────────────────

    [Test]
    public async Task Share_project_is_stamped_with_its_expiry_at_the_edge_and_refused_for_a_missing_project_a_bad_ttl_or_a_taken_id()
    {
        using var c = TenantClient();
        var tenantBase = $"http://localhost/api/best/tenants/{Tenant}";
        var shareId = Guid.NewGuid().ToString();
        var before = DateTime.UtcNow;
        var accepted = await c.PostAsync($"/api/best/tenants/{Tenant}/commands", Envelope("share-project", "ShareProject", new { CorrelationId = shareId, TenantId = Tenant, ProjectId, Label = "Marta at Acme", TtlDays = 7 }, tenantBase));
        Assert.That(accepted.StatusCode, Is.EqualTo(HttpStatusCode.Created), await accepted.Content.ReadAsStringAsync());
        var sent = JsonDocument.Parse(Services.InMemoryMessageSender.GetAllRequests().Last().Data!.ToString()!).RootElement;
        Assert.That(sent.GetProperty("TtlDays").GetInt32(), Is.EqualTo(7));
        var expires = DateTime.Parse(sent.GetProperty("ExpiresAt").GetString()!, null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal);
        Assert.That(expires, Is.EqualTo(before.AddDays(7)).Within(TimeSpan.FromMinutes(1)), "the edge stamps the expiry the aggregate, the document and every later token will agree on");
        Assert.That(sent.TryGetProperty("Link", out JsonElement _), Is.False, "nothing secret travels on the command");

        var unknown = await c.PostAsync($"/api/best/tenants/{Tenant}/commands", Envelope("share-project", "ShareProject", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = Tenant, ProjectId = "bbbbbbbb-0000-4000-8000-000000000009" }, tenantBase));
        Assert.That(unknown.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await unknown.Content.ReadAsStringAsync(), Does.Contain("No project"));

        var tooLong = await c.PostAsync($"/api/best/tenants/{Tenant}/commands", Envelope("share-project", "ShareProject", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = Tenant, ProjectId, TtlDays = 400 }, tenantBase));
        Assert.That(tooLong.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));

        var taken = await c.PostAsync($"/api/best/tenants/{Tenant}/commands", Envelope("share-project", "ShareProject", new { CorrelationId = LiveShareId, TenantId = Tenant, ProjectId }, tenantBase));
        Assert.That(taken.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await taken.Content.ReadAsStringAsync(), Does.Contain("already exists"), "a duplicate that answered 201 would be a success the agent cannot tell from a lie");

        var revoked = await c.PostAsync($"/api/best/tenants/{Tenant}/commands", Envelope("revoke-share", "RevokeShare", new { CorrelationId = LiveShareId, TenantId = Tenant }, tenantBase));
        Assert.That(revoked.StatusCode, Is.EqualTo(HttpStatusCode.Created));
    }

    [Test]
    public async Task List_shares_carries_the_link_only_while_live_and_the_link_grants_exactly_that_project()
    {
        using var c = TenantClient();
        var shares = (await Json(await c.GetAsync($"/api/best/tenants/{Tenant}/queries/list-shares?projectId={ProjectId}"))).GetProperty("shares").EnumerateArray().ToArray();
        Assert.That(shares.Select(s => s.GetProperty("id").GetString()), Is.EqualTo(new[] { LiveShareId, RevokedShareId, ExpiredShareId }), "newest first, tenant-b's never shows");
        var byId = shares.ToDictionary(s => s.GetProperty("id").GetString()!);
        Assert.That(byId[LiveShareId].GetProperty("status").GetString(), Is.EqualTo("live"));
        Assert.That(byId[RevokedShareId].GetProperty("status").GetString(), Is.EqualTo("revoked"));
        Assert.That(byId[ExpiredShareId].GetProperty("status").GetString(), Is.EqualTo("expired"), "derived from expiresAt, never stored");
        Assert.That(byId[RevokedShareId].GetProperty("link").ValueKind, Is.EqualTo(JsonValueKind.Null));
        Assert.That(byId[ExpiredShareId].GetProperty("link").ValueKind, Is.EqualTo(JsonValueKind.Null));

        var link = byId[LiveShareId].GetProperty("link").GetString()!;
        Assert.That(link, Does.StartWith("http://localhost:5173/g/gt1."));
        var token = link["http://localhost:5173/g/".Length..];
        Assert.That(Services.GuestAccessToken.TryValidate(token, "dev-share-token-signing-secret-synion", DateTimeOffset.UtcNow, out var grant), Is.True);
        Assert.That((grant.TenantId, grant.ProjectId, grant.ShareId), Is.EqualTo((Tenant, ProjectId, LiveShareId)));

        var one = await Json(await c.GetAsync($"/api/best/tenants/{Tenant}/queries/get-share?shareId={LiveShareId}"));
        Assert.That(one.GetProperty("link").GetString(), Is.EqualTo(link), "the link is the same every time it is read: nothing is stored, nothing is minted twice");
        var live = (await Json(await c.GetAsync($"/api/best/tenants/{Tenant}/queries/list-shares?status=live"))).GetProperty("shares").EnumerateArray().Select(s => s.GetProperty("id").GetString()).ToArray();
        Assert.That(live, Is.EqualTo(new[] { LiveShareId }));

        using var p = PlatformClient();
        var platformQueries = (await Json(await p.GetAsync("/api/best/tenants/platform-001/queries"))).GetProperty("queries").EnumerateArray().Select(q => q.GetProperty("schema").GetString()).ToArray();
        Assert.That(platformQueries, Does.Not.Contain("list-shares").And.Not.Contain("get-share"), "the owner's capability is never on the platform catalogue");

        var commands = (await Json(await c.GetAsync($"/api/best/tenants/{Tenant}/commands"))).GetProperty("commands").EnumerateArray().ToDictionary(x => x.GetProperty("schema").GetString()!);
        Assert.That(commands["share-project"].GetProperty("impact").GetProperty("categories").EnumerateArray().Select(x => x.GetString()), Does.Contain("access"), "minting a capability is the human's call: the annotation says so");
        Assert.That(commands.ContainsKey("revoke-share"), Is.True);
        // Handing over a site is the human's call too (Sudio.Docs#39, decision 5): asked once at request-session; a rehearsal carries no impact.
        Assert.That(commands["request-session"].GetProperty("impact").GetProperty("categories").EnumerateArray().Select(x => x.GetString()), Is.EqualTo(new[] { "access" }));
        Assert.That(commands["request-session"].GetProperty("impact").GetProperty("warning").GetString(), Does.Contain("really click").And.Contain("submits, buys, sends or deletes"));
        Assert.That(commands["rehearse-walkthrough"].TryGetProperty("impact", out _), Is.False, "a rehearsal is free and asks nothing: the question was asked where the site was handed over");
    }

    [Test]
    public async Task Productions_are_listed_per_project_and_read_by_id_with_their_own_page_url()
    {
        using var c = TenantClient();
        var listed = (await Json(await c.GetAsync($"/api/best/tenants/{Tenant}/queries/list-productions?projectId={ProjectId}"))).GetProperty("productions").EnumerateArray().ToArray();
        Assert.That(listed.Select(p => p.GetProperty("id").GetString()), Is.EqualTo(new[] { ProductionId }));
        var one = await Json(await c.GetAsync($"/api/best/tenants/{Tenant}/queries/get-production?productionId={ProductionId}"));
        Assert.That((one.GetProperty("name").GetString(), one.GetProperty("purpose").GetString(), one.GetProperty("preset").GetString(), one.GetProperty("projectId").GetString()), Is.EqualTo(("Getting started", "tutorial", "warm", ProjectId)));
        Assert.That(one.GetProperty("pageUrl").GetString(), Is.EqualTo($"http://localhost:5173/tenants/{Tenant}/projects/{ProjectId}/productions/{ProductionId}"));
        Assert.That(one.GetProperty("revision").GetInt32(), Is.EqualTo(3), "what a render of it would be cut from (2026-09-25)");
        var project = await Json(await c.GetAsync($"/api/best/tenants/{Tenant}/queries/get-project?projectId={ProjectId}"));
        Assert.That(project.GetProperty("accent").GetString(), Is.EqualTo("#2563eb"), "the project carries its brand kit");
        Assert.That(project.GetProperty("status").GetString(), Is.EqualTo("active"), "a platform is active or archived");
        Assert.That(project.TryGetProperty("legacy", out _), Is.False, "no composition of its own, in no shape");
        Assert.That(project.TryGetProperty("footageAssetId", out _), Is.False, "and no composition: that is the production's");
    }

    // get-page-context (2026-10-21, the owner; Sudio.Docs#135): asked on a project's page to rename it, the director found no action there,
    // sent start-project again and asked which project to keep. Every page now says what it offers, each action a command with its inputs.
    [Test]
    public async Task Every_page_says_in_one_read_the_actions_it_offers_now_and_the_workflows_that_fit_it()
    {
        using var c = TenantClient();
        async Task<JsonElement> Page(string query)
        {
            var r = await c.GetAsync($"/api/best/tenants/{Tenant}/queries/get-page-context{query}");
            Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.OK), await r.Content.ReadAsStringAsync());
            return await Json(r);
        }
        static Dictionary<string, JsonElement> Actions(JsonElement page) =>
            page.GetProperty("actions").EnumerateArray().GroupBy(a => a.GetProperty("command").GetString()!).ToDictionary(g => g.Key, g => g.First());
        static string[] Workflows(JsonElement page) => page.GetProperty("workflows").EnumerateArray().Select(w => w.GetProperty("id").GetString()!).ToArray();

        var projects = await Page("");
        Assert.That((projects.GetProperty("view").GetString(), projects.GetProperty("projects").EnumerateArray().Single().GetProperty("name").GetString()), Is.EqualTo(("projects", "Auth walkthrough")));
        Assert.That(Actions(projects).Keys, Is.EqualTo(new[] { "start-project" }));
        Assert.That(Workflows(projects), Does.Contain("io.synion.workflows.start-a-project").And.Contain("io.synion.workflows.take-stock"));
        Assert.That(projects.GetProperty("account").GetProperty("kind").GetString(), Is.EqualTo("own"));

        var project = await Page($"?projectId={ProjectId.ToUpperInvariant()}&tab=renders");
        Assert.That((project.GetProperty("view").GetString(), project.GetProperty("tab").GetString(), project.GetProperty("project").GetProperty("name").GetString()), Is.EqualTo(("project", "renders", "Auth walkthrough")));
        var offered = Actions(project);
        Assert.That(offered["rename-project"].GetProperty("inputs").GetProperty("CorrelationId").GetString(), Is.EqualTo(ProjectId), "the rename the director missed, with the project it is");
        Assert.That(offered["start-production"].GetProperty("inputs").GetProperty("ProjectId").GetString(), Is.EqualTo(ProjectId));
        Assert.That(offered.Keys, Does.Not.Contain("start-project"), "a project's page never starts another project");
        Assert.That(Workflows(project).First(), Is.EqualTo("io.synion.workflows.produce-a-tutorial"));
        Assert.That(project.GetProperty("says").GetString(), Does.Contain("send that action's command").And.Contain("never a question"));

        var production = await Page($"?productionId={ProductionId}");
        Assert.That((production.GetProperty("view").GetString(), production.GetProperty("production").GetProperty("projectId").GetString()), Is.EqualTo(("production", ProjectId)));
        offered = Actions(production);
        Assert.That(offered.Keys, Does.Contain("record-brief").Or.Contain("note-decision"), "the parts' own actions, as get-production says them");
        Assert.That(offered["rename-production"].GetProperty("inputs").GetProperty("CorrelationId").GetString(), Is.EqualTo(ProductionId));
        Assert.That(offered["start-production"].GetProperty("inputs").GetProperty("BasedOn").GetString(), Is.EqualTo(ProductionId), "another like this one");
        Assert.That(Workflows(production), Does.Contain("io.synion.workflows.render-a-video"));
        Assert.That(Actions(await Page($"?productionId={ArchivedProductionId}")), Is.Empty, "an archived video offers nothing");

        var none = await Page("?view=none");
        Assert.That((none.GetProperty("view").ValueKind, none.GetProperty("actions").GetArrayLength()), Is.EqualTo((JsonValueKind.Null, 0)));

        foreach (var wrong in new[] { "?projectId=not-an-id", $"?projectId={ProjectId}&tab=storyboard", "?view=production", "?view=none&tab=renders" })
        {
            var r = await c.GetAsync($"/api/best/tenants/{Tenant}/queries/get-page-context{wrong}");
            Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), wrong);
            Assert.That(await r.Content.ReadAsStringAsync(), Does.Contain("INVALID_PARAMETER").And.Contain("view production with productionId"), wrong);
        }
    }

    [Test]
    public void Every_action_a_page_offers_is_on_the_hosts_allow_list_and_every_workflow_it_names_is_published()
    {
        var policy = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<Contracts.Model.AppSettings>(_factory.Services).BestToolPolicy;
        var published = Api.Baas.Services.BestWorkflowCatalogue.Names(Api.Baas.Services.WorkflowSurface.Tenant, policy.Exposes);
        Assert.That(Services.Queries.PageContextQueries.FittingWorkflows.Where(w => !published.ContainsKey(w)), Is.Empty, "a workflow the host does not publish is never listed");
        Assert.That(Services.Queries.PageContextQueries.OfferedCommands.Where(cmd => !policy.Exposes(cmd)), Is.Empty, "an action the BaaS refuses is never offered");
    }

    /// <summary>
    /// A CUT DRAWN FROM TWO RECORDINGS, through the real pipeline (2026-09-17). The script's second scene names a capture of
    /// its own, the edge checks that recording and copies it into the render, and the Renderer is handed the scene with the
    /// clip it belongs to. Written like the card case above, for the same reason: the edge builds this payload and the
    /// pipeline validates it afterwards, so a field it writes and the schema does not declare fails every render.
    /// </summary>
    [Test]
    public async Task A_script_drawn_from_two_recordings_renders_and_each_scene_carries_its_own()
    {
        using var c = TenantClient();
        var body = Envelope("render-production", "RenderProduction",
            new { CorrelationId = Guid.NewGuid().ToString(), TenantId = Tenant, ProductionId, ProjectId },
            $"http://localhost/api/best/tenants/{Tenant}");
        var response = await c.PostAsync($"/api/best/tenants/{Tenant}/commands", body);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Created), await response.Content.ReadAsStringAsync());

        string payload = Services.InMemoryMessageSender.GetAllRequests().Last().Data!.ToString()!;
        var scenes = JsonDocument.Parse(payload).RootElement.GetProperty("Composition").GetProperty("Scenes").EnumerateArray().ToArray();
        Assert.That(scenes, Has.Length.EqualTo(2));
        Assert.That(scenes[0].TryGetProperty("SourceAssetId", out _), Is.False, "a scene of the production's own footage names no source");
        Assert.That(scenes[1].GetProperty("SourceAssetId").GetString(), Is.EqualTo(SecondCaptureId), "and one of another recording names it, all the way to the Renderer");
        Assert.That(scenes[1].GetProperty("InMs").GetInt32(), Is.EqualTo(0), "its times are offsets into THAT recording, so starting at zero is not an overlap");
    }

    /// <summary>
    /// THE ENRICHED PAYLOAD MUST SURVIVE ITS OWN SCHEMA. The edge copies the production's composition into render-production
    /// and the pipeline validates AFTER that, so a field the enricher writes and the schema does not declare fails the render
    /// - with additionalProperties false, every render of a production carrying a card. That is exactly what shipping
    /// VoiceFromStart did on 2026-09-17: place-card stored it, the enricher copied it, and render-production refused it.
    /// Nothing else covered this, because no test rendered a production that had a card.
    /// </summary>
    [Test]
    public async Task A_production_carrying_a_card_renders_through_the_real_pipeline()
    {
        using var c = TenantClient();
        var render = Guid.NewGuid().ToString();
        var body = Envelope("render-production", "RenderProduction",
            new { CorrelationId = render, TenantId = Tenant, ProductionId, ProjectId },
            $"http://localhost/api/best/tenants/{Tenant}");
        var response = await c.PostAsync($"/api/best/tenants/{Tenant}/commands", body);
        var said = await response.Content.ReadAsStringAsync();
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Created), said);

        // And the card the edge copied went WITH its voice flag, which is the whole point of copying it.
        var sent = Services.InMemoryMessageSender.GetAllRequests().Last();
        string payload = sent.Data!.ToString()!;   // typed: Data is dynamic, and a dynamic chain cannot bind LINQ
        var placements = JsonDocument.Parse(payload).RootElement
            .GetProperty("Composition").GetProperty("Placements").EnumerateArray().ToArray();
        Assert.That(placements, Has.Length.EqualTo(1));
        Assert.That(placements[0].GetProperty("At").GetString(), Is.EqualTo("start"));
        Assert.That(placements[0].GetProperty("VoiceFromStart").GetBoolean(), Is.True, "the opening card carries the voice, all the way to the Renderer");
        Assert.That(JsonDocument.Parse(payload).RootElement.GetProperty("Composition").GetProperty("Revision").GetInt32(), Is.EqualTo(3),
            "the revision the edge stamps survives the schema it is validated against afterwards (2026-09-25)");
    }

    /// <summary>
    /// A render that would repeat the newest one (2026-09-25, a customer's report), through the real pipeline: the edge waits for a
    /// change that may be landing, and when none does the 400 names the render that already is this cut. Nothing is queued.
    /// </summary>
    [Test]
    public async Task A_render_of_a_production_its_newest_render_already_cut_is_refused_and_nothing_is_queued()
    {
        var live = new Contracts.Model.Composing.AssetDto { Id = "asset://render/dddddddd-0000-4000-8000-00000000000a", TenantId = Tenant, ProjectId = ProjectId, ProductionId = ProductionId, Kind = "render", Status = "ready", StorageKey = "k10", Bytes = 1, Revision = 3, CreatedAt = DateTime.UtcNow };
        _factory.Reader.Assets.Add(live);
        try
        {
            using var c = TenantClient();
            var queued = Services.InMemoryMessageSender.GetAllRequests().Count();
            var body = Envelope("render-production", "RenderProduction",
                new { CorrelationId = Guid.NewGuid().ToString(), TenantId = Tenant, ProductionId, ProjectId },
                $"http://localhost/api/best/tenants/{Tenant}");
            var response = await c.PostAsync($"/api/best/tenants/{Tenant}/commands", body);
            var said = await response.Content.ReadAsStringAsync();
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), said);
            Assert.That(said, Does.Contain("COMPOSITION_UNCHANGED").And.Contain(live.Id));
            Assert.That(Services.InMemoryMessageSender.GetAllRequests().Count(), Is.EqualTo(queued), "refused at the edge, never queued");
        }
        finally
        {
            _factory.Reader.Assets.Remove(live);
        }
    }

    /// <summary>
    /// The edge waits for what it forwarded, through the real pipeline: a composition command
    /// accepted here raises the revision expected of the production, and a render-production that follows at once is cut from
    /// the revision that lands, even though the production had moved past every render already.
    /// </summary>
    [Test]
    public async Task A_render_sent_right_after_a_change_this_edge_forwarded_waits_for_it_and_cuts_it()
    {
        var production = _factory.Reader.Productions.First(p => p.Id == ProductionId);
        var earlier = new Contracts.Model.Composing.AssetDto { Id = "asset://render/dddddddd-0000-4000-8000-00000000000b", TenantId = Tenant, ProjectId = ProjectId, ProductionId = ProductionId, Kind = "render", Status = "ready", StorageKey = "k11", Bytes = 1, Revision = 2, CreatedAt = DateTime.UtcNow };
        _factory.Reader.Assets.Add(earlier);
        var reads = 0;
        try
        {
            using var c = TenantClient();
            var change = await c.PostAsync($"/api/best/tenants/{Tenant}/commands", Envelope("set-overlays", "SetOverlays",
                new { CorrelationId = ProductionId, TenantId = Tenant, Captions = true }, $"http://localhost/api/best/tenants/{Tenant}"));
            Assert.That(change.StatusCode, Is.EqualTo(HttpStatusCode.Created), await change.Content.ReadAsStringAsync());
            // The fold lands on the third read of the production, the way the projector does a moment behind the bus.
            _factory.Reader.OnProductionRead = () => { if (++reads == 3) production.Revision = 4; };
            var response = await c.PostAsync($"/api/best/tenants/{Tenant}/commands", Envelope("render-production", "RenderProduction",
                new { CorrelationId = Guid.NewGuid().ToString(), TenantId = Tenant, ProductionId, ProjectId }, $"http://localhost/api/best/tenants/{Tenant}"));
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Created), await response.Content.ReadAsStringAsync());
            var sent = JsonDocument.Parse(Services.InMemoryMessageSender.GetAllRequests().Last().Data!.ToString()!).RootElement;
            Assert.That(sent.GetProperty("Composition").GetProperty("Revision").GetInt32(), Is.EqualTo(4), "cut from the change that landed while it waited");
            Assert.That(reads, Is.GreaterThanOrEqualTo(3));
        }
        finally
        {
            _factory.Reader.OnProductionRead = null;
            production.Revision = 3;
            _factory.Reader.Assets.Remove(earlier);
        }
    }

    /// <summary>
    /// A video closed with archive-production leaves the list. The default is the work still in play, so an agent that
    /// archives something stops being handed it back; the closed ones are still readable, by asking for them.
    /// </summary>
    [Test]
    public async Task An_archived_production_leaves_the_default_list_and_is_read_back_by_asking()
    {
        using var c = TenantClient();
        async Task<string[]> Listed(string query) =>
            (await Json(await c.GetAsync($"/api/best/tenants/{Tenant}/queries/list-productions{query}")))
            .GetProperty("productions").EnumerateArray().Select(p => p.GetProperty("id").GetString()!).ToArray();

        Assert.That(await Listed($"?projectId={ProjectId}"), Is.EqualTo(new[] { ProductionId }), "omitted status = open: the archived one is not there");
        Assert.That(await Listed(""), Is.EqualTo(new[] { ProductionId }), "and across the tenant's projects too");
        Assert.That(await Listed("?status=open"), Is.EqualTo(new[] { ProductionId }), "open says the same thing out loud");
        Assert.That(await Listed("?status=archived"), Is.EqualTo(new[] { ArchivedProductionId }), "the closed ones on their own");
        Assert.That(await Listed("?status=all"), Is.EquivalentTo(new[] { ProductionId, ArchivedProductionId }), "all is how a caller gets what the old default gave");

        // get-production never hid it: a link to a closed video still reads.
        var one = await Json(await c.GetAsync($"/api/best/tenants/{Tenant}/queries/get-production?productionId={ArchivedProductionId}"));
        Assert.That(one.GetProperty("status").GetString(), Is.EqualTo("archived"));

        var bad = await c.GetAsync($"/api/best/tenants/{Tenant}/queries/list-productions?status=closed");
        Assert.That(await bad.Content.ReadAsStringAsync(), Does.Contain("all"), "the refusal names every value it takes, the new one included");
    }

    [Test]
    public async Task Get_project_carries_the_page_url_a_human_can_open()
    {
        using var c = TenantClient();
        var json = await Json(await c.GetAsync($"/api/best/tenants/{Tenant}/queries/get-project?projectId={ProjectId}"));
        Assert.That(json.GetProperty("name").GetString(), Is.EqualTo("Auth walkthrough"));
        Assert.That(json.GetProperty("pageUrl").GetString(), Is.EqualTo($"http://localhost:5173/tenants/{Tenant}/projects/{ProjectId}"));
    }

    [Test]
    public async Task List_scripts_is_tenant_scoped_and_narrows_to_one_project()
    {
        using var c = TenantClient();
        var all = (await Json(await c.GetAsync($"/api/best/tenants/{Tenant}/queries/list-scripts"))).GetProperty("scripts").EnumerateArray().ToArray();
        Assert.That(all.Select(s => s.GetProperty("id").GetString()), Is.EqualTo(new[] { "aaaaaaaa-0000-4000-8000-000000000002", ScriptId, "aaaaaaaa-0000-4000-8000-000000000001" }), "newest first, tenant-b's never shows");

        var ofProject = (await Json(await c.GetAsync($"/api/best/tenants/{Tenant}/queries/list-scripts?projectId={ProjectId}"))).GetProperty("scripts").EnumerateArray().ToArray();
        Assert.That(ofProject, Has.Length.EqualTo(2), "this project's two: the one-recording script and the two-recording one");
        var one = ofProject.Single(s => s.GetProperty("id").GetString() == "aaaaaaaa-0000-4000-8000-000000000001");
        Assert.That(one.GetProperty("scenes")[0].GetProperty("narration").GetString(), Is.EqualTo("We open the site."));
        Assert.That(one.GetProperty("characters").GetInt32(), Is.EqualTo("We open the site.".Length), "what a narration converts, said before it is asked for");
        Assert.That(one.GetProperty("scenes")[0].GetProperty("characters").GetInt32(), Is.EqualTo("We open the site.".Length));

        var bad = await c.GetAsync($"/api/best/tenants/{Tenant}/queries/list-scripts?projectId=not-a-uuid");
        Assert.That(bad.StatusCode, Is.EqualTo(System.Net.HttpStatusCode.BadRequest));
    }

    [Test]
    public async Task Get_tenant_profile_answers_who_am_I_without_the_key()
    {
        using var c = TenantClient();
        var json = await Json(await c.GetAsync($"/api/best/tenants/{Tenant}/queries/get-tenant-profile"));
        Assert.That(json.GetProperty("tenantId").GetString(), Is.EqualTo(Tenant));
        Assert.That(json.GetProperty("license").GetString(), Is.EqualTo("Beta"));
        Assert.That(json.GetProperty("hasApiKey").GetBoolean(), Is.True);
        Assert.That(json.TryGetProperty("hash", out _), Is.False, "the key hash never leaves the store");
        Assert.That(json.TryGetProperty("quota", out _), Is.False, "the legacy generation quota is gone with its lane");
    }

    [Test]
    public async Task A_tenant_supplied_tenantId_parameter_cannot_repoint_a_query()
    {
        using var c = TenantClient();
        var all = (await Json(await c.GetAsync($"/api/best/tenants/{Tenant}/queries/list-scripts?tenantId=tenant-b"))).GetProperty("scripts").EnumerateArray().ToArray();
        Assert.That(all.Select(s => s.GetProperty("id").GetString()), Does.Not.Contain("aaaaaaaa-0000-4000-8000-000000000003"), "tenant-b's script never shows");
        Assert.That(all, Is.Not.Empty);
    }

    [Test]
    public async Task Platform_tenant_serves_its_catalogue_to_the_platform_key_only()
    {
        using var p = PlatformClient();
        var r = await p.GetAsync("/api/best/tenants/platform-001/queries");
        Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That((await Json(r)).GetProperty("queries").EnumerateArray().Select(q => q.GetProperty("schema").GetString()),
            Is.EquivalentTo(new[] { "list-expired-assets", "list-unused-assets", "list-renders-without-words", "list-renders-without-poster", "list-storyboards-in-design", "list-productions-in-flow", "list-films-in-shooting", "list-accounts", "platform-activity", "list-feedbacks", "list-open-support-threads", "get-account-support-thread", "list-admin-registrations", "list-administrators", "list-unsent-invitations", "get-account-profile", "get-account-registrations" }),
            "the cross-tenant reads: the janitor's work lists, the storyboard process manager's, and the admin lane's reads");

        using var t = TenantClient();
        Assert.That((await t.GetAsync("/api/best/tenants/platform-001/queries")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized),
            "a tenant key is no credential on the platform tenant's route");
        Assert.That((await t.GetAsync($"/api/best/tenants/{Tenant}/queries/list-expired-assets")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound),
            "the platform read is not on a tenant's catalogue");
    }

    [Test]
    public async Task List_expired_assets_spans_tenants_and_skips_purged_and_unexpired_assets()
    {
        using var p = PlatformClient();
        var r = await p.GetAsync("/api/best/tenants/platform-001/queries/list-expired-assets");
        Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.OK), await r.Content.ReadAsStringAsync());
        var assets = (await Json(r)).GetProperty("assets").EnumerateArray().ToArray();
        Assert.That(assets.Select(a => a.GetProperty("assetId").GetString()), Is.EqualTo(new[] { "asset://image/dddddddd-0000-4000-8000-000000000002", ExpiredAssetId }), "oldest expiry first, both tenants, no purged, no unexpired");
        var mine = assets[1];
        Assert.That(mine.GetProperty("tenantId").GetString(), Is.EqualTo(Tenant));
        Assert.That(mine.GetProperty("projectId").GetString(), Is.EqualTo(ProjectId));
        Assert.That(mine.GetProperty("storageKey").GetString(), Is.EqualTo($"{Tenant}/{ProjectId}/render/1"), "what purge-asset needs: the key travels to the platform, never to an agent");
        Assert.That(mine.GetProperty("bytes").GetInt64(), Is.EqualTo(42));

        // A cut-off before every expiry lists nothing; a bad one is refused.
        var none = await Json(await p.GetAsync("/api/best/tenants/platform-001/queries/list-expired-assets?asOf=2000-01-01T00:00:00Z"));
        Assert.That(none.GetProperty("assets").GetArrayLength(), Is.EqualTo(0));
        Assert.That((await p.GetAsync("/api/best/tenants/platform-001/queries/list-expired-assets?asOf=yesterday")).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
    }

    [Test]
    public async Task List_renders_without_words_leaves_out_what_could_never_be_worth_asking_for()
    {
        // The janitor asks for what this returns and asks AGAIN on the next run, and every ask is billed by the audio
        // minute — so a row it can never act on, or should never act on, is not one wasted call but one an hour.
        using var p = PlatformClient();
        var r = await p.GetAsync("/api/best/tenants/platform-001/queries/list-renders-without-words");
        Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.OK), await r.Content.ReadAsStringAsync());
        var renders = (await Json(r)).GetProperty("renders").EnumerateArray().ToArray();

        Assert.That(renders.Select(x => x.GetProperty("assetId").GetString()), Is.EqualTo(new[] { "asset://render/dddddddd-0000-4000-8000-000000000006", WordlessRenderId }),
            "oldest first: the captioned render (its words are READ off the .srt, free, since 2026-09-18) and the one nobody transcribed; the closed account's nobody is left to read, the silent one has nothing to hear and nothing written, and every other render carries an expiry");
        Assert.That(renders[0].GetProperty("tenantId").GetString(), Is.EqualTo("tenant-c"),
            "the row's OWN tenant: the janitor sends transcribe-asset on this tenant's route, and the edge reads that tenant's documents to enrich it");
        Assert.That(renders[0].GetProperty("projectId").GetString(), Is.EqualTo("cccccccc-0000-4000-8000-00000000000c"));

        using var t = TenantClient();
        Assert.That((await t.GetAsync($"/api/best/tenants/{Tenant}/queries/list-renders-without-words")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound),
            "a cross-tenant work list is not on a tenant's catalogue");
    }

    [Test]
    public async Task List_accounts_is_platform_only_and_never_carries_a_secret()
    {
        using var p = PlatformClient();
        var r = await p.GetAsync("/api/best/tenants/platform-001/queries/list-accounts");
        Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.OK), await r.Content.ReadAsStringAsync());
        var body = await r.Content.ReadAsStringAsync();
        Assert.That(body, Does.Not.Contain("deadbeef"), "the API key hash never leaves the store");
        Assert.That(body, Does.Not.Contain("cipher"), "the YouTube refresh token never leaves the store");

        var accounts = JsonDocument.Parse(body).RootElement.GetProperty("accounts").EnumerateArray().ToArray();
        Assert.That(accounts.Select(a => a.GetProperty("tenantId").GetString()), Is.EqualTo(new[] { Tenant, "tenant-b" }), "newest account first");
        var first = accounts[0];
        Assert.That(first.GetProperty("email").GetString(), Is.EqualTo("a@example.com"));
        Assert.That(first.GetProperty("license").GetString(), Is.EqualTo("Beta"));
        Assert.That(first.GetProperty("hasApiKey").GetBoolean(), Is.True);
        Assert.That(first.GetProperty("apiKeyLabel").GetString(), Is.EqualTo("claude-desktop"));
        Assert.That(first.GetProperty("youTubeConnected").GetBoolean(), Is.True);
        Assert.That(first.GetProperty("youTubeChannelTitle").GetString(), Is.EqualTo("Acme"));
        Assert.That(accounts[1].GetProperty("hasApiKey").GetBoolean(), Is.False);
        Assert.That(accounts[1].GetProperty("apiKeyLabel").ValueKind, Is.EqualTo(JsonValueKind.Null));

        using var t = TenantClient();
        Assert.That((await t.GetAsync($"/api/best/tenants/{Tenant}/queries/list-accounts")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound),
            "every account of the platform is not a tenant's business");
    }

    [Test]
    public async Task Platform_activity_counts_the_whole_studio()
    {
        using var p = PlatformClient();
        var r = await p.GetAsync("/api/best/tenants/platform-001/queries/platform-activity");
        Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.OK), await r.Content.ReadAsStringAsync());
        var body = await Json(r);
        Assert.That(body.GetProperty("accounts").GetInt64(), Is.EqualTo(2));
        var activity = body.GetProperty("activity");
        Assert.That(activity.GetProperty("projects").GetProperty("active").GetInt64(), Is.EqualTo(3));
        Assert.That(activity.GetProperty("projects").GetProperty("archived").GetInt64(), Is.EqualTo(1));
        Assert.That(activity.GetProperty("productions").GetProperty("rendered").GetInt64(), Is.EqualTo(2));
        Assert.That(activity.GetProperty("renders").GetProperty("videoSeconds").GetInt64(), Is.EqualTo(95));

        using var t = TenantClient();
        Assert.That((await t.GetAsync($"/api/best/tenants/{Tenant}/queries/platform-activity")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    [Test]
    public async Task A_tenant_reads_its_own_support_thread_and_nobody_elses()
    {
        using var c = TenantClient();
        var r = await c.GetAsync($"/api/best/tenants/{Tenant}/queries/get-support-thread");
        Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.OK), await r.Content.ReadAsStringAsync());
        var body = await Json(r);
        var messages = body.GetProperty("messages").EnumerateArray().ToArray();
        Assert.That(messages.Select(m => m.GetProperty("author").GetString()), Is.EqualTo(new[] { "user", "support" }), "oldest first, both voices");
        Assert.That(messages[0].GetProperty("message").GetString(), Is.EqualTo("The render opened on the wrong card."));
        Assert.That(messages[1].GetProperty("message").GetString(), Is.EqualTo("Choose another card and render again."));
        Assert.That(body.GetProperty("lastAuthor").GetString(), Is.EqualTo("support"), "there is an answer to read");
        var raw = await r.Content.ReadAsStringAsync();
        Assert.That(raw, Does.Not.Contain("ops@synion.io"), "who on our side wrote it is internal: the person is answered by Sudio");
        Assert.That(raw, Does.Not.Contain("Another tenant's words"), "a thread never leaves its tenant");
    }

    [Test]
    public async Task The_inbox_is_platform_only_and_carries_the_context_that_came_with_the_message()
    {
        using var p = PlatformClient();
        var r = await p.GetAsync("/api/best/tenants/platform-001/queries/list-feedbacks");
        Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.OK), await r.Content.ReadAsStringAsync());
        var feedbacks = (await Json(r)).GetProperty("feedbacks").EnumerateArray().ToArray();
        Assert.That(feedbacks.Select(f => f.GetProperty("tenantId").GetString()), Is.EqualTo(new[] { "tenant-b", Tenant }), "every tenant's, newest first");
        Assert.That(feedbacks.Select(f => f.GetProperty("id").GetString()), Does.Not.Contain("ffffffff-0000-4000-8000-000000000002"), "our own replies are not inbox items");
        var mine = feedbacks[1];
        Assert.That(mine.GetProperty("context").GetProperty("appVersion").GetString(), Is.EqualTo("ad69e73"), "which build they were on");
        Assert.That(mine.GetProperty("context").GetProperty("look").GetString(), Is.EqualTo("psycho"));
        Assert.That(mine.GetProperty("trail").EnumerateArray().Single().GetString(), Is.EqualTo("13:59:41 download render"), "what they did just before");
        Assert.That(mine.GetProperty("page").GetString(), Is.EqualTo("/tenants/a/projects/p"));

        using var t = TenantClient();
        Assert.That((await t.GetAsync($"/api/best/tenants/{Tenant}/queries/list-feedbacks")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound),
            "everyone's feedback is not a tenant's business");
    }

    [Test]
    public async Task Submit_feedback_is_a_tenant_command_and_a_reply_is_the_platforms()
    {
        using var c = TenantClient();
        var schemas = (await Json(await c.GetAsync($"/api/best/tenants/{Tenant}/commands"))).GetProperty("commands").EnumerateArray()
            .Select(x => x.GetProperty("schema").GetString()).ToArray();
        Assert.That(schemas, Does.Contain("submit-feedback"), "an agent may tell us something too");
        Assert.That(schemas, Does.Not.Contain("post-support-reply"), "nobody answers themselves");

        var feedback = new { FeedbackId = Guid.NewGuid().ToString(), TenantId = Tenant, Message = "The card came out lowercase.", Page = "/tenants/a/projects/p", Context = new { look = "psycho" }, Trail = new[] { "10:01:02 download render" } };
        var accepted = await c.PostAsync($"/api/best/tenants/{Tenant}/commands", Envelope("submit-feedback", "SubmitFeedback", feedback, $"http://localhost/api/best/tenants/{Tenant}"));
        Assert.That(accepted.StatusCode, Is.EqualTo(HttpStatusCode.Created), await accepted.Content.ReadAsStringAsync());
        var sent = Services.InMemoryMessageSender.GetAllRequests().Last();
        Assert.That(sent.Source!.ToString(), Is.EqualTo("accounting"), "the account owns its support thread");
        Assert.That(sent.DataSchema!.ToString(), Is.EqualTo("submit-feedback/1.0"));

        var reply = new { ReplyId = Guid.NewGuid().ToString(), TenantId = Tenant, Message = "Fixed in the next build.", AuthorEmail = "ops@synion.io" };
        var refused = await c.PostAsync($"/api/best/tenants/{Tenant}/commands", Envelope("post-support-reply", "PostSupportReply", reply, $"http://localhost/api/best/tenants/{Tenant}"));
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "a tenant key cannot post a reply, not even to itself");

        using var p = PlatformClient();
        var posted = await p.PostAsync($"/api/best/tenants/{Tenant}/commands", Envelope("post-support-reply", "PostSupportReply", reply, $"http://localhost/api/best/tenants/{Tenant}"));
        Assert.That(posted.StatusCode, Is.EqualTo(HttpStatusCode.Created), await posted.Content.ReadAsStringAsync());
        Assert.That(Services.InMemoryMessageSender.GetAllRequests().Last().DataSchema!.ToString(), Is.EqualTo("post-support-reply/1.0"));
    }

    [Test]
    public async Task Every_capability_an_agent_has_is_reachable_from_a_recipe()
    {
        // The catalogue tells an agent WHAT it can do; the recipes tell it WHEN and IN WHAT ORDER. A capability in no
        // recipe is one an agent finds only by reading all 31 schemas and inferring the choreography itself — which is
        // how list-productions, list-scripts, list-publications and list-sessions sat unreachable until 2026-09-11:
        // there was no recipe for coming back to an account, so every recipe started something new.
        using var c = TenantClient();
        var commands = (await Json(await c.GetAsync($"/api/best/tenants/{Tenant}/commands"))).GetProperty("commands")
            .EnumerateArray().Select(x => x.GetProperty("schema").GetString()!).ToHashSet();
        var queries = (await Json(await c.GetAsync($"/api/best/tenants/{Tenant}/queries"))).GetProperty("queries")
            .EnumerateArray().Select(x => x.GetProperty("schema").GetString()!).ToHashSet();

        var index = (await Json(await c.GetAsync($"/api/best/tenants/{Tenant}/workflows"))).GetProperty("workflows").EnumerateArray().ToArray();
        var inRecipes = new HashSet<string>();
        foreach (var w in index)
        {
            var recipe = await Json(await c.GetAsync($"/api/best/tenants/{Tenant}/workflows/{w.GetProperty("id").GetString()}"));
            foreach (var step in recipe.GetProperty("steps").EnumerateArray())
            {
                var parts = step.GetProperty("dataschema").GetString()!.Split('/');
                if (parts.Length >= 2) inRecipes.Add(parts[^2]);
            }
        }

        // The only capabilities allowed to be unreachable, each for a stated reason. Shrink this list; never grow it
        // without one.
        string[] byDesign =
        [
            "revoke-api-key",                       // the account's own switch: the person's business, not a step in making a video
            // NOTE: share-project, revoke-share, list-shares and get-share are reached from share-a-project (2026-09-15).
            "submit-feedback", "get-support-thread"  // the support lane: reached from the app, not from a recipe
        ];
        Assert.That(commands.Except(inRecipes).Except(byDesign), Is.Empty, "a command no recipe reaches is one an agent has to infer the use of");
        Assert.That(queries.Except(inRecipes).Except(byDesign), Is.Empty, "a query no recipe reaches is state an agent never learns to read");

        // And the two recipes that closed it read down the tree, and end somewhere useful.
        var stock = await Json(await c.GetAsync($"/api/best/tenants/{Tenant}/workflows/io.synion.workflows.take-stock"));
        Assert.That(stock.GetProperty("steps").EnumerateArray().All(x => x.GetProperty("kind").GetString() == "query"), Is.True,
            "taking stock changes nothing: every step is a read, so it is safe to run on an account you did not set up");
        var card = await Json(await c.GetAsync($"/api/best/tenants/{Tenant}/workflows/io.synion.workflows.design-an-intro-card"));
        var steps = card.GetProperty("steps").EnumerateArray().Select(x => x.GetProperty("dataschema").GetString()!.Split('/')[^2]).ToArray();
        Assert.That(steps.First(), Is.EqualTo("list-looks"), "an agent chooses a look before it designs with one");
        Assert.That(steps.Last(), Is.EqualTo("choose-intro"), "and a card nobody chose is a card nobody sees");
    }

    [Test]
    public async Task The_looks_are_discoverable_with_a_preview_of_each()
    {
        using var c = TenantClient();
        var r = await c.GetAsync($"/api/best/tenants/{Tenant}/queries/list-looks");
        Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.OK), await r.Content.ReadAsStringAsync());
        var looks = (await Json(r)).GetProperty("looks").EnumerateArray().ToArray();
        Assert.That(looks.Select(l => l.GetProperty("look").GetString()), Is.EqualTo(new[] { "broadside", "capsule", "cartesian", "spotlight" }));
        foreach (var l in looks)
        {
            Assert.That(l.GetProperty("suitedTo").GetString(), Is.Not.Empty, "a look an agent cannot place is a look it will not choose");
            Assert.That(l.GetProperty("previewUrl").GetString(), Does.EndWith($"/looks/{l.GetProperty("look").GetString()}.png"));
        }

        // Every look the catalogue offers must be a value design-card actually accepts.
        var schema = await (await c.GetAsync($"/api/best/tenants/{Tenant}/commands/design-card/1.0")).Content.ReadAsStringAsync();
        foreach (var l in looks) Assert.That(schema, Does.Contain($"\"{l.GetProperty("look").GetString()}\""), "the catalogue and the schema enum must not drift");

        // …and so must every adjustment it says can be made, with the look's own decisions named beside them.
        foreach (var l in looks) Assert.That(l.GetProperty("own").GetString(), Is.Not.Empty, "an agent cannot override a decision nobody told it about");
        var adjustments = (await Json(r)).GetProperty("adjustments").EnumerateArray().Select(a => a.GetProperty("option").GetString()!).ToArray();
        Assert.That(adjustments, Is.EqualTo(new[] { "logoPosition", "logoScale", "textAlign", "textScale", "durationSeconds" }));
        var options = System.Text.Json.JsonDocument.Parse(schema).RootElement.GetProperty("properties").GetProperty("Options").GetProperty("properties");
        foreach (var a in adjustments)
            Assert.That(options.TryGetProperty(char.ToUpperInvariant(a[0]) + a[1..], out System.Text.Json.JsonElement _), Is.True, $"the catalogue offers '{a}' so design-card must take it");
    }

    [Test]
    public async Task An_adjustment_outside_the_vocabulary_is_refused_at_the_edge()
    {
        using var c = TenantClient();
        var bad = new { CorrelationId = Guid.NewGuid().ToString(), TenantId = Tenant, ProjectId = ProjectId, Title = "Nope", Options = new { LogoPosition = "middle" } };
        var r = await c.PostAsync($"/api/best/tenants/{Tenant}/commands", Envelope("design-card", "DesignCard", bad, $"http://localhost/api/best/tenants/{Tenant}"));
        Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "a corner that does not exist is a mistake worth naming, not a silent fallback");

        var tooLong = new { CorrelationId = Guid.NewGuid().ToString(), TenantId = Tenant, ProjectId = ProjectId, Title = "Nope", Options = new { DurationSeconds = 45 } };
        var r2 = await c.PostAsync($"/api/best/tenants/{Tenant}/commands", Envelope("design-card", "DesignCard", tooLong, $"http://localhost/api/best/tenants/{Tenant}"));
        Assert.That(r2.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "an intro card is an intro card: three to ten seconds");
    }

    [Test]
    public async Task A_card_carries_its_recipe_and_a_variation_copies_what_it_leaves_out()
    {
        using var c = TenantClient();
        var asset = await Json(await c.GetAsync($"/api/best/tenants/{Tenant}/queries/get-asset?assetId={CardId}"));
        var card = asset.GetProperty("card");
        Assert.That((card.GetProperty("look").GetString(), card.GetProperty("title").GetString(), card.GetProperty("accent").GetString()),
            Is.EqualTo(("broadside", "Set up your key", "#2563eb")), "a card that cannot be read cannot be varied");

        // BasedOn: the same card in another look — everything else comes from the card itself.
        var vary = new { CorrelationId = Guid.NewGuid().ToString(), TenantId = Tenant, ProjectId = ProjectId, Look = "spotlight", BasedOn = CardId };
        var accepted = await c.PostAsync($"/api/best/tenants/{Tenant}/commands", Envelope("design-card", "DesignCard", vary, $"http://localhost/api/best/tenants/{Tenant}"));
        Assert.That(accepted.StatusCode, Is.EqualTo(HttpStatusCode.Created), await accepted.Content.ReadAsStringAsync());
        var sent = System.Text.Json.JsonDocument.Parse(Services.InMemoryMessageSender.GetAllRequests().Last().Data!.ToString()!).RootElement;
        Assert.That(sent.GetProperty("Look").GetString(), Is.EqualTo("spotlight"), "the one field I changed");
        Assert.That(sent.GetProperty("Title").GetString(), Is.EqualTo("Set up your key"), "and everything I left out came from the card");
        Assert.That(sent.GetProperty("Accent").GetString(), Is.EqualTo("#2563eb"));
        Assert.That(sent.TryGetProperty("BasedOn", out System.Text.Json.JsonElement _), Is.False, "the component is asked for a card, not for a lineage");
        var copied = sent.GetProperty("Options");
        Assert.That(copied.GetProperty("LogoPosition").GetString(), Is.EqualTo("bottom-left"),
            "the adjustments came along too: 'that card in another look' means THAT card, not the look's defaults");
        Assert.That(copied.GetProperty("TextScale").GetDouble(), Is.EqualTo(1.2));
        Assert.That(copied.TryGetProperty("TextAlign", out System.Text.Json.JsonElement _), Is.False, "and what neither card set stays unset, so the look still decides it");
    }

    [Test]
    public async Task A_variation_overrides_one_adjustment_and_copies_the_others()
    {
        using var c = TenantClient();
        var vary = new
        {
            CorrelationId = Guid.NewGuid().ToString(), TenantId = Tenant, ProjectId = ProjectId, BasedOn = CardId,
            Options = new { LogoPosition = "top-right" }
        };
        var accepted = await c.PostAsync($"/api/best/tenants/{Tenant}/commands", Envelope("design-card", "DesignCard", vary, $"http://localhost/api/best/tenants/{Tenant}"));
        Assert.That(accepted.StatusCode, Is.EqualTo(HttpStatusCode.Created), await accepted.Content.ReadAsStringAsync());
        var sent = System.Text.Json.JsonDocument.Parse(Services.InMemoryMessageSender.GetAllRequests().Last().Data!.ToString()!).RootElement;
        var options = sent.GetProperty("Options");
        Assert.That(options.GetProperty("LogoPosition").GetString(), Is.EqualTo("top-right"), "the one adjustment I changed");
        Assert.That(options.GetProperty("TextScale").GetDouble(), Is.EqualTo(1.2), "the one I did not, copied from the card");
        Assert.That(sent.GetProperty("Look").GetString(), Is.EqualTo("broadside"), "and the recipe itself is untouched");
        Assert.That(sent.GetProperty("Title").GetString(), Is.EqualTo("Set up your key"));
    }

    [Test]
    public async Task Designing_over_an_existing_card_is_refused_with_the_way_to_vary_it()
    {
        using var c = TenantClient();
        var again = new { CorrelationId = CardId.Replace("asset://clip/", ""), TenantId = Tenant, ProjectId = ProjectId, Title = "A better headline" };
        var r = await c.PostAsync($"/api/best/tenants/{Tenant}/commands", Envelope("design-card", "DesignCard", again, $"http://localhost/api/best/tenants/{Tenant}"));
        Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "a 201 that changes nothing is a success an agent cannot tell from a lie");
        Assert.That((await Json(r)).GetProperty("error").GetProperty("message").GetString(), Does.Contain("BasedOn"), "and the refusal names the way to do what they meant");
    }

    // ── Workflows ─────────────────────────────────────────────────────────────

    [Test]
    public async Task Workflow_index_is_shallow_and_a_recipe_links_live_schemas()
    {
        using var c = TenantClient();
        var index = (await Json(await c.GetAsync($"/api/best/tenants/{Tenant}/workflows"))).GetProperty("workflows").EnumerateArray().ToArray();
        Assert.That(index.Select(w => w.GetProperty("id").GetString()), Does.Contain("io.synion.workflows.produce-a-tutorial"));
        Assert.That(index.All(w => !w.TryGetProperty("steps", out _)), Is.True, "the index never carries steps");

        var recipe = await Json(await c.GetAsync($"/api/best/tenants/{Tenant}/workflows/io.synion.workflows.produce-a-tutorial"));
        var first = recipe.GetProperty("steps")[0];
        Assert.That(first.GetProperty("dataschema").GetString(), Does.EndWith($"/api/best/tenants/{Tenant}/queries/get-tenant-profile/1.0"));
    }

    // Nir, 2026-10-05 (Synion.Docs#67): setting up a new project the director asked about the base URL, the logo, a tagline and contact
    // lines, then offered a menu of what to do next. The brand is a detour: set from the site without asking, said in one line, and on.
    [Test]
    public async Task The_brand_is_set_right_after_the_project_without_asking_and_the_director_goes_straight_on()
    {
        using var c = TenantClient();
        async Task<List<(string Schema, bool Optional, string Guidance)>> Steps(string name) =>
            (await Json(await c.GetAsync($"/api/best/tenants/{Tenant}/workflows/io.synion.workflows.{name}"))).GetProperty("steps").EnumerateArray()
                .Select(s => (s.GetProperty("dataschema").GetString()!.Split('/')[^2], s.TryGetProperty("optional", out var o) && o.GetBoolean(), s.GetProperty("guidance").GetString()!)).ToList();
        foreach (var name in new[] { "produce-a-tutorial", "start-a-project" })
        {
            var steps = await Steps(name);
            var project = steps.FindIndex(s => s.Schema == "start-project");
            var brand = steps.FindIndex(s => s.Schema == "set-brand");
            Assert.That(brand, Is.GreaterThan(project).And.GreaterThan(-1), $"{name}: the brand right after the project");
            Assert.That(steps[brand].Optional, Is.False, $"{name}: a step, not a choice (gpt-5-mini skipped it while it was optional)");
            Assert.That(steps[brand].Guidance, Does.Contain("THE BRAND IS A DETOUR, NOT A CONVERSATION").And.Contain("without asking the person anything")
                .And.Contain("in ONE line").And.Contain("can be changed any time").And.Contain("go straight on"), name);
            Assert.That(steps[project].Guidance, Does.Contain("what to do next").And.Contain("our words").And.Contain("(production, capture, library)"), $"{name}: no menu after the project, none of our words");
        }
        var schema = (await Json(await c.GetAsync($"/api/best/tenants/{Tenant}/commands/start-project/1.0"))).GetProperty("description").GetString()!;
        Assert.That(schema.IndexOf("RIGHT AFTER IT", StringComparison.Ordinal), Is.InRange(0, 400), "the rule where the director reads before acting: near the top of start-project");
        Assert.That(schema, Does.Contain("WITHOUT asking the person anything").And.Contain("never a menu of what to do next"));
    }

    // revise-scene's schema promises a refusal on an Action and nothing made it (Synion.Docs#15): the agent got a 201, the ScreenWriter
    // changed nothing, and a render then waited for a revision that never came.
    [Test]
    public async Task Words_a_caption_or_a_voice_on_an_action_scene_are_refused_at_the_edge_and_raise_no_expectation()
    {
        // The class's own script (two recordings) becomes one module: an Explanation and its Action. The production follows it.
        var script = _factory.Reader.Scripts.Single(x => x.Id == ScriptId);
        script.Scenes = [new() { Index = 0, Title = "Export", Narration = "Open the ledger and find Export.", Role = "explanation", Module = "export" }, new() { Index = 1, Title = "Click", Role = "action", Module = "export" }];
        script.ChosenBy = [ProductionId];
        var expectations = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<Services.CompositionExpectations>(_factory.Services);
        using var c = TenantClient();
        Task<HttpResponseMessage> Revise(object data) => c.PostAsync($"/api/best/tenants/{Tenant}/commands", Envelope("revise-scene", "ReviseScene", data, $"http://localhost/api/best/tenants/{Tenant}"));

        foreach (var (field, value, word) in new[] { ("Narration", "Click Export.", "words"), ("Caption", "Export", "caption"), ("Voice", "articulate", "voice"), ("Profile", "brand", "voice") })
        {
            var data = new System.Text.Json.Nodes.JsonObject { ["CorrelationId"] = ScriptId, ["TenantId"] = Tenant, ["SceneIndex"] = 1, [field] = value };
            var r = await Revise(data);
            Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), field);
            Assert.That((await Json(r)).GetProperty("error").GetProperty("message").GetString(),
                Does.Contain("SceneIndex 1 is the Action of module 'export'").And.Contain($"no {word} of its own").And.Contain("Revise its Explanation (SceneIndex 0) instead"), field);
            Assert.That(expectations.Expected(Tenant, ProductionId), Is.Null, $"{field}: a refused command raises no expectation for the render to wait on");
        }

        Assert.That((await Revise(new { CorrelationId = ScriptId, TenantId = Tenant, SceneIndex = 1, Title = "Click Export" })).StatusCode, Is.EqualTo(HttpStatusCode.Created), "an Action's title is its own");
        Assert.That(expectations.Expected(Tenant, ProductionId), Is.Not.Null, "and an accepted revision does raise one");
        expectations.Forget(Tenant, ProductionId);
        Assert.That((await Revise(new { CorrelationId = ScriptId, TenantId = Tenant, SceneIndex = 0, Narration = "Open the ledger, then find Export." })).StatusCode, Is.EqualTo(HttpStatusCode.Created), "the Explanation takes the words");
    }

    // The director once voiced a script, rendered at once and handed over a SILENT video (2026-09-26): the recipe only called
    // choose-narration optional. Both recipes now say the voice reaches a render through it alone.
    [Test]
    public async Task The_recipes_say_the_voice_reaches_a_render_only_through_choose_narration()
    {
        using var c = TenantClient();
        var render = await Json(await c.GetAsync($"/api/best/tenants/{Tenant}/workflows/io.synion.workflows.render-a-video"));
        var choose = render.GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("dataschema").GetString()!.Contains("/commands/choose-narration/"));
        Assert.That(choose.GetProperty("guidance").GetString(), Does.Contain("for a VOICED video").And.Contain("SILENT"));

        var tutorial = await Json(await c.GetAsync($"/api/best/tenants/{Tenant}/workflows/io.synion.workflows.produce-a-tutorial"));
        Assert.That(tutorial.GetProperty("description").GetString(), Does.Contain("The voice reaches the render only through choose-narration"));
    }

    // A step's dataschema is on the surface that serves its recipe, so a query that surface does not answer cannot be a step
    // of it: a recipe that moves to another surface says so in its text.
    [Test]
    public async Task Every_step_of_every_recipe_resolves_on_the_surface_that_serves_it()
    {
        using var tenant = TenantClient();
        foreach (var (client, root) in new[] { (_anon, "/api/best/tenants/public"), (tenant, $"/api/best/tenants/{Tenant}") })
        {
            var index = await Json(await client.GetAsync($"{root}/workflows"));
            foreach (var id in index.GetProperty("workflows").EnumerateArray().Select(w => w.GetProperty("id").GetString()))
            {
                var recipe = await Json(await client.GetAsync($"{root}/workflows/{id}"));
                foreach (var dataschema in recipe.GetProperty("steps").EnumerateArray().Select(s => s.GetProperty("dataschema").GetString()!))
                    Assert.That((await client.GetAsync(dataschema)).StatusCode, Is.EqualTo(HttpStatusCode.OK), $"{id}: {dataschema}");
            }
        }
    }

    // The welcome after a sign-in: what the account has made (the profile's activity), then how to start (get-sample).
    [Test]
    public async Task The_welcome_recipe_is_the_profile_then_the_sample()
    {
        using var c = TenantClient();
        var recipe = await Json(await c.GetAsync($"/api/best/tenants/{Tenant}/workflows/io.synion.workflows.welcome"));
        Assert.That(recipe.GetProperty("description").GetString(), Does.StartWith("RIGHT AFTER A SIGN-IN").And.Contain("tutorial-wizard"));
        var steps = recipe.GetProperty("steps").EnumerateArray().Select(s => s.GetProperty("dataschema").GetString()).ToArray();
        Assert.That(steps, Has.Length.EqualTo(3));
        Assert.That(steps[0], Does.EndWith($"/api/best/tenants/{Tenant}/queries/get-tenant-profile/1.0"));
        Assert.That(steps[1], Does.EndWith($"/api/best/tenants/{Tenant}/queries/get-sample/1.0"));
        Assert.That(steps[2], Does.EndWith($"/api/best/tenants/{Tenant}/queries/tutorial-wizard/1.0"), "the guided start, when they ask for it");
    }

    [Test]
    public async Task Get_sample_suggests_the_one_line_and_the_guided_start()
    {
        using var c = TenantClient();
        var sample = await Json(await c.GetAsync($"/api/best/tenants/{Tenant}/queries/get-sample"));
        Assert.That(sample.GetProperty("suggestion").GetString(), Is.EqualTo("Say 'make a tutorial of <your page>', or tell me if you'd like me to guide you with a few questions."));
        Assert.That(sample.GetProperty("start").GetString(), Is.EqualTo("make a tutorial of <your page>"));
        Assert.That(sample.GetProperty("guided").GetString(), Is.EqualTo("tutorial-wizard"));
    }

    // The guided start: the same six questions, in order, from any assistant - each with its options and the input it fills.
    [Test]
    public async Task The_tutorial_wizard_asks_six_questions_in_order_each_filling_an_input()
    {
        using var c = TenantClient();
        var wizard = await Json(await c.GetAsync($"/api/best/tenants/{Tenant}/queries/tutorial-wizard"));
        var questions = wizard.GetProperty("questions").EnumerateArray().ToArray();
        Assert.That(questions.Select(q => q.GetProperty("id").GetString()), Is.EqualTo(new[] { "project", "page", "steps", "audience", "outcome", "language", "style" }), "the project first (Sudio.Docs#66)");
        Assert.That(questions.All(q => q.GetProperty("ask").GetString()!.EndsWith('?') && q.GetProperty("fills").GetString()!.Length > 0), Is.True, "every question is asked, and fills an input");
        Assert.That(questions[0].GetProperty("options").EnumerateArray().Select(o => o.GetString()).Last(), Is.EqualTo("New project"));
        Assert.That(questions[3].GetProperty("options").EnumerateArray().Select(o => o.GetString()), Does.Contain("developers"));
        Assert.That(questions[5].GetProperty("default").GetString(), Is.EqualTo("English"));
        Assert.That(questions[6].GetProperty("default").GetString(), Is.EqualTo("your choice"));
        Assert.That(wizard.GetProperty("how").GetString(), Does.Contain("ONE AT A TIME"));
        Assert.That(wizard.GetProperty("then").GetString(), Does.Contain("io.synion.workflows.produce-a-tutorial"));
    }

    [Test]
    public async Task A_query_asked_for_as_a_workflow_is_refused_with_where_to_read_it()
    {
        // gpt-5-mini, 2026-10-15: asked to read tutorial-wizard, the director asked for the WORKFLOW io.synion.workflows.tutorial-wizard.
        using var c = TenantClient();
        var r = await c.GetAsync($"/api/best/tenants/{Tenant}/workflows/io.synion.workflows.tutorial-wizard");
        Assert.That(r.StatusCode, Is.EqualTo(System.Net.HttpStatusCode.NotFound));
        var message = (await Json(r)).GetProperty("error").GetProperty("message").GetString();
        Assert.That(message, Does.Contain("tutorial-wizard is a QUERY").And.Contain($"/queries/tutorial-wizard"));
        var none = await Json(await c.GetAsync($"/api/best/tenants/{Tenant}/workflows/io.synion.workflows.nothing-of-the-kind"));
        Assert.That(none.GetProperty("error").GetProperty("message").GetString(), Does.Contain("GET /workflows lists the published ids"));
    }

    [Test]
    public async Task The_tutorial_recipe_points_a_person_who_asks_to_be_guided_at_the_wizard()
    {
        using var c = TenantClient();
        var description = (await Json(await c.GetAsync($"/api/best/tenants/{Tenant}/workflows/io.synion.workflows.produce-a-tutorial")))
            .GetProperty("description").GetString()!;
        Assert.That(description, Does.Contain(global::Api.Baas.Services.BestWorkflowCatalogue.Guided));
        Assert.That(description.IndexOf("THE BRIEF COMES FIRST", StringComparison.Ordinal), Is.EqualTo(0), "the brief rule still opens the recipe");
    }

    // ── Token exchange (0.9.8) ────────────────────────────────────────────────

    /// <summary>A platform command sent with a tenant key reads as no command at all (2026-10-16, Sudio.Docs#119): the same 404 an invented one gets, so names cannot be probed.</summary>
    [Test]
    public async Task A_platform_command_and_an_invented_one_are_refused_alike_to_a_tenant()
    {
        using var c = TenantClient();
        async Task<(HttpStatusCode, string?)> Send(string schema)
        {
            var r = await c.PostAsync($"/api/best/tenants/{Tenant}/commands",
                Envelope(schema, "PurgeAsset", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = Tenant }, $"http://localhost/api/best/tenants/{Tenant}"));
            return (r.StatusCode, (await Json(r)).GetProperty("error").GetProperty("code").GetString());
        }
        Assert.That(await Send("purge-asset"), Is.EqualTo((HttpStatusCode.NotFound, "SCHEMA_NOT_FOUND")));
        Assert.That(await Send("purge-assets-now"), Is.EqualTo((HttpStatusCode.NotFound, "SCHEMA_NOT_FOUND")));
    }

    [Test]
    public async Task Token_exchange_mints_a_read_only_token_that_queries_but_cannot_command()
    {
        var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials", ["client_id"] = Tenant, ["client_secret"] = ApiKey
        });
        var r = await _anon.PostAsync("/api/best/auth/token", form);
        Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(r.Headers.CacheControl!.NoStore, Is.True);
        var token = (await Json(r)).GetProperty("access_token").GetString()!;
        Assert.That(token, Does.StartWith("bt1."));

        using var url = _factory.CreateClient();
        var q = await url.GetAsync($"/api/best/tenants/{Tenant}/queries/get-tenant-profile?access_token={token}");
        Assert.That(q.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(q.Headers.CacheControl!.NoStore, Is.True, "a URL-borne credential keeps the response out of caches");

        using var bearer = _factory.CreateClient();
        bearer.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        var cmd = await bearer.PostAsync($"/api/best/tenants/{Tenant}/commands",
            Envelope("start-project", "StartProject", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = Tenant, Name = "x" }, $"http://localhost/api/best/tenants/{Tenant}"));
        Assert.That(cmd.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That((await Json(cmd)).GetProperty("error").GetProperty("code").GetString(), Is.EqualTo("OPERATION_NOT_ALLOWED"));
    }

    [Test]
    public async Task The_brief_is_recorded_through_the_pipeline_read_back_on_the_production_and_a_video_is_started_from_another()
    {
        using var c = TenantClient();
        var tenantBase = $"http://localhost/api/best/tenants/{Tenant}";

        // record-brief is a composer command like any composition element: 201, routed to the composer, the payload intact.
        var brief = new { CorrelationId = ProductionId, TenantId = Tenant, Request = "Make a tutorial of the keys page for new developers.", Summary = "Goal: create a key. Start /settings/keys. Language en, look warm, no music.", Decisions = new[] { new { At = "2026-09-16T10:04:00Z", Text = "Warm look: clean felt cold." } }, TargetSeconds = 60 };
        var r = await c.PostAsync($"/api/best/tenants/{Tenant}/commands", Envelope("record-brief", "RecordBrief", brief, tenantBase));
        Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.Created), await r.Content.ReadAsStringAsync());
        var sent = Services.InMemoryMessageSender.GetAllRequests().Last();
        Assert.That(sent.Source!.ToString(), Is.EqualTo("composer"));
        Assert.That(JsonDocument.Parse(sent.Data!.ToString()!).RootElement.GetProperty("Decisions").GetArrayLength(), Is.EqualTo(1));
        Assert.That(JsonDocument.Parse(sent.Data!.ToString()!).RootElement.GetProperty("TargetSeconds").GetInt32(), Is.EqualTo(60), "the video's target length (Sudio.Docs#127)");
        var tooLong = await c.PostAsync($"/api/best/tenants/{Tenant}/commands", Envelope("record-brief", "RecordBrief", brief with { TargetSeconds = 7200 }, tenantBase));
        Assert.That(tooLong.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await tooLong.Content.ReadAsStringAsync(), Does.Contain("TargetSeconds"), "past an hour is refused, naming the field");

        // get-production carries the brief whole, and names its lineage.
        var one = await Json(await c.GetAsync($"/api/best/tenants/{Tenant}/queries/get-production?productionId={ProductionId}"));
        Assert.That(one.GetProperty("brief").GetProperty("request").GetString(), Does.StartWith("Make a short tutorial"));
        Assert.That(one.GetProperty("brief").GetProperty("decisions").GetArrayLength(), Is.EqualTo(1));
        Assert.That(one.GetProperty("brief").GetProperty("targetSeconds").ValueKind, Is.EqualTo(JsonValueKind.Null), "a brief that asked no length");
        Assert.That(one.GetProperty("basedOn").ValueKind, Is.EqualTo(JsonValueKind.Null));

        // Another one like this: BasedOn is checked at the edge; the purpose is copied, the brief is the agent's to record anew.
        var newId = Guid.NewGuid().ToString();
        var unknown = new { CorrelationId = newId, TenantId = Tenant, ProjectId, Name = "For admins", BasedOn = Guid.NewGuid().ToString() };
        r = await c.PostAsync($"/api/best/tenants/{Tenant}/commands", Envelope("start-production", "StartProduction", unknown, tenantBase));
        Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That((await Json(r)).GetProperty("error").GetProperty("message").GetString(), Does.Contain("BasedOn"));
        var varied = new { CorrelationId = newId, TenantId = Tenant, ProjectId, Name = "For admins", BasedOn = ProductionId };
        r = await c.PostAsync($"/api/best/tenants/{Tenant}/commands", Envelope("start-production", "StartProduction", varied, tenantBase));
        Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.Created), await r.Content.ReadAsStringAsync());
        var started = JsonDocument.Parse(Services.InMemoryMessageSender.GetAllRequests().Last().Data!.ToString()!).RootElement;
        Assert.That(started.GetProperty("BasedOn").GetString(), Is.EqualTo(ProductionId), "lineage normalised");
        Assert.That(started.GetProperty("Purpose").GetString(), Is.EqualTo("tutorial"), "the purpose copied when omitted; the brief is not");
    }

    [Test]
    public async Task A_video_made_elsewhere_is_adopted_as_a_render_and_its_script_handed_over_through_the_pipeline()
    {
        using var c = TenantClient();
        var tenantBase = $"http://localhost/api/best/tenants/{Tenant}";
        var render = $"asset://render/{Guid.NewGuid()}";
        var adopt = new { CorrelationId = ProjectId, TenantId = Tenant, ProductionId, AssetId = render, ContentType = "video/mp4", Bytes = 48213377 };
        var r = await c.PostAsync($"/api/best/tenants/{Tenant}/commands", Envelope("adopt-render", "AdoptRender", adopt, tenantBase));
        Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.Created), await r.Content.ReadAsStringAsync());
        var sent = Services.InMemoryMessageSender.GetAllRequests().Last();
        Assert.That(sent.Source!.ToString(), Is.EqualTo("composer"), "the library's component mints the URL and checks the bytes");
        Assert.That(JsonDocument.Parse(sent.Data!.ToString()!).RootElement.GetProperty("ProductionId").GetString(), Is.EqualTo(ProductionId));

        var elsewhere = new { CorrelationId = ProjectId, TenantId = Tenant, ProductionId = Guid.NewGuid().ToString(), AssetId = render, ContentType = "video/mp4", Bytes = 1 };
        r = await c.PostAsync($"/api/best/tenants/{Tenant}/commands", Envelope("adopt-render", "AdoptRender", elsewhere, tenantBase));
        Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That((await Json(r)).GetProperty("error").GetProperty("message").GetString(), Does.StartWith("No production"));

        // The script they already have, for a capture of the project (the seeded expired render is not a capture: refused with the way in).
        var script = new { CorrelationId = Guid.NewGuid().ToString(), TenantId = Tenant, ProjectId, CaptureId = "asset://capture/" + Guid.NewGuid(), Language = "en", Scenes = new[] { new { Title = "One", InMs = 0, OutMs = 5000, Narration = "Open settings." } } };
        r = await c.PostAsync($"/api/best/tenants/{Tenant}/commands", Envelope("submit-script", "SubmitScript", script, tenantBase));
        Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That((await Json(r)).GetProperty("error").GetProperty("message").GetString(), Does.Contain("request-upload kind capture"));

        // ONE SCRIPT ACROSS TWO RECORDINGS (2026-09-18), through the real pipeline: the scenes of the second start at its own
        // 0:00 and are measured against ITS 20 seconds, and the payload the edge builds still satisfies the schema that runs
        // after enrichment — the trap that broke every card render on 2026-09-17.
        var across = new
        {
            CorrelationId = Guid.NewGuid().ToString(), TenantId = Tenant, ProjectId, CaptureId = FootageId, Language = "en",
            Scenes = new object[]
            {
                new { Title = "Keys", InMs = 0, OutMs = 12000, Narration = "Open settings." },
                new { Title = "Expenses", InMs = 0, OutMs = 9000, Narration = "Then we claim an expense.", CaptureId = SecondCaptureId },
                new { Title = "Back", InMs = 12000, OutMs = 30000, Narration = "And the key is listed." }
            }
        };
        r = await c.PostAsync($"/api/best/tenants/{Tenant}/commands", Envelope("submit-script", "SubmitScript", across, tenantBase));
        Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.Created), await r.Content.ReadAsStringAsync());
        sent = Services.InMemoryMessageSender.GetAllRequests().Last();
        Assert.That(sent.Source!.ToString(), Is.EqualTo("screenwriter"));
        string written = sent.Data!.ToString()!;
        var root = JsonDocument.Parse(written).RootElement;
        var handed = root.GetProperty("Scenes").EnumerateArray().ToArray();
        Assert.That(handed.Select(s => s.TryGetProperty("CaptureId", out var id) && id.ValueKind != JsonValueKind.Null ? id.GetString() : null),
            Is.EqualTo(new[] { null, SecondCaptureId, null }), "each scene reaches the writer with the recording it belongs to");
        Assert.That(root.GetProperty("Capture").GetProperty("DurationSeconds").GetInt32(), Is.EqualTo(40), "the script's OWN capture is the one stamped; the others are the edge's to check, not the writer's to read");

        var past = new { CorrelationId = Guid.NewGuid().ToString(), TenantId = Tenant, ProjectId, CaptureId = FootageId, Scenes = new object[] { new { InMs = 0, OutMs = 25000, Narration = "Too long for the second recording.", CaptureId = SecondCaptureId } } };
        r = await c.PostAsync($"/api/best/tenants/{Tenant}/commands", Envelope("submit-script", "SubmitScript", past, tenantBase));
        Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That((await Json(r)).GetProperty("error").GetProperty("message").GetString(), Does.Contain("past the 20 seconds of the recording"));

        // Past the old ceiling of 20: the schema's maxItems and the edge's check moved together, so 30 scenes go through.
        var long_ = new { CorrelationId = Guid.NewGuid().ToString(), TenantId = Tenant, ProjectId, CaptureId = FootageId, Scenes = Enumerable.Range(0, 30).Select(i => new { InMs = i * 1000, OutMs = i * 1000 + 1000, Narration = $"Step {i + 1}." }).ToArray() };
        r = await c.PostAsync($"/api/best/tenants/{Tenant}/commands", Envelope("submit-script", "SubmitScript", long_, tenantBase));
        Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.Created), await r.Content.ReadAsStringAsync());

        var recipes = (await Json(await c.GetAsync($"/api/best/tenants/{Tenant}/workflows"))).GetProperty("workflows").EnumerateArray().Select(w => w.GetProperty("id").GetString()).ToArray();
        Assert.That(recipes, Does.Contain("io.synion.workflows.bring-your-own-video"));
    }

    [Test]
    public async Task Token_exchange_rejects_a_bad_secret_with_401()
    {
        var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials", ["client_id"] = Tenant, ["client_secret"] = "wrong"
        });
        var r = await _anon.PostAsync("/api/best/auth/token", form);
        Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }
}
