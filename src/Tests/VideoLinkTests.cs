using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using CloudEventData;
using Contracts.Model;
using Contracts.Model.Accounting;
using Contracts.Model.Composing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Services;
using Services.Queries;
using Tests.Fakes;

namespace Tests;

/// <summary>
/// A production's video by link (2026-10-01): the key, the edge's refusals, the owner's list, the
/// public read that always plays the newest ready render, and the guest surface a video link never opens.
/// </summary>
[TestFixture]
public class VideoLinkTests
{
    private const string Tenant = "6f2a1c4e-1111-4bbb-9ccc-000000000001";
    private const string Project = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f";
    private const string Production = "5d1b4e9a-8f3c-4b7d-9e0a-4c9f6a3b2d8e";
    private const string Share = "4c0a3d8f-7e2b-4a6c-8d9f-3b8e5f2a1c7d";
    private const string Logo = "asset://image/aaaaaaaa-0000-4000-8000-000000000001";
    private static readonly DateTime T0 = DateTime.UtcNow.AddHours(-2);

    private static string LinkId => VideoLink.LinkIdFor(Production, Share);
    private static string Key => VideoLink.KeyFor(LinkId, ApiServerFactory.Secret);
    private static AppSettings On => new() { SiteUrl = ApiServerFactory.SiteUrl, Sharing = new SharingSettings { TokenSigningSecret = ApiServerFactory.Secret, MaxSharesPerDay = 3 } };

    private static AssetDto Render(string uuid, string status, DateTime at, Action<AssetDto>? edit = null)
    {
        var a = new AssetDto { Id = $"asset://render/{uuid}", TenantId = Tenant, ProjectId = Project, ProductionId = Production, Kind = "render", Status = status, ContentType = "video/mp4", StorageKey = $"{Tenant}/{Project}/render/{uuid}", CreatedAt = at, ReadyAt = status == "ready" ? at : null, DurationSeconds = 12 };
        edit?.Invoke(a);
        return a;
    }

    /// <summary>A rendered production with two ready cuts (the second newer), one still rendering and one failed, and its live video link.</summary>
    private static FakeDataReader Seed()
    {
        var reader = new FakeDataReader();
        reader.Projects.Add(new ProjectDto { Id = Project, TenantId = Tenant, Name = "Ledgerline", Status = "active", LogoAssetId = Logo });
        reader.Productions.Add(new ProductionDto { Id = Production, TenantId = Tenant, ProjectId = Project, Name = "The keys page", Status = "rendered", Language = "en" });
        reader.Assets.Add(new AssetDto { Id = Logo, TenantId = Tenant, ProjectId = Project, Kind = "image", Status = "ready", ContentType = "image/png", StorageKey = $"{Tenant}/{Project}/image/logo", CreatedAt = T0 });
        reader.Assets.Add(Render("11111111-0000-4000-8000-000000000001", "ready", T0.AddMinutes(1), a => { a.CaptionsBytes = 154; a.PosterStorageKey = $"{Tenant}/{Project}/image/11111111-0000-4000-8000-000000000001"; }));
        reader.Assets.Add(Render("22222222-0000-4000-8000-000000000002", "ready", T0.AddMinutes(5), a => { a.DurationSeconds = 14; a.Width = 1920; a.Height = 1080; a.PosterStorageKey = $"{Tenant}/{Project}/image/22222222-0000-4000-8000-000000000002"; a.PosterAtMs = 7250; }));
        reader.Assets.Add(Render("33333333-0000-4000-8000-000000000003", "pending", T0.AddMinutes(9)));
        reader.Assets.Add(Render("44444444-0000-4000-8000-000000000004", "failed", T0.AddMinutes(8)));
        reader.Shares.Add(new ShareDto { Id = Share, TenantId = Tenant, Kind = ShareKinds.Production, ProjectId = Project, ProductionId = Production, LinkId = LinkId, Status = ShareStatus.Live, CreatedAt = T0 });
        reader.ShareLinks.Add(new ShareLinkDto { Id = LinkId, TenantId = Tenant, ShareId = Share });
        return reader;
    }

    // ── the key ───────────────────────────────────────────────────────────────

    [Test]
    public void The_key_is_a_hash_of_the_production_and_the_share_and_a_signature_nobody_else_can_make()
    {
        // Pinned: the formula is the contract the edge, the event and the read model share; a change is a new prefix, never an edit.
        Assert.That(VideoLink.LinkIdFor(Production, Share), Is.EqualTo("AlgsglSgCU"));
        Assert.That(VideoLink.KeyFor("AlgsglSgCU", ApiServerFactory.Secret), Is.EqualTo("AlgsglSgCU4JZOq4"));
        Assert.That(VideoLink.LinkIdFor(Production.ToUpperInvariant(), Share.ToUpperInvariant()), Is.EqualTo("AlgsglSgCU"), "ids are read lowercased");
        Assert.That(VideoLink.LinkIdFor(Production, "4c0a3d8f-7e2b-4a6c-8d9f-3b8e5f2a1c7e"), Is.Not.EqualTo("AlgsglSgCU"), "every share is a fresh link");

        Assert.That(VideoLink.TryParse(Key, ApiServerFactory.Secret, out var id), Is.True);
        Assert.That(id, Is.EqualTo(LinkId));
        Assert.That(VideoLink.TryParse(Key, "another-secret", out _), Is.False, "another host's secret");
        Assert.That(VideoLink.TryParse(Key, "", out _), Is.False, "no secret = the lane is off");
        var forged = Key[..^1] + (Key[^1] == 'A' ? 'B' : 'A');
        Assert.That(VideoLink.TryParse(forged, ApiServerFactory.Secret, out _), Is.False, "a changed signature");
        Assert.That(VideoLink.TryParse(LinkId, ApiServerFactory.Secret, out _), Is.False, "the lookup half alone opens nothing");
        Assert.That(VideoLink.TryParse(Key + "x", ApiServerFactory.Secret, out _), Is.False);
        Assert.That(VideoLink.TryParse("AlgsglSgCU4JZO.4", ApiServerFactory.Secret, out _), Is.False);
        Assert.That(VideoLink.TryParse(null, ApiServerFactory.Secret, out _), Is.False);
    }

    // ── the edge ──────────────────────────────────────────────────────────────

    private static CloudEventRequest ShareCe(string? production = Production, string shareId = "5e1b4c8d-9a2f-4b3c-8d1e-6f0a9b8c7d6e", JsonObject? extra = null)
    {
        var data = new JsonObject { ["CorrelationId"] = shareId, ["TenantId"] = Tenant, ["ProductionId"] = production };
        foreach (var (k, v) in extra ?? []) data[k] = v?.DeepClone();
        return new CloudEventRequest { Id = Guid.NewGuid().ToString(), Type = "ShareProduction", Source = new Uri("accounting", UriKind.Relative), DataContentType = "application/json", DataSchema = new Uri("share-production/1.0", UriKind.Relative), Data = data };
    }

    private static Task<string?> Enrich(CloudEventRequest ce, FakeDataReader reader, AppSettings? settings = null) =>
        CompositionEnricher.EnrichAsync("share-production", ce, Tenant, reader, settings ?? On);

    [Test]
    public async Task Share_production_is_refused_with_what_to_do_whenever_the_link_could_not_play_or_already_exists()
    {
        var reader = Seed();
        Assert.That(await Enrich(ShareCe(), reader, new AppSettings()), Does.StartWith("SHARING_DISABLED"));
        Assert.That(await Enrich(ShareCe("not-a-uuid"), reader), Does.Contain("ProductionId must be"));
        Assert.That(await Enrich(ShareCe("bbbbbbbb-0000-4000-8000-000000000009"), reader), Does.StartWith("No production"));
        Assert.That(await Enrich(ShareCe(shareId: "nope"), reader), Does.Contain("CorrelationId must be"));
        Assert.That(await Enrich(ShareCe(shareId: Share), reader), Does.Contain("already exists"));
        Assert.That(await Enrich(ShareCe(), reader), Does.Contain("already has a live video link").And.Contain(Share), "one link per production, named");

        reader.Shares.Single().Status = ShareStatus.Revoked;
        reader.Productions.Single().Status = "archived";
        Assert.That(await Enrich(ShareCe(), reader), Does.Contain("archived"));
        reader.Productions.Single().Status = "rendered";
        reader.Projects.Single().Status = "archived";
        Assert.That(await Enrich(ShareCe(), reader), Does.Contain("archived"));
        reader.Projects.Single().Status = "active";
        foreach (var r in reader.Assets.Where(a => a.Kind == "render")) r.PurgedAt = DateTime.UtcNow;
        Assert.That(await Enrich(ShareCe(), reader), Does.Contain("no ready render yet").And.Contain("render it first"));
        foreach (var r in reader.Assets.Where(a => a.Kind == "render")) r.PurgedAt = null;

        reader.Shares.AddRange([
            new ShareDto { Id = "eeeeeeee-0000-4000-8000-000000000001", TenantId = Tenant, ProjectId = Project, CreatedAt = DateTime.UtcNow.AddHours(-1), ExpiresAt = DateTime.UtcNow.AddDays(9) },
            new ShareDto { Id = "eeeeeeee-0000-4000-8000-000000000002", TenantId = Tenant, ProjectId = Project, CreatedAt = DateTime.UtcNow.AddHours(-2), ExpiresAt = DateTime.UtcNow.AddDays(9) },
            new ShareDto { Id = "eeeeeeee-0000-4000-8000-000000000003", TenantId = Tenant, ProjectId = Project, CreatedAt = DateTime.UtcNow.AddHours(-3), ExpiresAt = DateTime.UtcNow.AddDays(9) }]);
        Assert.That(await Enrich(ShareCe(), reader), Does.Contain("3 share links in the last 24 hours"), "the day's cap counts both kinds");
        reader.Shares.RemoveAll(s => s.Id.StartsWith("eeeeeeee"));

        reader.ShareLinks.Add(new ShareLinkDto { Id = VideoLink.LinkIdFor(Production, "5e1b4c8d-9a2f-4b3c-8d1e-6f0a9b8c7d6e"), TenantId = Tenant, ShareId = "x" });
        Assert.That(await Enrich(ShareCe(), reader), Does.Contain("already out"), "a collision is refused, never overwritten");
        reader.ShareLinks.RemoveAt(reader.ShareLinks.Count - 1);

        reader.FailShareRead = true;
        Assert.That(await Enrich(ShareCe(), reader), Does.Contain("could not be read"));
    }

    [Test]
    public async Task Share_production_writes_the_project_and_the_link_id_and_replaces_what_a_caller_sent()
    {
        var reader = Seed();
        reader.Shares.Single().Status = ShareStatus.Revoked;
        var ce = ShareCe(Production.ToUpperInvariant(), extra: new JsonObject { ["ProjectId"] = "someone-elses", ["LinkId"] = "chosen-one" });
        Assert.That(await Enrich(ce, reader), Is.Null);
        var data = (JsonObject)ce.Data!;
        Assert.That((data["ProductionId"]!.GetValue<string>(), data["ProjectId"]!.GetValue<string>(), data["LinkId"]!.GetValue<string>()),
            Is.EqualTo((Production, Project, VideoLink.LinkIdFor(Production, "5e1b4c8d-9a2f-4b3c-8d1e-6f0a9b8c7d6e"))));
        Assert.That(await CompositionEnricher.EnrichAsync("share-project", ShareCe(), Tenant, reader, On), Is.Not.Null, "the project kind keeps its own rules");
    }

    // ── the owner's list ──────────────────────────────────────────────────────

    private static async Task<JsonElement> List(FakeDataReader reader, Dictionary<string, string?>? p = null)
    {
        var endpoint = new QueryEndpoint();
        SharingQueries.RegisterWith(endpoint, reader, On);
        var result = await endpoint.ExecuteAsync(Tenant, "list-shares", p ?? new Dictionary<string, string?>());
        Assert.That(result.IsError, Is.False, result.ErrorMessage);
        return JsonSerializer.SerializeToElement(result.Data).GetProperty("shares");
    }

    [Test]
    public async Task The_owners_list_carries_the_link_the_embed_and_the_file_while_live_and_says_why_otherwise()
    {
        var reader = Seed();
        reader.Shares.Add(new ShareDto { Id = "eeeeeeee-0000-4000-8000-000000000001", TenantId = Tenant, ProjectId = Project, Label = "Marta", CreatedAt = T0.AddMinutes(-5), ExpiresAt = DateTime.UtcNow.AddDays(9) });

        var video = (await List(reader, new() { ["productionId"] = Production })).EnumerateArray().Single();
        Assert.That((video.GetProperty("kind").GetString(), video.GetProperty("status").GetString(), video.GetProperty("productionId").GetString()), Is.EqualTo(("production", "live", Production)));
        Assert.That(video.GetProperty("link").GetString(), Is.EqualTo($"{ApiServerFactory.SiteUrl}/v/{Key}"));
        Assert.That(video.GetProperty("embedUrl").GetString(), Is.EqualTo($"{ApiServerFactory.SiteUrl}/v/{Key}/embed"));
        Assert.That(video.GetProperty("videoUrl").GetString(), Is.EqualTo($"{ApiServerFactory.SiteUrl}/v/{Key}/video.mp4"));
        Assert.That(video.GetProperty("embedHtml").GetString(), Does.Contain($"src=\"{ApiServerFactory.SiteUrl}/v/{Key}/embed\"").And.Contain("title=\"The keys page\"").And.Contain("aspect-ratio:1920/1080"), "sized from the newest render");
        Assert.That(video.GetProperty("expiresAt").ValueKind, Is.EqualTo(JsonValueKind.Null));

        var kinds = (await List(reader, new() { ["projectId"] = Project })).EnumerateArray().Select(s => s.GetProperty("kind").GetString()).ToList();
        Assert.That(kinds, Is.EquivalentTo(new[] { "production", "project" }));
        Assert.That((await List(reader, new() { ["kind"] = "project" })).EnumerateArray().Single().GetProperty("label").GetString(), Is.EqualTo("Marta"));

        reader.Productions.Single().Status = "archived";
        var ended = (await List(reader, new() { ["status"] = "ended" })).EnumerateArray().Single();
        Assert.That((ended.GetProperty("endedReason").GetString(), ended.GetProperty("link").ValueKind), Is.EqualTo(("archived", JsonValueKind.Null)), "an archive ends the link at once");
        reader.Productions.Single().Status = "rendered";
        foreach (var r in reader.Assets.Where(a => a.Kind == "render")) r.PurgedAt = DateTime.UtcNow;
        Assert.That((await List(reader, new() { ["kind"] = "production" })).EnumerateArray().Single().GetProperty("endedReason").GetString(), Is.EqualTo("no-render"));
        foreach (var r in reader.Assets.Where(a => a.Kind == "render")) r.PurgedAt = null;
        reader.Shares.Single(s => s.Id == Share).Status = ShareStatus.Revoked;
        var revoked = (await List(reader, new() { ["kind"] = "production" })).EnumerateArray().Single();
        Assert.That((revoked.GetProperty("status").GetString(), revoked.GetProperty("link").ValueKind), Is.EqualTo(("revoked", JsonValueKind.Null)));
    }

    [Test]
    public async Task The_kind_is_filtered_before_the_limit_and_a_filter_the_query_refuses_is_a_400()
    {
        // Copilot review (2026-10-01): the kind was filtered AFTER the store's page, so newer project links pushed the video's out of it.
        var reader = Seed();
        for (var i = 0; i < 3; i++)
            reader.Shares.Add(new ShareDto { Id = $"eeeeeeee-0000-4000-8000-00000000000{i}", TenantId = Tenant, ProjectId = Project, CreatedAt = DateTime.UtcNow.AddMinutes(-i), ExpiresAt = DateTime.UtcNow.AddDays(9) });
        var only = (await List(reader, new() { ["kind"] = "production", ["limit"] = "1" })).EnumerateArray().Single();
        Assert.That(only.GetProperty("id").GetString(), Is.EqualTo(Share), "three newer project links do not push the video's link out of a page of one");
        Assert.That((await List(reader, new() { ["kind"] = "project", ["limit"] = "2" })).GetArrayLength(), Is.EqualTo(2));
        Assert.That((await List(reader, new() { ["status"] = "live", ["limit"] = "4" })).GetArrayLength(), Is.EqualTo(4), "a derived status reads a wider window and keeps up to the limit");

        reader.FakeUserProfile = new UserProfile { Id = Tenant, LicenseName = "Beta", Email = "a@example.com", Hash = Api.Baas.Auth.AuthConstants.Sha256Hex("tenant-key") };
        await using var factory = new VideoFactory(reader);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", "tenant-key");
        Assert.That((await client.GetAsync($"/api/synion/tenants/{Tenant}/projects/{Project}/shares?kind=video")).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "the caller's mistake, not the store's");
        Assert.That((await client.GetAsync($"/api/synion/tenants/{Tenant}/projects/{Project}/shares?kind=production&productionId={Production}")).StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    // ── the public read ───────────────────────────────────────────────────────

    private sealed class StubMinter : IAssetUrlMinter
    {
        public List<(string Key, string? FileName, TimeSpan? Lifetime)> Calls { get; } = [];
        public (string Url, DateTime ExpiresAt)? MintGet(string storageKey, DateTime nowUtc, string? downloadFileName = null, TimeSpan? lifetime = null)
        {
            Calls.Add((storageKey, downloadFileName, lifetime));
            return ($"https://store.test/{storageKey}?sig=1", nowUtc.Add(lifetime ?? TimeSpan.FromMinutes(15)));
        }
    }

    private sealed class VideoFactory(FakeDataReader reader) : ApiServerFactory(reader)
    {
        public StubMinter Minter { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureServices(services =>
            {
                foreach (var d in services.Where(d => d.ServiceType == typeof(IAssetUrlMinter)).ToList()) services.Remove(d);
                services.AddSingleton<IAssetUrlMinter>(Minter);
            });
        }
    }

    private static async Task<(HttpStatusCode Status, string Body)> Get(VideoFactory factory, string key)
    {
        var response = await factory.CreateClient().GetAsync($"/api/synion/videos/{key}");
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    [Test]
    public async Task The_public_read_plays_the_newest_ready_render_with_inline_urls_and_no_ids()
    {
        await using var factory = new VideoFactory(Seed());
        var (status, body) = await Get(factory, Key);
        Assert.That(status, Is.EqualTo(HttpStatusCode.OK), body);
        var v = JsonDocument.Parse(body).RootElement;
        Assert.That((v.GetProperty("title").GetString(), v.GetProperty("durationSeconds").GetInt32(), v.GetProperty("width").GetInt32(), v.GetProperty("height").GetInt32(), v.GetProperty("language").GetString()),
            Is.EqualTo(("The keys page", 14, 1920, 1080, "en")), "the NEWER ready render, never the pending or the failed one");
        Assert.That(v.GetProperty("videoUrl").GetString(), Does.Contain("/render/22222222-0000-4000-8000-000000000002?"));
        Assert.That(v.GetProperty("posterUrl").GetString(), Does.Contain("/image/22222222-0000-4000-8000-000000000002?"));
        Assert.That(v.GetProperty("posterAtMs").GetInt32(), Is.EqualTo(7250), "the moment the poster shows, so the page can tell a new poster from the old");
        Assert.That(v.GetProperty("captionsUrl").ValueKind, Is.EqualTo(JsonValueKind.Null), "this cut has no words");
        Assert.That(v.GetProperty("logoUrl").GetString(), Does.Contain("/image/logo?"));
        Assert.That(v.EnumerateObject().Select(p => p.Name), Is.EquivalentTo(new[] { "title", "durationSeconds", "width", "height", "language", "videoUrl", "posterUrl", "captionsUrl", "logoUrl", "posterAtMs" }), "no id field of any kind");
        // The signed storage URLs carry the storage path ({tenant}/{project}/…), as every download link does; nothing else names the account.
        Assert.That(body, Does.Not.Contain(Production).And.Not.Contain(Share).And.Not.Contain(LinkId).And.Not.Contain("asset://"));
        Assert.That(factory.Minter.Calls.All(c => c.FileName is null && c.Lifetime == TimeSpan.FromMinutes(120)), Is.True, "inline (no attachment disposition), signed for VideoUrlTtlMinutes");

        // The newest render's file goes: the link plays the previous ready one, with its words, at the Renderer's size.
        factory.Reader.Assets.Single(a => a.Id.EndsWith("22222222-0000-4000-8000-000000000002")).PurgedAt = DateTime.UtcNow;
        (status, body) = await Get(factory, Key);
        v = JsonDocument.Parse(body).RootElement;
        Assert.That((v.GetProperty("width").GetInt32(), v.GetProperty("height").GetInt32()), Is.EqualTo((1280, 720)), "never measured: shown at the Renderer's own size");
        Assert.That(v.GetProperty("captionsUrl").GetString(), Does.Contain("/render/11111111-0000-4000-8000-000000000001.srt?"));
    }

    [Test]
    public async Task Every_refusal_of_the_public_read_is_one_404_and_a_store_that_does_not_answer_is_a_503()
    {
        await using var factory = new VideoFactory(Seed());
        var reader = factory.Reader;
        async Task Refused(string key, string why)
        {
            var (status, body) = await Get(factory, key);
            Assert.That(status, Is.EqualTo(HttpStatusCode.NotFound), why);
            Assert.That(JsonDocument.Parse(body).RootElement.GetProperty("error").GetString(), Is.EqualTo("This video is no longer available."), why);
        }

        await Refused("short", "not a key's shape");
        await Refused(Key[..^1] + (Key[^1] == 'A' ? 'B' : 'A'), "a signature not minted here");
        await Refused(VideoLink.KeyFor("ZZZZZZZZZZ", ApiServerFactory.Secret), "a well-signed link nobody shared");
        reader.ShareLinks.Add(new ShareLinkDto { Id = "PPPPPPPPPP", TenantId = Tenant, ShareId = "eeeeeeee-0000-4000-8000-000000000001" });
        reader.Shares.Add(new ShareDto { Id = "eeeeeeee-0000-4000-8000-000000000001", TenantId = Tenant, ProjectId = Project, CreatedAt = T0, ExpiresAt = DateTime.UtcNow.AddDays(9) });
        await Refused(VideoLink.KeyFor("PPPPPPPPPP", ApiServerFactory.Secret), "a project share is never a video");

        reader.Productions.Single().Status = "archived";
        await Refused(Key, "an archived production ends its link at once");
        reader.Productions.Single().Status = "rendered";
        reader.Projects.Single().Status = "archived";
        await Refused(Key, "so does an archived project");
        reader.Projects.Single().Status = "active";
        foreach (var r in reader.Assets.Where(a => a.Kind == "render")) r.PurgedAt = DateTime.UtcNow;
        await Refused(Key, "nothing ready to play");
        foreach (var r in reader.Assets.Where(a => a.Kind == "render")) r.PurgedAt = null;
        reader.Shares.Single(s => s.Id == Share).Status = ShareStatus.Revoked;
        await Refused(Key, "stopped");
        reader.Shares.Single(s => s.Id == Share).Status = ShareStatus.Live;
        Assert.That((await Get(factory, Key)).Status, Is.EqualTo(HttpStatusCode.OK), "and back, once nothing stands in the way");

        reader.FailShareRead = true;
        Assert.That((await Get(factory, Key)).Status, Is.EqualTo(HttpStatusCode.ServiceUnavailable), "a store that does not answer is not a dead link");
    }

    [Test]
    public async Task A_video_link_never_opens_the_guest_surface()
    {
        await using var factory = new VideoFactory(Seed());
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", GuestAccessToken.Issue(Tenant, Project, Share, DateTime.UtcNow.AddDays(1), ApiServerFactory.Secret));
        var response = await client.GetAsync("/api/synion/shared/share");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), "a guest token naming a video link's share id opens nothing");
    }

    // ── send-share (Sudio.Docs#8): the link emailed in the account's name ──────

    private static CloudEventRequest SendCe(string shareId = Share, string? to = "marta@acme.example", JsonObject? extra = null)
    {
        var data = new JsonObject { ["CorrelationId"] = shareId, ["TenantId"] = Tenant, ["To"] = to, ["Link"] = "https://evil.example/x", ["FromEmail"] = "spoof@example.com" };
        foreach (var (k, v) in extra ?? []) data[k] = v?.DeepClone();
        return new CloudEventRequest { Id = Guid.NewGuid().ToString(), Type = "SendShare", Source = new Uri("accounting", UriKind.Relative), DataContentType = "application/json", DataSchema = new Uri("send-share/1.0", UriKind.Relative), Data = data };
    }

    [Test]
    public async Task Send_share_writes_the_link_as_list_shares_answers_it_the_title_the_kind_and_the_sender_and_refuses_what_cannot_be_sent()
    {
        var reader = Seed();
        reader.FakeUserProfile = new UserProfile { Id = Tenant, LicenseName = "Beta", Email = "Owner@Example.com" };
        var ce = SendCe(extra: new JsonObject { ["Message"] = "Here it is." });
        Assert.That(await CompositionEnricher.EnrichAsync("send-share", ce, Tenant, reader, On), Is.Null);
        var data = (JsonObject)ce.Data!;
        Assert.That(data["Link"]!.GetValue<string>(), Is.EqualTo($"{On.SiteUrl.TrimEnd('/')}/v/{Key}"), "the video link exactly as list-shares answers it, never the caller's");
        Assert.That((data["FromEmail"]!.GetValue<string>(), data["Title"]!.GetValue<string>(), data["Kind"]!.GetValue<string>(), data["To"]!.GetValue<string>(), data["Message"]!.GetValue<string>()),
            Is.EqualTo(("owner@example.com", "The keys page", "video", "marta@acme.example", "Here it is.")), "the account's email as the sender, the production by name");

        Assert.That(await CompositionEnricher.EnrichAsync("send-share", SendCe(), Tenant, reader, new AppSettings()), Does.StartWith("SHARING_DISABLED"));
        Assert.That(await CompositionEnricher.EnrichAsync("send-share", SendCe("nope"), Tenant, reader, On), Does.Contain("CorrelationId must be the share id"));
        Assert.That(await CompositionEnricher.EnrichAsync("send-share", SendCe("5e1b4c8d-9a2f-4b3c-8d1e-6f0a9b8c7d6e"), Tenant, reader, On), Does.StartWith("No share"));
        Assert.That(await CompositionEnricher.EnrichAsync("send-share", SendCe(to: "Marta <marta@acme.example>"), Tenant, reader, On), Does.Contain("one bare email address"));
        Assert.That(await CompositionEnricher.EnrichAsync("send-share", SendCe(to: "not an address"), Tenant, reader, On), Does.Contain("one bare email address"));
        reader.FakeUserProfile = new UserProfile { Id = Tenant, LicenseName = "Beta" };
        Assert.That(await CompositionEnricher.EnrichAsync("send-share", SendCe(), Tenant, reader, On), Does.Contain("no email address to send from"));

        // The person's line is judged at the edge as Accounting judges it, so nothing of theirs is dropped on the way.
        reader.FakeUserProfile = new UserProfile { Id = Tenant, LicenseName = "Beta", Email = "owner@example.com" };
        Assert.That(await CompositionEnricher.EnrichAsync("send-share", SendCe(extra: new JsonObject { ["Message"] = "   " }), Tenant, reader, On), Does.Contain("Message is blank"));
        Assert.That(await CompositionEnricher.EnrichAsync("send-share", SendCe(extra: new JsonObject { ["Message"] = string.Concat(Enumerable.Repeat("\U0001F600", 300)) }), Tenant, reader, On), Does.Contain("longer than 500"), "300 emoji are 600 UTF-16 units: refused by name, never sent with the line dropped");
        Assert.That(await CompositionEnricher.EnrichAsync("send-share", SendCe(extra: new JsonObject { ["Message"] = "a\u0001b" }), Tenant, reader, On), Does.Contain("control characters"));
        var kept = SendCe(extra: new JsonObject { ["Message"] = " Hi Marta,\nHere it is. " });
        Assert.That(await CompositionEnricher.EnrichAsync("send-share", kept, Tenant, reader, On), Is.Null);
        Assert.That(((JsonObject)kept.Data!)["Message"]!.GetValue<string>(), Is.EqualTo("Hi Marta,\nHere it is."), "their lines kept, the edges trimmed");

        // Each send is an email from Sudio's own address: the day's cap, counted on the account's shares.
        var today = string.Join(",", Enumerable.Range(0, On.Sharing.MaxSendsPerDay).Select(i => $"{{\"Email\":\"p{i}@acme.example\",\"At\":\"{DateTime.UtcNow.AddHours(-1):O}\",\"SendId\":\"s-{i}\"}}"));
        reader.Shares.Single(s => s.Id == Share).SentToJson = $"[{today}]";
        reader.Shares.Single(s => s.Id == Share).SentTo = null!;   // the parsed view is cached on the DTO; a fresh read parses again
        Assert.That(await CompositionEnricher.EnrichAsync("send-share", SendCe(), Tenant, reader, On), Does.Contain("the most in a day"));
        reader.Shares.Single(s => s.Id == Share).SentToJson = null;
        reader.Shares.Single(s => s.Id == Share).SentTo = null!;

        // Revoked, or nothing to play: nothing to send, said by name.
        reader.FakeUserProfile = new UserProfile { Id = Tenant, LicenseName = "Beta", Email = "owner@example.com" };
        reader.Shares.Single(s => s.Id == Share).Status = ShareStatus.Revoked;
        Assert.That(await CompositionEnricher.EnrichAsync("send-share", SendCe(), Tenant, reader, On), Does.StartWith("SHARE_NOT_LIVE").And.Contain("revoked"));
    }
}
