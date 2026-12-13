using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Windlet.Api.Middleware;
using Windlet.Contracts;
using Windlet.DataReader.Elastic;

namespace Windlet.Tests;

/// <summary>
/// A workspace's memories (Windlet.Ui#277): remember and forget go on a workspace's route to Windlet.Memorising with the workspace and who
/// sent them, and recall-memories reads them back there, oldest first and a page at a time, live unless asked.
/// </summary>
[TestFixture]
public class MemoryTests
{
    private const string Issue = "https://git.example.org/team/app/issues/12";
    private const string First = "0f8e7d6c-5b4a-4392-8170-6f5e4d3c2b1a";
    private const string Second = "1a2b3c4d-5e6f-4a8b-9c0d-1e2f3a4b5c6d";
    private static readonly DateTime T0 = new(2026, 12, 13, 9, 0, 0, DateTimeKind.Utc);

    private WindletServerFactory _factory = null!;
    private string _owner = null!, _workspace = null!;
    private HttpClient _agent = null!;

    [SetUp]
    public async Task SetUp()
    {
        _factory = new WindletServerFactory();
        _owner = Guid.NewGuid().ToString();
        _agent = _factory.WithKey(await Testbed.KeyFor(_factory, _owner));
        _factory.Accounting.SetEmail(_owner, "owner@example.test");
        _workspace = (await Created(await Send(_owner, "create-workspace", "CreateWorkspace", new { TenantId = _owner, Name = "Acme" }))).GetProperty("id").GetString()!;
    }

    [TearDown]
    public void TearDown()
    {
        _agent.Dispose();
        _factory.Dispose();
    }

    private Task<HttpResponseMessage> Send(string tenant, string schema, string type, object data) =>
        _agent.PostAsync($"/api/best/tenants/{tenant}/commands", Testbed.Envelope(schema, type, data));

    private Task<HttpResponseMessage> Query(string tenant, string query) => _agent.GetAsync($"/api/best/tenants/{tenant}/queries/{query}");

    private static async Task<JsonElement> Created(HttpResponseMessage response)
    {
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Created), await response.Content.ReadAsStringAsync());
        return await Testbed.Json(response);
    }

    private async Task<JsonElement> Read(string query)
    {
        var response = await Query(_workspace, query);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), await response.Content.ReadAsStringAsync());
        return await Testbed.Json(response);
    }

    private static object Remember(string id, string? supersedes = null, string kind = "reasoning") => new
    {
        MemoryId = id, Project = "windlet", Issue, Change = new[] { "https://git.example.org/team/app/commit/0123456789abcdef0123456789abcdef01234567" }, Kind = kind,
        Content = "Kept the parser pure: the clock is passed in.", Tags = new[] { "testing", "deploy-local" }, Supersedes = supersedes
    };

    private static Memory Memory(string id, int seconds, string status = "live", string kind = "lesson", string issue = Issue, string[]? tags = null) =>
        new(id, status, issue, "windlet", kind, status == "refused" ? null : "words", tags ?? [], [], null, null, null, null, null, "acct-x", "agent", "laptop",
            T0.AddSeconds(seconds), T0.AddSeconds(seconds), "");

    private static string[] Ids(JsonElement page) => page.GetProperty("memories").EnumerateArray().Select(m => m.GetProperty("memory_id").GetString()!).ToArray();

    [Test]
    public async Task Remember_on_a_workspaces_route_reaches_memorising_with_the_workspace_and_its_sender_and_is_recalled()
    {
        await Created(await Send(_workspace, "remember", "Remember", Remember(First)));
        var sent = _factory.Memorising.Received.Single();
        var data = (JsonObject)sent.Data!;
        Assert.Multiple(() =>
        {
            Assert.That((sent.Source?.ToString(), sent.DataSchema?.ToString()), Is.EqualTo(("memorising", "remember/1.0")));
            Assert.That(data["TenantId"]!.GetValue<string>(), Is.EqualTo(_workspace), "the edge writes the workspace the route names");
            Assert.That((data["SenderId"]!.GetValue<string>(), data["SenderKind"]!.GetValue<string>()), Is.EqualTo((_owner, "agent")));
            Assert.That(data.Select(f => f.Key).Where(k => !k.StartsWith("Sender")).Order(), Is.EqualTo(new[] { "Change", "Content", "Issue", "Kind", "MemoryId", "Project", "Tags", "TenantId" }));
        });

        var memory = (await Read("recall-memories")).GetProperty("memories").EnumerateArray().Single();
        Assert.That((memory.GetProperty("status").GetString(), memory.GetProperty("content").GetString(), memory.GetProperty("tags")[1].GetString(), memory.GetProperty("author").GetProperty("id").GetString()),
            Is.EqualTo(("live", "Kept the parser pure: the clock is passed in.", "deploy-local", _owner)));

        await Created(await Send(_workspace, "remember", "Remember", Remember(Second, supersedes: First)));
        Assert.That(Ids(await Read("recall-memories")), Is.EqualTo(new[] { Second }), "a correction supersedes the memory it names");
        await Created(await Send(_workspace, "forget", "Forget", new { Issue, MemoryId = Second, Reason = "wrong after all" }));
        Assert.That(Ids(await Read("recall-memories?status=all")), Is.EqualTo(new[] { First, Second }));
        Assert.That(_factory.Memorising.Received.Select(r => r.DataSchema!.ToString()), Is.EqualTo(new[] { "remember/1.0", "remember/1.0", "forget/1.0" }));
    }

    [Test]
    public async Task Memories_are_a_workspaces_so_a_persons_own_route_takes_and_reads_none()
    {
        var refused = await Send(_owner, "remember", "Remember", Remember(First));
        Assert.That(refused.StatusCode, Is.Not.EqualTo(HttpStatusCode.Created), await refused.Content.ReadAsStringAsync());
        var read = await Query(_owner, "recall-memories");
        Assert.That(read.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await read.Content.ReadAsStringAsync(), Does.Contain("workspace's route"));
        Assert.That(_factory.Memorising.Received, Is.Empty);
    }

    [Test]
    public async Task A_remember_outside_its_schema_is_refused_by_the_field_and_never_sent()
    {
        var response = await Send(_workspace, "remember", "Remember", new { MemoryId = First, Project = "windlet", Issue, Kind = "musing", Content = "x" });
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await response.Content.ReadAsStringAsync(), Does.Contain("Kind"));
        var tooManyTags = await Send(_workspace, "remember", "Remember", new { MemoryId = First, Project = "windlet", Issue, Kind = "lesson", Content = "x", Tags = new[] { "a-tag-longer-than-twenty-four" } });
        Assert.That(tooManyTags.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "a tag is at most 24 characters, so eight fit the index's keyword");
        var bareSha = await Send(_workspace, "remember", "Remember", new { MemoryId = First, Project = "windlet", Issue, Kind = "lesson", Content = "x", Change = new[] { "0123456789abcdef0123456789abcdef01234567" } });
        Assert.That(bareSha.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "a bare SHA names no repository");
        Assert.That(await bareSha.Content.ReadAsStringAsync(), Does.Contain("Change"));
        Assert.That(_factory.Memorising.Received, Is.Empty);
    }

    [Test]
    public async Task Recall_filters_and_pages_oldest_first()
    {
        const string third = "2b3c4d5e-6f7a-4b8c-9d0e-1f2a3b4c5d6e";
        const string other = "https://github.com/team/other/issues/3";
        _factory.Memorising.Add(_workspace, Memory(First, 0, tags: ["testing"]));
        _factory.Memorising.Add(_workspace, Memory(Second, 1, kind: "reasoning"));
        _factory.Memorising.Add(_workspace, Memory(third, 2, issue: other, tags: ["testing"]));
        _factory.Memorising.Add(_workspace, Memory("3c4d5e6f-7a8b-4c9d-8e0f-1a2b3c4d5e6f", 3, status: "refused"));
        _factory.Memorising.Add(_owner, Memory("4d5e6f7a-8b9c-4d0e-9f1a-2b3c4d5e6f7a", 4));

        var page = await Read("recall-memories?limit=2");
        Assert.That(Ids(page), Is.EqualTo(new[] { First, Second }));
        var next = page.GetProperty("next").GetString()!;
        var rest = await Read($"recall-memories?limit=2&after={Uri.EscapeDataString(next)}");
        Assert.That((Ids(rest), rest.GetProperty("next").ValueKind), Is.EqualTo((new[] { third }, JsonValueKind.Null)), "live only, and none of another account's");

        Assert.That(Ids(await Read("recall-memories?tag=testing")), Is.EqualTo(new[] { First, third }));
        Assert.That(Ids(await Read($"recall-memories?issue={Uri.EscapeDataString(other)}")), Is.EqualTo(new[] { third }));
        Assert.That(Ids(await Read("recall-memories?kind=reasoning")), Is.EqualTo(new[] { Second }));
        var refused = (await Read("recall-memories?status=refused")).GetProperty("memories").EnumerateArray().Single();
        Assert.That((refused.GetProperty("status").GetString(), refused.GetProperty("content").ValueKind), Is.EqualTo(("refused", JsonValueKind.Null)));
        Assert.That((await Query(_workspace, "recall-memories?status=lost")).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
    }

    [Test]
    public async Task The_projects_a_workspaces_memories_are_under_are_listed_most_first_with_how_many_are_live()
    {
        _factory.Memorising.Add(_workspace, Memory(First, 0) with { Project = "dotquant" });
        _factory.Memorising.Add(_workspace, Memory(Second, 1));
        _factory.Memorising.Add(_workspace, Memory("2b3c4d5e-6f7a-4b8c-9d0e-1f2a3b4c5d6e", 2, status: "superseded"));
        _factory.Memorising.Add(_workspace, Memory("3c4d5e6f-7a8b-4c9d-8e0f-1a2b3c4d5e6f", 3, status: "refused") with { Project = null });
        _factory.Memorising.Add(_owner, Memory("4d5e6f7a-8b9c-4d0e-9f1a-2b3c4d5e6f7a", 4) with { Project = "sudio" });

        var projects = (await Read("list-memory-projects")).GetProperty("projects").EnumerateArray()
            .Select(p => (p.GetProperty("project").GetString(), p.GetProperty("memories").GetInt64(), p.GetProperty("live").GetInt64())).ToArray();
        Assert.That(projects, Is.EqualTo(new[] { ((string?)"windlet", 2L, 1L), ("dotquant", 1L, 1L) }), "a refusal names no project, and another account's are not read");
        var onPerson = await Query(_owner, "list-memory-projects");
        Assert.That(onPerson.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await onPerson.Content.ReadAsStringAsync(), Does.Contain("workspace's route"));
        _factory.Memorising.Unreadable = true;
        Assert.That((await Query(_workspace, "list-memory-projects")).StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable));
    }

    [Test]
    public async Task Memories_that_cannot_be_read_are_a_503()
    {
        _factory.Memorising.Unreadable = true;
        Assert.That((await Query(_workspace, "recall-memories")).StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable));
    }

    [Test]
    public void The_cursor_is_the_instant_to_the_millisecond_and_the_documents_id()
    {
        var at = new DateTime(2026, 12, 13, 9, 0, 0, 123, DateTimeKind.Utc).AddTicks(4567);
        var cursor = ElasticMemoryStore.CursorOf(at, "memory:abc:0f8e");
        Assert.That(cursor, Is.EqualTo("1797152400123_memory:abc:0f8e"));
        Assert.That(ElasticMemoryStore.Cursor(cursor), Is.EqualTo(((DateTime At, string Id)?)(at.AddTicks(-4567), "memory:abc:0f8e")));
        Assert.That(ElasticMemoryStore.Cursor("nope"), Is.Null);
        Assert.That(ElasticMemoryStore.Cursor("9999999999999_memory:abc:0f8e")?.At.Year, Is.EqualTo(2286), "the longest cursor the query takes is a date");
    }

    [Test]
    public async Task A_cursor_past_any_date_is_refused_by_its_field_not_a_503()
    {
        var response = await Query(_workspace, "recall-memories?after=99999999999999_memory:abc:0f8e");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await response.Content.ReadAsStringAsync(), Does.Contain("after"));
    }

    [Test]
    public void What_a_workspace_remembers_is_never_in_the_request_log()
    {
        const string body = """{"data":{"Issue":"https://git.example/x/1","Content":"the key is \"sk-1\", and more","Kind":"lesson"}}""";
        var logged = RequestLoggingMiddleware.SafeBody(body);
        Assert.That(logged, Does.Not.Contain("sk-1").And.Not.Contain("and more").And.Contain("\"Content\":\"[REDACTED]\"").And.Contain("lesson"));
    }
}
