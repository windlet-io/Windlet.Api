using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Api.Baas.Auth;
using Contracts.Model;
using Contracts.Model.Accounting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Services;
using Tests.Fakes;

namespace Tests;

/// <summary>
/// io.best.agents.events (Synion.Docs#100): the account's told changes as an SSE stream of CloudEvents read from the change stream,
/// on the queries' door, resumed from Last-Event-ID; the history as events. The stream is a fake of the seam, never the broker.
/// </summary>
[TestFixture]
public class EventsTests
{
    private const string Ana = "6f2a1c4e-1111-4bbb-9ccc-000000000001";
    private const string Ben = "6f2a1c4e-2222-4bbb-9ccc-000000000002";
    private const string Stranger = "6f2a1c4e-3333-4bbb-9ccc-000000000003";
    private const string Workspace = "7c1e2d3f-4a5b-4c6d-8e9f-0a1b2c3d4e5f";
    private const string Production = "9d0e1f2a-0000-4000-8000-000000000002";
    private const string BenKey = "ben-secret-key";

    private FakeFeed _feed = null!;
    private FakeDataReader _reader = null!;
    private BaasServerFactory _baas = null!;
    private WebApplicationFactory<Api.Baas.Program> _host = null!;

    [SetUp]
    public void SetUp()
    {
        _reader = new FakeDataReader { FakeUserProfile = new UserProfile { Id = Ana, LicenseName = "Beta", Email = "ana@example.com", Hash = AuthConstants.Sha256Hex("ana-secret-key") } };
        _reader.Profiles[Ben] = new UserProfile { Id = Ben, LicenseName = "Beta", Email = "ben@example.com", Hash = AuthConstants.Sha256Hex(BenKey) };
        _reader.Profiles[Stranger] = new UserProfile { Id = Stranger, LicenseName = "Beta", Email = "s@example.com", Hash = AuthConstants.Sha256Hex("stranger-key") };
        _reader.Profiles[Workspace] = new UserProfile { Id = Workspace, LicenseName = "Beta", Kind = "workspace", Name = "Acme video team", OwnerId = Ana };
        _reader.Members =
        [
            new MemberDto { DocType = "Member", WorkspaceId = Workspace, MemberId = Ana, Email = "ana@example.com", Role = WorkspaceRoles.Owner },
            new MemberDto { DocType = "Member", WorkspaceId = Workspace, MemberId = Ben, Email = "ben@example.com", Role = WorkspaceRoles.Member }
        ];
        _feed = new FakeFeed();
        _baas = new BaasServerFactory(_reader);
        _host = _baas.WithWebHostBuilder(b => b.ConfigureServices(s => { s.RemoveAll<IEventFeed>(); s.AddSingleton<IEventFeed>(_feed); }));
        Api.Baas.Controllers.EventsController.KeepAlive = TimeSpan.FromMilliseconds(200);
    }

    [TearDown]
    public void TearDown()
    {
        Api.Baas.Controllers.EventsController.KeepAlive = TimeSpan.FromSeconds(15);
        _host.Dispose();
        _baas.Dispose();
    }

    private HttpClient As(string key)
    {
        var c = _host.CreateClient();
        c.DefaultRequestHeaders.Add(AuthConstants.ApiKeyHeaderName, key);
        return c;
    }

    [Test]
    public async Task A_member_s_agent_hears_another_member_s_change_as_a_cloud_event_named_by_its_command_s_correlation_id()
    {
        using var ben = As(BenKey);
        await using var stream = await Open(ben, $"/api/best/tenants/{Workspace}/events/stream");
        Assert.That(await stream.Comment(), Does.StartWith(": listening"), "said once the hub listens: what is sent next is heard");
        Assert.That(_feed.Opened.Single(), Is.EqualTo((Workspace, (long?)null)), "the workspace's changes, from now on");

        _feed.Tell("ProductionChanged", new { tenantId = Workspace, projectId = "p1", productionId = Production, @event = "ProductionStartedV1", applies = "2026-10-14T10:00:00Z", correlationId = Production });
        var e = await stream.Event();
        Assert.That((e["specversion"]!.GetValue<string>(), e["type"]!.GetValue<string>(), e["source"]!.GetValue<string>(), e["correlationid"]!.GetValue<string>()),
            Is.EqualTo(("1.0", "ProductionChanged", "io.synion.studio", Production)));
        Assert.That(e["time"]!.GetValue<DateTime>(), Is.EqualTo(new DateTime(2026, 10, 14, 10, 0, 0, DateTimeKind.Utc)));
        Assert.That((e["data"]!["productionId"]!.GetValue<string>(), e["data"]!["correlationId"]), Is.EqualTo((Production, (JsonNode?)null)), "the ids, the correlation once, on the envelope");
        Assert.That((stream.LastId, e["id"]!.GetValue<string>()), Is.EqualTo(("1", "1")), "the event's id is its place in the change stream, and the SSE id");
    }

    [Test]
    public async Task The_filters_keep_the_types_and_the_correlation_asked_for_and_a_wrong_one_is_refused_by_name()
    {
        using var ben = As(BenKey);
        await using var stream = await Open(ben, $"/api/best/tenants/{Workspace}/events/stream?type=PresenceChanged,ProductionChanged&correlationId={Production.ToUpperInvariant()}");
        await stream.Comment();
        _feed.Tell("AssetChanged", new { tenantId = Workspace, correlationId = Production });
        _feed.Tell("ProductionChanged", new { tenantId = Workspace, correlationId = "another" });
        _feed.Tell("ProductionChanged", new { tenantId = Workspace, correlationId = Production, @event = "ProductionRenamedV1" });
        Assert.That((await stream.Event())["data"]!["event"]!.GetValue<string>(), Is.EqualTo("ProductionRenamedV1"));

        var wrong = await ben.GetAsync($"/api/best/tenants/{Workspace}/events/stream?type=ProductionMade");
        Assert.That(wrong.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await wrong.Content.ReadAsStringAsync(), Does.Contain("type: ProductionMade").And.Contain("PresenceChanged"));
        var source = await ben.GetAsync($"/api/best/tenants/{Workspace}/events/stream?source=elsewhere");
        Assert.That(await source.Content.ReadAsStringAsync(), Does.Contain("source:").And.Contain("io.synion.studio"));
    }

    [Test]
    public async Task A_stranger_is_not_let_in_and_the_platform_has_no_stream()
    {
        using var stranger = As("stranger-key");
        // Read whole: every scheme challenges in turn, and the answer is one 401 that says how to get a key, never an aborted one.
        var refused = await stranger.GetAsync($"/api/best/tenants/{Workspace}/events/stream");
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That(await refused.Content.ReadAsStringAsync(), Does.Contain("INVALID_API_KEY"));
        using var platform = As("dev-platform-secret-synion");
        Assert.That((await platform.GetAsync($"/api/best/tenants/{Workspace}/events/stream", HttpCompletionOption.ResponseHeadersRead)).StatusCode, Is.AnyOf(HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden), "the platform's key is nobody's agent");
        Assert.That(_feed.Opened, Is.Empty);
    }

    [Test]
    public async Task A_member_taken_out_or_a_key_replaced_is_closed_at_the_next_keepalive()
    {
        using var ben = As(BenKey);
        await using var stream = await Open(ben, $"/api/best/tenants/{Workspace}/events/stream");
        await stream.Comment();
        _reader.Members.RemoveAll(m => m.MemberId == Ben);
        Assert.That(await stream.Comment(skipKeepAlive: true), Does.Contain("no longer in this workspace"));
        Assert.That(await stream.Ended(), Is.True);

        await using var own = await Open(ben, $"/api/best/tenants/{Ben}/events/stream");
        await own.Comment();
        _reader.Profiles[Ben].Hash = AuthConstants.Sha256Hex("bens-new-key");   // a sign-in at another machine replaced it
        Assert.That(await own.Comment(skipKeepAlive: true), Does.Contain("no longer opens the account"));
    }

    [Test]
    public async Task An_interrupted_stream_says_where_to_resume_and_a_reconnect_reads_on_after_its_last_id()
    {
        using var ben = As(BenKey);
        await using (var stream = await Open(ben, $"/api/best/tenants/{Ben}/events/stream"))
        {
            await stream.Comment();
            _feed.Tell("ProjectChanged", new { tenantId = Ben, projectId = "p1" });
            _feed.Tell("ProjectChanged", new { tenantId = Ben, projectId = "p2" });
            await stream.Event();
            await stream.Event();
            _feed.Close();   // the broker restarted
            Assert.That(await stream.Comment(skipKeepAlive: true), Does.Contain("open it again with Last-Event-ID: 2"));
        }

        var request = new HttpRequestMessage(HttpMethod.Get, $"/api/best/tenants/{Ben}/events/stream");
        request.Headers.Add("Last-Event-ID", "2");
        using var again = await ben.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        Assert.That(again.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(_feed.Opened[^1], Is.EqualTo((Ben, (long?)2)), "read on after the last id given");

        var wrong = new HttpRequestMessage(HttpMethod.Get, $"/api/best/tenants/{Ben}/events/stream");
        wrong.Headers.Add("Last-Event-ID", "a-guid-from-elsewhere");
        using var refused = await ben.SendAsync(wrong, HttpCompletionOption.ResponseHeadersRead);
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await refused.Content.ReadAsStringAsync(), Does.Contain("Last-Event-ID"));
    }

    [Test]
    public async Task A_person_holds_a_few_streams_never_one_per_stray_reconnect()
    {
        using var ben = As(BenKey);
        var open = new List<Sse>();
        for (var i = 0; i < Api.Baas.Controllers.EventStreams.PerPerson; i++)
        {
            open.Add(await Open(ben, $"/api/best/tenants/{Ben}/events/stream"));
            await open[^1].Comment();
        }
        var fifth = await ben.GetAsync($"/api/best/tenants/{Ben}/events/stream", HttpCompletionOption.ResponseHeadersRead);
        Assert.That(fifth.StatusCode, Is.EqualTo(HttpStatusCode.TooManyRequests));
        Assert.That(await fifth.Content.ReadAsStringAsync(), Does.Contain("TOO_MANY_STREAMS").And.Contain("close one"));
        foreach (var s in open) await s.DisposeAsync();
    }

    [Test]
    public async Task The_history_is_served_as_events_with_the_correlation_id_of_each_command()
    {
        _reader.Changes =
        [
            new ChangeDto { Id = "change:a", DocType = "Change", TenantId = Workspace, CreatedAt = new DateTime(2026, 10, 14, 9, 0, 0, DateTimeKind.Utc), SenderId = Ana, SenderKind = "agent", CommandType = "StartProduction", EventType = "ProductionStartedV1", ProductionId = Production, CorrelationId = Production },
            new ChangeDto { Id = "change:b", DocType = "Change", TenantId = Workspace, CreatedAt = new DateTime(2026, 10, 14, 8, 0, 0, DateTimeKind.Utc), SenderId = Ben, SenderKind = "page", CommandType = "StartProject", EventType = "ProjectStartedV1", CorrelationId = "p1" }
        ];
        using var ben = As(BenKey);
        var r = await ben.GetAsync($"/api/best/tenants/{Workspace}/events?correlationId={Production}");
        var body = await r.Content.ReadAsStringAsync();
        Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.OK), body);
        var e = JsonNode.Parse(body)!["events"]!.AsArray().Single()!;
        Assert.That((e["type"]!.GetValue<string>(), e["correlationid"]!.GetValue<string>(), e["data"]!["command"]!.GetValue<string>(), e["data"]!["who"]!["email"]!.GetValue<string>()),
            Is.EqualTo(("ProductionStartedV1", Production, "StartProduction", "ana@example.com")));
        Assert.That((await ben.GetAsync($"/api/best/tenants/{Workspace}/events?after=x")).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "one page, said");
        Assert.That(e["id"]!.GetValue<string>(), Does.Match("^[0-9a-f]{32}$").And.Not.Contain("change:"), "never the document's own id, which names the stream it was recorded on");
        Assert.That(e["id"]!.GetValue<string>(), Is.EqualTo(Services.Queries.HistoryQueries.OpaqueId("change:a")), "stable across reads");
    }

    [Test]
    public async Task The_account_s_manifest_declares_the_events_capability_with_its_sse_push()
    {
        using var ben = As(BenKey);
        var manifest = JsonNode.Parse(await (await ben.GetAsync($"/.well-known/best/{Ben}")).Content.ReadAsStringAsync())!;
        var events = manifest["best"]!["capabilities"]!.AsArray().Single(c => c!["name"]!.GetValue<string>() == "io.best.agents.events")!;
        Assert.That(events["push"]!["sse"]!.GetValue<bool>(), Is.True);
        Assert.That(events["endpoints"]!.AsArray().Select(p => p!["path"]!.GetValue<string>()), Is.EquivalentTo(new[] { "/events", "/events/stream" }));
    }

    [Test]
    public async Task A_member_taken_out_of_a_busy_workspace_is_closed_all_the_same()
    {
        using var ben = As(BenKey);
        await using var stream = await Open(ben, $"/api/best/tenants/{Workspace}/events/stream");
        await stream.Comment();
        using var busy = new CancellationTokenSource();
        // A change every 50 ms, four times a keepalive: the door asks again whatever flows.
        var telling = Task.Run(async () => { while (!busy.IsCancellationRequested) { _feed.Tell("AssetChanged", new { tenantId = Workspace }); await Task.Delay(50); } });
        _reader.Members.RemoveAll(m => m.MemberId == Ben);
        Assert.That(await stream.Comment(skipKeepAlive: true), Does.Contain("no longer in this workspace"));
        busy.Cancel();
        await telling;
    }

    [Test]
    public async Task A_stream_opened_with_an_access_token_ends_when_the_token_does()
    {
        var token = Api.Baas.Auth.BestAccessToken.Issue(Ben, TimeSpan.FromSeconds(3), "dev-best-token-signing-secret-synion", DateTimeOffset.UtcNow);
        using var c = _host.CreateClient();
        c.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        await using var stream = await Open(c, $"/api/best/tenants/{Ben}/events/stream");
        await stream.Comment();
        Assert.That(await stream.Comment(skipKeepAlive: true), Does.Contain("access token that opened this stream has expired"));
    }

    [Test]
    public async Task An_id_past_the_last_one_is_refused_and_a_stream_that_cannot_be_opened_says_what_to_do()
    {
        using var ben = As(BenKey);
        var huge = new HttpRequestMessage(HttpMethod.Get, $"/api/best/tenants/{Ben}/events/stream");
        huge.Headers.Add("Last-Event-ID", long.MaxValue.ToString());
        using var refused = await ben.SendAsync(huge);
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));

        _feed.Down = true;
        using var down = await ben.GetAsync($"/api/best/tenants/{Ben}/events/stream");
        Assert.That(down.StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable));
        Assert.That(await down.Content.ReadAsStringAsync(), Does.Contain("read with the queries"));
    }

    [Test]
    public async Task A_stream_interrupted_before_any_change_says_to_read_the_account_again()
    {
        using var ben = As(BenKey);
        await using var stream = await Open(ben, $"/api/best/tenants/{Ben}/events/stream");
        await stream.Comment();
        _feed.Close();
        Assert.That(await stream.Comment(skipKeepAlive: true), Does.Contain("read the account again with the queries"));
    }

    [Test]
    public async Task The_history_s_filters_search_past_the_page_and_an_empty_filter_is_none()
    {
        var older = Guid.NewGuid().ToString();
        _reader.Changes = Enumerable.Range(0, 60).Select(i => new ChangeDto { Id = $"change:n{i}", DocType = "Change", TenantId = Ben, CreatedAt = new DateTime(2026, 10, 14, 10, 0, 0, DateTimeKind.Utc).AddMinutes(-i), SenderId = Ben, SenderKind = "agent", CommandType = "RenameProject", EventType = "ProjectRenamedV1", CorrelationId = "p1" })
            .Append(new ChangeDto { Id = "change:old", DocType = "Change", TenantId = Ben, CreatedAt = new DateTime(2026, 10, 13, 10, 0, 0, DateTimeKind.Utc), SenderId = Ben, SenderKind = "agent", CommandType = "StartProduction", EventType = "ProductionStartedV1", CorrelationId = older })
            .ToList();
        using var ben = As(BenKey);
        var found = JsonNode.Parse(await (await ben.GetAsync($"/api/best/tenants/{Ben}/events?correlationId={older}&limit=10")).Content.ReadAsStringAsync())!["events"]!.AsArray();
        Assert.That(found.Select(e => e!["type"]!.GetValue<string>()), Is.EqualTo(new[] { "ProductionStartedV1" }), "the 61st change, past the page of 10");
        var page = JsonNode.Parse(await (await ben.GetAsync($"/api/best/tenants/{Ben}/events?type=&limit=10")).Content.ReadAsStringAsync())!["events"]!.AsArray();
        Assert.That(page, Has.Count.EqualTo(10), "an empty type is no filter, and the limit holds");
    }

    [Test]
    public void A_change_that_names_no_time_is_dated_when_it_was_appended_never_when_it_is_read()
    {
        var appended = new DateTime(2026, 10, 14, 9, 0, 0, DateTimeKind.Utc);
        var envelope = BestEvents.Envelope(new ToldChange("PresenceChanged", JsonSerializer.SerializeToElement(new { tenantId = Ben }), 7, appended));
        Assert.That(DateTime.Parse(envelope["time"]!.GetValue<string>(), null, System.Globalization.DateTimeStyles.AdjustToUniversal), Is.EqualTo(appended));
    }

    private static async Task<Sse> Open(HttpClient c, string url)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.ParseAdd("text/event-stream");
        var response = await c.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), await (response.IsSuccessStatusCode ? Task.FromResult("") : response.Content.ReadAsStringAsync()));
        Assert.That(response.Content.Headers.ContentType?.MediaType, Is.EqualTo("text/event-stream"));
        return new Sse(response, new StreamReader(await response.Content.ReadAsStreamAsync()));
    }

    /// <summary>The stream as a client reads it: comments, and events of an id and a data line.</summary>
    private sealed class Sse(HttpResponseMessage response, StreamReader reader) : IAsyncDisposable
    {
        public string? LastId { get; private set; }

        /// <summary>One deadline for the whole wait: keepalives keep a stream talking, so a per-line timeout would wait forever.</summary>
        private static CancellationTokenSource Deadline() => new(TimeSpan.FromSeconds(10));

        private Task<string?> Line(CancellationToken ct) => reader.ReadLineAsync(ct).AsTask();

        public async Task<string> Comment(bool skipKeepAlive = false)
        {
            using var deadline = Deadline();
            while (true)
            {
                var line = await Line(deadline.Token) ?? throw new AssertionException("the stream ended");
                if (line.StartsWith(':') && !(skipKeepAlive && line.StartsWith(": keepalive"))) return line;
            }
        }

        public async Task<JsonNode> Event()
        {
            using var deadline = Deadline();
            while (true)
            {
                var line = await Line(deadline.Token) ?? throw new AssertionException("the stream ended");
                if (line.StartsWith("id: ")) LastId = line[4..];
                if (line.StartsWith("data: ")) return JsonNode.Parse(line[6..])!;
            }
        }

        public async Task<bool> Ended()
        {
            using var deadline = Deadline();
            while (await Line(deadline.Token) is { } line)
                if (line.StartsWith("data: ")) return false;
            return true;
        }

        public ValueTask DisposeAsync()
        {
            reader.Dispose();
            response.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeFeed : IEventFeed
    {
        private readonly List<Channel<ToldChange>> _open = [];
        private long _offset;
        public List<(string Tenant, long? After)> Opened { get; } = [];
        public bool IsOn => true;
        /// <summary>The broker cannot be reached.</summary>
        public bool Down { get; set; }

        public Task<IEventSubscription> OpenAsync(string tenantId, long? after, CancellationToken ct)
        {
            if (Down) throw new InvalidOperationException("None of the specified endpoints were reachable");
            var channel = Channel.CreateUnbounded<ToldChange>();
            lock (_open) { _open.Add(channel); Opened.Add((tenantId, after)); }
            return Task.FromResult<IEventSubscription>(new Subscription(channel.Reader));
        }

        /// <summary>A change appended to the stream: the next offset, to every reader (the door filters by account).</summary>
        public void Tell(string type, object data)
        {
            var element = JsonSerializer.SerializeToElement(data);
            var offset = Interlocked.Increment(ref _offset);
            lock (_open) foreach (var c in _open) c.Writer.TryWrite(new ToldChange(type, element, offset));
        }

        /// <summary>The stream was interrupted (the broker restarted): every reader ends.</summary>
        public void Close()
        {
            lock (_open) foreach (var c in _open) c.Writer.TryComplete();
        }

        private sealed class Subscription(ChannelReader<ToldChange> changes) : IEventSubscription
        {
            public ChannelReader<ToldChange> Changes => changes;
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
