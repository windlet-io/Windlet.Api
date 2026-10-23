using System.Net;
using Api.Baas.Auth;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Contracts;
using Contracts.Model;
using Contracts.Model.Accounting;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Services;
using Services.Assistant;
using Tests.Fakes;

namespace Tests;

/// <summary>
/// Who is here now (Synion.Docs#99): list-presence names the people the hub holds on the account's views, an agent's calls are
/// told to the hub, the caller is the credential's, and the director's page context names the others on its page.
/// </summary>
[TestFixture]
public class PresenceTests
{
    private const string Ana = "6f2a1c4e-1111-4bbb-9ccc-000000000001";
    private const string Ben = "6f2a1c4e-2222-4bbb-9ccc-000000000002";
    private const string Cleo = "6f2a1c4e-3333-4bbb-9ccc-000000000003";
    private const string Workspace = "7c1e2d3f-4a5b-4c6d-8e9f-0a1b2c3d4e5f";
    private const string Project = "9d0e1f2a-0000-4000-8000-000000000001";
    private const string Production = "9d0e1f2a-0000-4000-8000-000000000002";
    private const string BenKey = "ben-secret-key";

    private const string PlatformKey = "dev-platform-secret-synion";

    private FakePresence _presence = null!;
    private FakeDataReader _reader = null!;
    private BaasServerFactory _baas = null!;
    private WebApplicationFactory<Api.Baas.Program> _host = null!;
    private HttpClient _ben = null!;

    [SetUp]
    public void SetUp()
    {
        var reader = _reader = new FakeDataReader { FakeUserProfile = new UserProfile { Id = Ana, LicenseName = "Beta", Email = "ana@example.com", Hash = AuthConstants.Sha256Hex("ana-secret-key") } };
        reader.Profiles[Ben] = new UserProfile { Id = Ben, LicenseName = "Beta", Email = "ben@example.com", Hash = AuthConstants.Sha256Hex(BenKey) };
        reader.Profiles[Cleo] = new UserProfile { Id = Cleo, LicenseName = "Beta", Email = "cleo@example.com", Hash = AuthConstants.Sha256Hex("cleo-secret-key") };
        reader.Profiles[Workspace] = new UserProfile { Id = Workspace, LicenseName = "Beta", Kind = "workspace", Name = "Acme video team", OwnerId = Ana };
        reader.Members =
        [
            new MemberDto { DocType = "Member", WorkspaceId = Workspace, MemberId = Ana, Email = "ana@example.com", Role = WorkspaceRoles.Owner, CreatedAt = DateTime.UtcNow.AddDays(-1) },
            new MemberDto { DocType = "Member", WorkspaceId = Workspace, MemberId = Ben, Email = "ben@example.com", Role = WorkspaceRoles.Member, CreatedAt = DateTime.UtcNow }
        ];
        var t0 = new DateTime(2026, 10, 14, 10, 0, 0, DateTimeKind.Utc);
        _presence = new FakePresence
        {
            Leases =
            [
                new PresenceSeen(Ana, "page", Project, Production, "renders", t0, t0.AddSeconds(50)),
                new PresenceSeen(Ana, "page", Project, Production, "renders", t0.AddSeconds(5), t0.AddSeconds(55)),
                new PresenceSeen(Ben, "agent", Project, null, null, t0.AddSeconds(10), t0.AddSeconds(40)),
                // Cleo was taken out of the workspace a moment ago; her page's lease has not lapsed yet.
                new PresenceSeen(Cleo, "page", Project, Production, null, t0.AddSeconds(1), t0.AddSeconds(30))
            ]
        };
        _baas = new BaasServerFactory(reader);
        _host = _baas.WithWebHostBuilder(b => b.ConfigureServices(s => { s.RemoveAll<IPresence>(); s.AddSingleton<IPresence>(_presence); }));
        _ben = _host.CreateClient();
        _ben.DefaultRequestHeaders.Add(AuthConstants.ApiKeyHeaderName, BenKey);
    }

    [TearDown]
    public void TearDown()
    {
        _ben.Dispose();
        _host.Dispose();
        _baas.Dispose();
    }

    [Test]
    public async Task List_presence_names_the_team_marks_the_caller_and_leaves_out_who_is_no_longer_in_it()
    {
        var all = await People(_ben, $"/api/best/tenants/{Workspace}/queries/list-presence");
        Assert.That(all.Select(p => (p["email"]?.GetValue<string>(), p["kind"]!.GetValue<string>(), p["you"]!.GetValue<bool>())),
            Is.EqualTo(new[] { ("ana@example.com", "page", false), ("ben@example.com", "agent", true) }),
            "Ana's two tabs on one view are one, the earliest arrival first; Cleo is no longer in it");
        Assert.That(all[0]["since"]!.GetValue<DateTime>(), Is.EqualTo(new DateTime(2026, 10, 14, 10, 0, 0, DateTimeKind.Utc)));
        Assert.That(all[0]["tab"]!.GetValue<string>(), Is.EqualTo("renders"));

        var onProduction = await People(_ben, $"/api/best/tenants/{Workspace}/queries/list-presence?productionId={Production}");
        Assert.That(onProduction.Select(p => p["personId"]!.GetValue<string>()), Is.EqualTo(new[] { Ana }));
        var onProject = await People(_ben, $"/api/best/tenants/{Workspace}/queries/list-presence?projectId={Project.ToUpperInvariant()}");
        Assert.That(onProject, Has.Count.EqualTo(2), "a project's people include those on its productions");
    }

    [Test]
    public async Task The_caller_is_the_credential_s_never_a_parameter()
    {
        var forged = await People(_ben, $"/api/best/tenants/{Workspace}/queries/list-presence?%24caller={Ana}");
        Assert.That(forged.Single(p => p["you"]!.GetValue<bool>())["personId"]!.GetValue<string>(), Is.EqualTo(Ben));
    }

    [Test]
    public async Task A_hub_that_cannot_be_asked_is_said_never_read_as_nobody_here()
    {
        _presence.Unreachable = true;
        var r = await _ben.GetAsync($"/api/best/tenants/{Workspace}/queries/list-presence");
        Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await r.Content.ReadAsStringAsync(), Does.Contain("DATA_ERROR"));
    }

    [Test]
    public async Task An_agent_is_present_where_its_reads_and_commands_touch()
    {
        await _ben.GetAsync($"/api/best/tenants/{Workspace}/queries/list-productions?projectId={Project}");
        Assert.That(_presence.Told, Does.Contain((Workspace, Ben, (string?)Project, (string?)null)), "a read about a project");

        var started = await _ben.PostAsync($"/api/best/tenants/{Workspace}/commands", Envelope("start-production", "StartProduction",
            new { CorrelationId = Production, TenantId = Workspace, ProjectId = Project, Name = "Launch cut" }));
        Assert.That(started.StatusCode, Is.EqualTo(HttpStatusCode.Created), await started.Content.ReadAsStringAsync());
        Assert.That(_presence.Told.Count(t => t.Project == Project && t.Person == Ben), Is.EqualTo(2), "and a command in it");
    }

    [Test]
    public async Task A_read_that_was_refused_or_found_nothing_puts_nobody_anywhere()
    {
        var r = await _ben.GetAsync($"/api/best/tenants/{Workspace}/queries/get-project?projectId={Guid.NewGuid()}");
        Assert.That(r.IsSuccessStatusCode, Is.False, await r.Content.ReadAsStringAsync());
        Assert.That(_presence.Told, Is.Empty, "a project that does not exist is nobody's place");
    }

    [Test]
    public async Task The_director_s_page_says_when_who_else_is_here_could_not_be_read()
    {
        var best = new PageBest(new()
        {
            [$"queries/get-production?productionId={Production}"] = """{"id":"x","projectId":"p","name":"Launch cut","status":"draft","actions":[]}"""
        });
        var page = new AssistantPage { Path = $"/tenants/{Workspace}/projects/{Project}/productions/{Production}" };
        var context = JsonNode.Parse((await PageContext.ReadAsync(new PageContextOver(best), Workspace, new AssistantCredential("session", null), page, CancellationToken.None))!)!;
        Assert.That(context["others"]!["unread"]!.GetValue<string>(), Does.Contain("list-presence could not be read"), "unread, never nobody");
    }

    [Test]
    public async Task The_platform_s_calls_are_nobody_s_presence()
    {
        using var platform = _host.CreateClient();
        platform.DefaultRequestHeaders.Add(AuthConstants.ApiKeyHeaderName, PlatformKey);
        await platform.GetAsync($"/api/best/tenants/{Workspace}/queries/list-productions?projectId={Project}");
        Assert.That(_presence.Told, Is.Empty);
        var named = await People(platform, $"/api/best/tenants/{Workspace}/queries/list-presence?%24caller={Ben}");
        Assert.That(named.Select(p => p["you"]!.GetValue<bool>()), Is.All.False, "the platform is nobody here, whoever it names");
    }

    [Test]
    public async Task The_director_s_page_names_the_others_on_it_never_the_person()
    {
        var best = new PageBest(new()
        {
            [$"queries/get-production?productionId={Production}"] = """{"id":"x","projectId":"p","name":"Launch cut","status":"draft","actions":[]}""",
            [$"queries/list-presence?productionId={Production}"] = $$"""{"people":[{"personId":"{{Ana}}","email":"ana@example.com","kind":"page","productionId":"{{Production}}","tab":"brief","you":false},{"personId":"{{Ben}}","email":"ben@example.com","kind":"page","productionId":"{{Production}}","tab":null,"you":true}]}"""
        });
        var page = new AssistantPage { Path = $"/tenants/{Workspace}/projects/{Project}/productions/{Production}" };
        var context = JsonNode.Parse((await PageContext.ReadAsync(new PageContextOver(best), Workspace, new AssistantCredential("session", null), page, CancellationToken.None))!)!;
        var others = context["others"]!.AsArray();
        Assert.That(others.Select(o => o!["email"]!.GetValue<string>()), Is.EqualTo(new[] { "ana@example.com" }));
        Assert.That(others[0]!["tab"]!.GetValue<string>(), Is.EqualTo("brief"));
    }

    [Test]
    public async Task The_hub_s_answer_is_read_as_the_synchroniser_writes_it_and_an_agent_is_told_once_per_place()
    {
        // The JSON the Synchroniser's /internal/presence/{tenantId} writes (Synion.Synchroniser Program.cs).
        var handler = new HubHandler($$"""{"leases":[{"personId":"{{Ana}}","kind":"page","projectId":"{{Project}}","productionId":null,"tab":"renders","since":"2026-10-14T10:00:00Z","lastSeen":"2026-10-14T10:00:20Z"}]}""");
        var settings = new AppSettings { SynchroniserUrl = "http://hub.test/", PlatformApiKey = "platform-key" };
        var presence = new HttpPresence(new OneClient(handler), settings, new FakeDataReader(), NullLogger<HttpPresence>.Instance);

        var leases = await presence.ReadAsync(Workspace);
        Assert.That(leases, Is.EqualTo(new[] { new PresenceSeen(Ana, "page", Project, null, "renders", new DateTime(2026, 10, 14, 10, 0, 0, DateTimeKind.Utc), new DateTime(2026, 10, 14, 10, 0, 20, DateTimeKind.Utc)) }));
        Assert.That(handler.Seen[0], Is.EqualTo(("GET", $"http://hub.test/internal/presence/{Workspace}", "platform-key", (string?)null)));

        presence.Agent(Workspace, Ben, Project, null);
        presence.Agent(Workspace, Ben, Project, null);
        presence.Agent(Workspace, Ben, Project, Production);
        await handler.Posts(2);
        await Task.Delay(100);
        Assert.That(handler.Seen.Count(s => s.Method == "POST"), Is.EqualTo(2), "a second call on the same place within the lease only renews nothing; a move is told");
        Assert.That(handler.Seen.Where(s => s.Method == "POST").Select(s => JsonNode.Parse(s.Body!)!["productionId"]?.GetValue<string>()), Is.EquivalentTo(new[] { null, Production }));
        Assert.That(handler.Seen.Where(s => s.Method == "POST").Select(s => s.Url), Is.All.EqualTo("http://hub.test/internal/presence/agent"));
    }

    [Test]
    public async Task Without_the_hub_s_address_nobody_is_present_and_nothing_is_sent()
    {
        var handler = new HubHandler("{}");
        var presence = new HttpPresence(new OneClient(handler), new AppSettings { PlatformApiKey = "platform-key" }, new FakeDataReader(), NullLogger<HttpPresence>.Instance);
        Assert.That(await presence.ReadAsync(Workspace), Is.Empty);
        presence.Agent(Workspace, Ben, Project, null);
        await Task.Delay(100);
        Assert.That(handler.Seen, Is.Empty);
    }

    [Test]
    public async Task A_member_or_profile_that_could_not_be_read_is_said_never_read_as_nobody_here()
    {
        _reader.FailMemberReadsOf.Add(Ana);
        var r = await _ben.GetAsync($"/api/best/tenants/{Workspace}/queries/list-presence");
        Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await r.Content.ReadAsStringAsync(), Does.Contain("DATA_ERROR"));

        _reader.FailMemberReadsOf.Clear();
        _reader.FailProfileReadsOf.Add(Ana);
        r = await _ben.GetAsync($"/api/best/tenants/{Workspace}/queries/list-presence");
        Assert.That(await r.Content.ReadAsStringAsync(), Does.Contain("DATA_ERROR"));
    }

    [Test]
    public async Task A_process_manager_s_step_on_an_agent_s_behalf_keeps_nobody_present()
    {
        using var platform = _host.CreateClient();
        platform.DefaultRequestHeaders.Add(AuthConstants.ApiKeyHeaderName, PlatformKey);
        platform.DefaultRequestHeaders.Add(CommandSender.OnBehalfOfHeader, $"agent:{Ben}");
        var sent = await platform.PostAsync($"/api/best/tenants/{Workspace}/commands", Envelope("start-production", "StartProduction",
            new { CorrelationId = Guid.NewGuid().ToString(), TenantId = Workspace, ProjectId = Project, Name = "A flow's step" }));
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), await sent.Content.ReadAsStringAsync());
        Assert.That(_presence.Told, Is.Empty, "the flow runs on; Ben's agent is not here because of it");
    }

    [Test]
    public async Task A_call_that_names_no_place_only_renews_and_a_production_names_its_project()
    {
        var handler = new HubHandler("{}");
        var reader = new FakeDataReader();
        reader.Productions.Add(new Contracts.Model.Composing.ProductionDto { Id = Production, TenantId = Workspace, ProjectId = Project });
        var presence = new HttpPresence(new OneClient(handler), new AppSettings { SynchroniserUrl = "http://hub.test", PlatformApiKey = "platform-key" }, reader, NullLogger<HttpPresence>.Instance);

        presence.Agent(Workspace, Ben, null, Production);
        await handler.Posts(1);
        presence.Agent(Workspace, Ben, null, null);
        presence.Agent(Workspace, Ben, Project, Production);
        await Task.Delay(100);
        var posts = handler.Seen.Where(s => s.Method == "POST").Select(s => JsonNode.Parse(s.Body!)!).ToList();
        Assert.That(posts, Has.Count.EqualTo(1), "listing projects, then the same production again, within the renewal: nothing new to tell");
        Assert.That((posts[0]["projectId"]?.GetValue<string>(), posts[0]["productionId"]?.GetValue<string>()), Is.EqualTo(((string?)Project, (string?)Production)),
            "a call that names only a production is on its project too");
    }

    [Test]
    public async Task A_hub_address_that_is_no_url_or_an_answer_that_is_no_json_is_unread_never_a_500()
    {
        var reader = new FakeDataReader();
        var broken = new HttpPresence(new OneClient(new HubHandler("{}")), new AppSettings { SynchroniserUrl = "not a url", PlatformApiKey = "platform-key" }, reader, NullLogger<HttpPresence>.Instance);
        Assert.That(await broken.ReadAsync(Workspace), Is.Null);
        Assert.That(() => broken.Agent(Workspace, Ben, Project, null), Throws.Nothing);

        var html = new HttpPresence(new OneClient(new HubHandler("<html>a proxy's page</html>")), new AppSettings { SynchroniserUrl = "http://hub.test", PlatformApiKey = "platform-key" }, reader, NullLogger<HttpPresence>.Instance);
        Assert.That(await html.ReadAsync(Workspace), Is.Null);
    }

    private static async Task<List<JsonNode>> People(HttpClient c, string url)
    {
        var r = await c.GetAsync(url);
        var body = await r.Content.ReadAsStringAsync();
        Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.OK), body);
        return JsonNode.Parse(body)!["people"]!.AsArray().Select(p => p!).ToList();
    }

    private static StringContent Envelope(string schema, string type, object data) =>
        new(JsonSerializer.Serialize(new
        {
            specversion = "1.0", id = Guid.NewGuid().ToString(), source = "urn:test:agent", type, datacontenttype = "application/json",
            dataschema = $"http://localhost/api/best/tenants/{Workspace}/commands/{schema}/1.0", data
        }), Encoding.UTF8, "application/json");

    private sealed class FakePresence : IPresence
    {
        public List<PresenceSeen> Leases { get; init; } = [];
        public bool Unreachable { get; set; }
        public List<(string Tenant, string Person, string? Project, string? Production)> Told { get; } = [];

        public Task<IReadOnlyList<PresenceSeen>?> ReadAsync(string tenantId, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<PresenceSeen>?>(Unreachable ? null : Leases);

        public void Agent(string tenantId, string personId, string? projectId, string? productionId)
        {
            lock (Told) Told.Add((tenantId, personId, projectId, productionId));
        }
    }

    private sealed class PageBest(Dictionary<string, string> answers) : IBestSurface
    {
        public Task<BestAnswer> GetAsync(string tenantId, string path, AssistantCredential credential, CancellationToken ct) =>
            Task.FromResult(answers.TryGetValue(path, out var body) ? new BestAnswer(200, body) : new BestAnswer(404, """{"error":{"code":"NOT_FOUND"}}"""));

        public Task<BestAnswer> PostCommandAsync(string tenantId, JsonObject cloudEvent, AssistantCredential credential, CancellationToken ct) =>
            throw new InvalidOperationException("the page context sends nothing");
    }

    private sealed class HubHandler(string answer) : HttpMessageHandler
    {
        private readonly SemaphoreSlim _posted = new(0);
        public List<(string Method, string Url, string? Key, string? Body)> Seen { get; } = [];

        public async Task Posts(int count)
        {
            for (var i = 0; i < count; i++) Assert.That(await _posted.WaitAsync(TimeSpan.FromSeconds(5)), Is.True, "the agent's call reached the hub");
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            lock (Seen) Seen.Add((request.Method.Method, request.RequestUri!.ToString(), request.Headers.TryGetValues("X-Api-Key", out var k) ? k.Single() : null, body));
            if (request.Method == HttpMethod.Post)
            {
                _posted.Release();
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer, Encoding.UTF8, "application/json") };
        }
    }

    private sealed class OneClient(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
