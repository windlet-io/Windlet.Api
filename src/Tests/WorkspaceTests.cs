using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.IdentityModel.JsonWebTokens;
using Windlet.Api.Controllers;
using Windlet.Contracts;
using Windlet.Contracts.Model.Platform;
using Windlet.Services;

namespace Windlet.Tests;

/// <summary>
/// A workspace through the real pipeline (Windlet.Ui#93): an owner, a member and a stranger, each with their own account and key, and
/// Windlet.Accounting and the Synchroniser's documents faked behind the API's seams. Who opens its route, what each may send and is
/// offered, what the edge writes and refuses in words, and that everything on the route is the workspace's.
/// </summary>
[TestFixture]
public class WorkspaceTests
{
    private const string OwnerEmail = "owner@example.test";
    private const string MemberEmail = "maria@example.test";
    private const string StrangerEmail = "stranger@example.test";

    private WindletServerFactory _factory = null!;
    private string _owner = null!, _member = null!, _stranger = null!;
    private string _ownerKey = null!, _memberKey = null!, _strangerKey = null!;
    private HttpClient _ownerAgent = null!, _memberAgent = null!, _strangerAgent = null!;

    [SetUp]
    public async Task SetUp()
    {
        _factory = new WindletServerFactory();
        (_owner, _ownerKey, _ownerAgent) = await Person(OwnerEmail);
        (_member, _memberKey, _memberAgent) = await Person(MemberEmail);
        (_stranger, _strangerKey, _strangerAgent) = await Person(StrangerEmail);
    }

    [TearDown]
    public void TearDown()
    {
        _ownerAgent.Dispose();
        _memberAgent.Dispose();
        _strangerAgent.Dispose();
        _factory.Dispose();
    }

    private async Task<(string Id, string Key, HttpClient Agent)> Person(string email)
    {
        var id = Guid.NewGuid().ToString();
        var key = await Testbed.KeyFor(_factory, id);
        _factory.Accounting.SetEmail(id, email);
        return (id, key, _factory.WithKey(key));
    }

    private static string Route(string tenant) => $"/api/best/tenants/{tenant}";

    private static Task<HttpResponseMessage> Send(HttpClient client, string tenant, string schema, string type, object data) =>
        client.PostAsync($"{Route(tenant)}/commands", Testbed.Envelope(schema, type, data));

    private static async Task<JsonElement> Created(HttpResponseMessage response)
    {
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Created), await response.Content.ReadAsStringAsync());
        return await Testbed.Json(response);
    }

    private static async Task<string> Refused(HttpResponseMessage response, HttpStatusCode status)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.That(response.StatusCode, Is.EqualTo(status), body);
        return JsonDocument.Parse(body).RootElement.GetProperty("error").GetProperty("message").GetString()!;
    }

    private static async Task<JsonElement> Read(HttpClient client, string tenant, string query)
    {
        var response = await client.GetAsync($"{Route(tenant)}/queries/{query}");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), await response.Content.ReadAsStringAsync());
        return await Testbed.Json(response);
    }

    private async Task<string> CreateAsync(string name = "Acme Robotics") =>
        (await Created(await Send(_ownerAgent, _owner, "create-workspace", "CreateWorkspace", new { TenantId = _owner, Name = name }))).GetProperty("id").GetString()!;

    private async Task<string> InviteAsync(string workspace, string email, HttpClient? by = null)
    {
        await Created(await Send(by ?? _ownerAgent, workspace, "invite-member", "InviteMember", new { TenantId = workspace, Email = email }));
        var waiting = (await Read(by ?? _ownerAgent, workspace, "list-workspace-members")).GetProperty("invitations").EnumerateArray();
        return waiting.Single(i => i.GetProperty("email").GetString() == email).GetProperty("invitation_id").GetString()!;
    }

    private async Task<string> WithMemberAsync()
    {
        var workspace = await CreateAsync();
        var invitation = await InviteAsync(workspace, MemberEmail);
        await Created(await Send(_memberAgent, _member, "accept-invitation", "AcceptInvitation", new { TenantId = _member, InvitationId = invitation }));
        return workspace;
    }

    private static async Task<string[]> Catalogue(HttpClient client, string tenant) =>
        (await Testbed.Json(await client.GetAsync($"{Route(tenant)}/commands"))).GetProperty("commands").EnumerateArray().Select(c => c.GetProperty("schema").GetString()!).ToArray();

    private static StringContent RunJob(string tenant, string model = Testbed.OwnModel) =>
        Testbed.Envelope("run-job", "RunJob", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = tenant, Model = model, Image = "busybox:1.36" });

    // ── opening one ──

    [Test]
    public async Task A_workspace_takes_a_name_alone_and_reads_on_get_account_list_workspaces_and_the_tenants_root()
    {
        var workspace = await CreateAsync();

        Assert.That(_factory.Accounting.Sent.Last().Data!.ToString(), Does.Contain(OwnerEmail), "the owner's address, from their account");
        var mine = await Read(_ownerAgent, _owner, "get-account");
        Assert.That(mine.GetProperty("kind").GetString(), Is.EqualTo("individual"));
        var listed = mine.GetProperty("workspaces").EnumerateArray().Single();
        Assert.That((listed.GetProperty("workspace_id").GetString(), listed.GetProperty("name").GetString(), listed.GetProperty("role").GetString()), Is.EqualTo((workspace, "Acme Robotics", "owner")));

        var its = await Read(_ownerAgent, workspace, "get-account");
        Assert.That((its.GetProperty("kind").GetString(), its.GetProperty("name").GetString(), its.GetProperty("owner_id").GetString(), its.GetProperty("role").GetString()),
            Is.EqualTo(("workspace", "Acme Robotics", _owner, "owner")));

        var list = await Read(_ownerAgent, _owner, "list-workspaces");
        Assert.That(list.GetProperty("personal").GetProperty("tenant_id").GetString(), Is.EqualTo(_owner));
        Assert.That(list.GetProperty("workspaces").EnumerateArray().Single().GetProperty("workspace_id").GetString(), Is.EqualTo(workspace));

        var root = await Testbed.Json(await _ownerAgent.GetAsync("/api/best/tenants"));
        Assert.That(root.GetProperty("tenants").EnumerateArray().Select(t => t.GetProperty("tenant_id").GetString()), Is.EqualTo(new[] { _owner, workspace }));
    }

    [Test]
    public async Task List_workspaces_says_how_many_machines_each_workspace_has_and_how_many_are_up()
    {
        var lab = await CreateAsync("Lab");
        var empty = await CreateAsync("Paperwork");
        using var owner = _factory.WithSession(_owner);
        foreach (var node in new[] { "gpu-a", "gpu-b", "gpu-c" })
            await Created(await Send(owner, lab, "register-node", "RegisterNode", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = lab, Name = node }));
        _factory.Market.Up(lab, "gpu-a");
        await Created(await Send(owner, lab, "revoke-node-key", "RevokeNodeKey", new { TenantId = lab, Node = "gpu-c" }));

        var listed = (await Read(_ownerAgent, _owner, "list-workspaces")).GetProperty("workspaces").EnumerateArray()
            .ToDictionary(w => w.GetProperty("name").GetString()!, w => (w.GetProperty("machines").GetInt32(), w.GetProperty("machines_up").GetInt32()));
        Assert.That(listed["Lab"], Is.EqualTo((2, 1)), "a node whose key is revoked is no machine of the team's (Windlet.Ui#192)");
        Assert.That(listed["Paperwork"], Is.EqualTo((0, 0)), "an agent told to use the team's GPU sees where none is");
        var described = (await Testbed.Json(await _ownerAgent.GetAsync($"{Route(_owner)}/queries/list-workspaces/1.0"))).ToString();
        Assert.That(described, Does.Contain("draining").And.Contain("get-menu"), "up is not free: a draining machine takes no job, and get-menu says what is");

        _factory.Market.Readable = false;
        Assert.That((await _ownerAgent.GetAsync($"{Route(_owner)}/queries/list-workspaces")).StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable), "never a 0 the store did not say");
    }

    [Test]
    public async Task List_workspaces_says_the_work_going_on_in_each_workspace_its_orders_waiting_and_placed_and_its_machines_being_brought_on()
    {
        var lab = await CreateAsync("Lab");
        await CreateAsync("Paperwork");
        var (_, node, _) = await Testbed.OwnCardFor(_factory, lab);
        async Task<Dictionary<string, (int Queued, int Running, int Onboarding)>> Going() =>
            (await Read(_ownerAgent, _owner, "list-workspaces")).GetProperty("workspaces").EnumerateArray()
                .ToDictionary(w => w.GetProperty("name").GetString()!, w => (w.GetProperty("orders_queued").GetInt32(), w.GetProperty("orders_running").GetInt32(), w.GetProperty("machines_onboarding").GetInt32()));
        Assert.That((await Going())["Lab"], Is.EqualTo((0, 0, 0)));

        var first = (await Created(await _ownerAgent.PostAsync($"{Route(lab)}/commands", RunJob(lab)))).GetProperty("id").GetString()!;
        await Created(await _ownerAgent.PostAsync($"{Route(lab)}/commands", RunJob(lab)));
        await Created(await Send(_ownerAgent, lab, "onboard-node", "OnboardNode", new { Name = "rented-1" }));
        _factory.Market.Place(first, lab, node);
        _factory.Market.Start(first);

        var going = await Going();
        Assert.That(going["Lab"], Is.EqualTo((1, 1, 1)), "one order waits, one runs, one machine has not joined yet (Windlet.Ui#240)");
        Assert.That(going["Paperwork"], Is.EqualTo((0, 0, 0)), "the person sees which workspace the work is in");

        _factory.Market.Node(lab, "rented-1")!.ExpiresAt = DateTime.UtcNow.AddMinutes(-1);
        Assert.That((await Going())["Lab"].Onboarding, Is.Zero, "a machine whose startup script no longer works is not being brought on");
    }

    [Test]
    public async Task Leaving_removing_and_closing_answer_only_once_list_workspaces_no_longer_names_the_workspace()
    {
        var workspace = await WithMemberAsync();
        WorkspaceMember Held(string person) => new() { WorkspaceId = workspace, MemberId = person, Role = WorkspaceRoles.Member, WorkspaceName = "Acme Robotics" };

        // The person's own list is a second document, read by a search that lags the first: held back, the command is not confirmed (Windlet.Ui#243).
        _factory.Accounting.MembershipsHeld.Add(Held(_member));
        Assert.That(await Refused(await Send(_ownerAgent, workspace, "remove-member", "RemoveMember", new { TenantId = workspace, MemberId = _member }), HttpStatusCode.ServiceUnavailable), Does.Contain("not confirmed yet"));
        _factory.Accounting.MembershipsHeld.Clear();
        Assert.That((await Read(_memberAgent, _member, "list-workspaces")).GetProperty("workspaces").GetArrayLength(), Is.Zero);

        _factory.Accounting.MembershipsHeld.Add(Held(_owner));
        Assert.That(await Refused(await Send(_ownerAgent, workspace, "close-workspace", "CloseWorkspace", new { TenantId = workspace }), HttpStatusCode.ServiceUnavailable), Does.Contain("not confirmed yet"),
            "closed, but its owner would still read it on list-workspaces");
        _factory.Accounting.MembershipsHeld.Clear();
        Assert.That((await Read(_ownerAgent, _owner, "list-workspaces")).GetProperty("workspaces").GetArrayLength(), Is.Zero);
    }

    [Test]
    public async Task An_order_taken_in_a_workspace_is_told_on_its_persons_own_stream_as_the_work_going_on_there()
    {
        var lab = await CreateAsync("Lab");
        await Testbed.OwnCardFor(_factory, lab);
        var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var told = Testbed.ReadStreamAsync(_ownerAgent, $"{Route(_owner)}/events/stream",
            e => e.Any(x => x.Type() == LiveTelemetry.WorkspacesType && x.Data.GetProperty("data").GetProperty("workspaces").EnumerateArray().Any(w => w.GetProperty("orders_queued").GetInt32() == 1)),
            TimeSpan.FromSeconds(20), telemetry: true, opened: opened, opensOn: e => e.Type() == LiveTelemetry.MenuType);
        await Task.WhenAny(opened.Task, told, Task.Delay(TimeSpan.FromSeconds(10)));

        var queued = (await Created(await _ownerAgent.PostAsync($"{Route(lab)}/commands", RunJob(lab)))).GetProperty("id").GetString()!;
        // As the Synchroniser tells the admin feed an order's fact, naming its account: what the host reads workspaces on.
        _factory.Events.Tell(AdminFeed.Tenant, "JobQueued", new JsonObject { ["account"] = lab, ["order"] = queued }, queued);

        var workspaces = (await told).Last(e => e.Type() == LiveTelemetry.WorkspacesType);
        Assert.That(workspaces.Data.TryGetProperty("id", out _), Is.False, "telemetry, no id");
        var mine = workspaces.Data.GetProperty("data").GetProperty("workspaces").EnumerateArray().Single();
        Assert.That((mine.GetProperty("workspace_id").GetString(), mine.GetProperty("name").GetString(), mine.GetProperty("orders_queued").GetInt32()), Is.EqualTo((lab, "Lab", 1)), "as list-workspaces answers it (Windlet.Ui#240)");
    }

    [Test]
    public async Task A_fact_on_one_account_makes_no_read_for_someone_listening_who_is_in_no_workspace_of_it()
    {
        var lab = await CreateAsync("Lab");
        await Testbed.OwnCardFor(_factory, lab);
        Task<List<Testbed.SseEvent>> Listen(HttpClient agent, string person, Func<List<Testbed.SseEvent>, bool> until, TaskCompletionSource opened) =>
            Testbed.ReadStreamAsync(agent, $"{Route(person)}/events/stream", until, TimeSpan.FromSeconds(20), telemetry: true, opened: opened, opensOn: e => e.Type() == LiveTelemetry.MenuType);
        var (mine, theirs) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        using var done = new CancellationTokenSource();
        var told = Listen(_ownerAgent, _owner, e => e.Any(x => x.Type() == LiveTelemetry.WorkspacesType), mine);
        var other = Listen(_strangerAgent, _stranger, _ => done.IsCancellationRequested, theirs);
        await Task.WhenAny(Task.WhenAll(mine.Task, theirs.Task), Task.Delay(TimeSpan.FromSeconds(10)));
        // Past the read the host makes for everyone when its feed opens, which is not this fact's.
        await Task.Delay(LiveTelemetryFeeder.Gather * 4);
        var before = _factory.Accounting.MembershipReads.GetValueOrDefault(_stranger);

        var queued = (await Created(await _ownerAgent.PostAsync($"{Route(lab)}/commands", RunJob(lab)))).GetProperty("id").GetString()!;
        // As the Synchroniser tells the admin feed an order's fact, naming its account: what the host reads workspaces on.
        _factory.Events.Tell(AdminFeed.Tenant, "JobQueued", new JsonObject { ["account"] = lab, ["order"] = queued }, queued);

        Assert.That((await told).Any(e => e.Type() == LiveTelemetry.WorkspacesType), Is.True, "the workspace's own person is told");
        Assert.That(_factory.Accounting.MembershipReads.GetValueOrDefault(_stranger), Is.EqualTo(before), "what the host reads follows what moved, not who listens (Windlet.Ui#242)");
        done.Cancel();
        await other;
    }

    [Test]
    public void A_persons_streams_are_told_their_workspaces_when_they_change_on_their_own_route_or_a_workspaces_and_nobody_elses()
    {
        var live = new LiveTelemetry();
        using var own = live.Listen(admin: false, account: "riccardo", person: "riccardo");
        using var inLab = live.Listen(admin: false, account: "lab", person: "riccardo");
        using var other = live.Listen(admin: false, account: "lab", person: "cameron");
        using var admin = live.Listen(admin: true);
        static List<JsonObject> Heard(ILiveListener l)
        {
            var heard = new List<JsonObject>();
            while (l.Envelopes.TryRead(out var e)) if (e["type"]!.GetValue<string>() == LiveTelemetry.WorkspacesType) heard.Add(e);
            return heard;
        }
        var quiet = new object[] { new { workspace_id = "lab", orders_queued = 0, orders_running = 0, machines_onboarding = 0 } };
        var busy = new object[] { new { workspace_id = "lab", orders_queued = 1, orders_running = 0, machines_onboarding = 0 } };

        Assert.That(live.People(), Is.EquivalentTo(new[] { "riccardo", "cameron" }), "who it is read for: each person listening once, never the admin lane");
        Assert.That(live.TellWorkspaces("riccardo", quiet, DateTime.UtcNow), Is.True);
        Assert.That(live.TellWorkspaces("riccardo", quiet, DateTime.UtcNow), Is.False, "told only when it changed");
        Assert.That(live.TellWorkspaces("riccardo", busy, DateTime.UtcNow), Is.True);

        var mine = Heard(own);
        Assert.That(mine, Has.Count.EqualTo(2));
        Assert.That(mine[1]["id"], Is.Null, "telemetry, no id");
        Assert.That(mine[1]["data"]!["workspaces"]![0]!["orders_queued"]!.GetValue<int>(), Is.EqualTo(1));
        Assert.That(Heard(inLab), Has.Count.EqualTo(2), "while a workspace is open, the page's one stream is the workspace's: it is told there too");
        Assert.That(Heard(other).Count + Heard(admin).Count, Is.Zero, "another person in the same workspace is told their own, never this one's");

        own.Dispose();
        Assert.That(live.TellWorkspaces("riccardo", busy, DateTime.UtcNow), Is.False, "one of their streams still holds what it was told");
        inLab.Dispose();
        using var back = live.Listen(admin: false, account: "riccardo", person: "riccardo");
        Assert.That(live.TellWorkspaces("riccardo", busy, DateTime.UtcNow), Is.True, "what a person was told goes with their last stream: back, they are told the next read whatever it was");
        Assert.That((BestEvents.Types.Contains(LiveTelemetry.WorkspacesType), BestEvents.AdminTypes.Contains(LiveTelemetry.WorkspacesType)), Is.EqualTo((true, false)));
        Assert.That(BestEvents.Described, Does.Contain(LiveTelemetry.WorkspacesDescribed));
    }

    [Test]
    public async Task The_id_and_the_owners_address_are_the_edges_whatever_was_sent()
    {
        var chosen = Guid.NewGuid().ToString();
        var response = await Send(_ownerAgent, _owner, "create-workspace", "CreateWorkspace", new { CorrelationId = chosen, TenantId = _owner, Name = "  Acme  ", OwnerEmail = "someone.else@example.test" });

        var workspace = (await Created(response)).GetProperty("id").GetString()!;
        Assert.That(workspace, Is.Not.EqualTo(chosen));
        Assert.That(_factory.Accounting.Account(workspace)!.Name, Is.EqualTo("Acme"));
        Assert.That(_factory.Accounting.Sent.Last().Data!.ToString(), Does.Not.Contain("someone.else"));
    }

    [TestCase("", "Name must say something")]
    [TestCase("  ", "Name must say something")]
    [TestCase("\u0007 ", "no control characters")]
    [TestCase("Acme\u0007", "no control characters")]
    [TestCase("Acme\n", "no control characters")]
    [TestCase("Acme\u2028Robotics", "no control characters")]
    public async Task A_name_that_says_nothing_is_refused_naming_the_field(string name, string words) =>
        Assert.That(await Refused(await Send(_ownerAgent, _owner, "create-workspace", "CreateWorkspace", new { TenantId = _owner, Name = name }), HttpStatusCode.BadRequest), Does.Contain(words));

    [Test]
    public async Task One_person_owns_at_most_ten_workspaces_and_is_told_what_to_do()
    {
        for (var i = 0; i < WorkspaceEdge.MaxOwned; i++) await CreateAsync($"w{i}");

        var refusal = await Refused(await Send(_ownerAgent, _owner, "create-workspace", "CreateWorkspace", new { TenantId = _owner, Name = "one more" }), HttpStatusCode.BadRequest);

        Assert.That(refusal, Does.Contain("10 workspaces").And.Contain("close-workspace"));
    }

    // ── invitations ──

    [Test]
    public async Task An_invitation_is_answered_only_by_the_account_holding_its_address()
    {
        var workspace = await CreateAsync();
        var invitation = await InviteAsync(workspace, MemberEmail.ToUpperInvariant().ToLowerInvariant());

        var refusal = await Refused(await Send(_strangerAgent, _stranger, "accept-invitation", "AcceptInvitation", new { TenantId = _stranger, InvitationId = invitation }), HttpStatusCode.BadRequest);
        Assert.That(refusal, Does.Contain("InvitationId").And.Contain("another email address"));
        Assert.That((await _strangerAgent.GetAsync($"{Route(workspace)}/queries/get-account")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));

        var waiting = (await Read(_memberAgent, _member, "list-invitations")).GetProperty("invitations").EnumerateArray().Single();
        Assert.That((waiting.GetProperty("workspace_id").GetString(), waiting.GetProperty("workspace_name").GetString(), waiting.GetProperty("invited_by_email").GetString()),
            Is.EqualTo((workspace, "Acme Robotics", OwnerEmail)));
        Assert.That((await Read(_strangerAgent, _stranger, "list-invitations")).GetProperty("invitations").GetArrayLength(), Is.Zero);

        await Created(await Send(_memberAgent, _member, "accept-invitation", "AcceptInvitation", new { TenantId = _member, InvitationId = invitation, MemberId = _stranger, MemberEmail = StrangerEmail }));
        Assert.That((await Read(_memberAgent, workspace, "get-account")).GetProperty("role").GetString(), Is.EqualTo("member"), "the person joining is the credential's, never what was sent");
        Assert.That((await Read(_memberAgent, _member, "list-workspaces")).GetProperty("workspaces").EnumerateArray().Single().GetProperty("role").GetString(), Is.EqualTo("member"));
    }

    [Test]
    public async Task An_invitation_declined_withdrawn_or_expired_is_no_longer_answered_and_says_why()
    {
        var workspace = await CreateAsync();
        var declined = await InviteAsync(workspace, MemberEmail);
        await Created(await Send(_memberAgent, _member, "decline-invitation", "DeclineInvitation", new { TenantId = _member, InvitationId = declined }));
        Assert.That(await Refused(await Send(_memberAgent, _member, "accept-invitation", "AcceptInvitation", new { TenantId = _member, InvitationId = declined }), HttpStatusCode.BadRequest), Does.Contain("it was declined"));

        var withdrawn = await InviteAsync(workspace, MemberEmail);
        await Created(await Send(_ownerAgent, workspace, "cancel-invitation", "CancelInvitation", new { TenantId = workspace, InvitationId = withdrawn }));
        Assert.That(await Refused(await Send(_memberAgent, _member, "accept-invitation", "AcceptInvitation", new { TenantId = _member, InvitationId = withdrawn }), HttpStatusCode.BadRequest), Does.Contain("it was cancelled"));

        var expired = await InviteAsync(workspace, MemberEmail);
        _factory.Accounting.ExpireInvitation(expired);
        Assert.That(await Refused(await Send(_memberAgent, _member, "accept-invitation", "AcceptInvitation", new { TenantId = _member, InvitationId = expired }), HttpStatusCode.BadRequest), Does.Contain("expired"));
        Assert.That((await Read(_ownerAgent, workspace, "list-workspace-members")).GetProperty("invitations").GetArrayLength(), Is.Zero);
        Assert.That((await Read(_memberAgent, _member, "list-invitations")).GetProperty("invitations").GetArrayLength(), Is.Zero);
    }

    [Test]
    public async Task Who_invited_and_the_ids_are_the_edges_and_the_bounds_are_refused_in_words()
    {
        var workspace = await WithMemberAsync();

        await Created(await Send(_memberAgent, workspace, "invite-member", "InviteMember", new { TenantId = workspace, Email = "Joan@Example.test", InvitedBy = _stranger, InvitationId = _stranger, InvitedByEmail = StrangerEmail }));
        var sent = _factory.Accounting.Sent.Last().Data!.ToString();
        Assert.That(sent, Does.Contain(_member).And.Contain(MemberEmail).And.Contain("joan@example.test").And.Not.Contain(_stranger));

        Assert.That(await Refused(await Send(_ownerAgent, workspace, "invite-member", "InviteMember", new { TenantId = workspace, Email = MemberEmail }), HttpStatusCode.BadRequest), Does.Contain("already in this workspace"));
        Assert.That(await Refused(await Send(_ownerAgent, workspace, "invite-member", "InviteMember", new { TenantId = workspace, Email = "joan@example.test" }), HttpStatusCode.BadRequest), Does.Contain("cancel-invitation"));
        Assert.That(await Refused(await Send(_ownerAgent, workspace, "invite-member", "InviteMember", new { TenantId = workspace, Email = "two@@example.test" }), HttpStatusCode.BadRequest), Does.Contain("Email"));
    }

    [Test]
    public async Task One_person_invites_at_most_twenty_a_day_into_one_workspace()
    {
        var workspace = await CreateAsync();
        for (var i = 0; i < WorkspaceEdge.MaxInvitesPerDay; i++)
            await Created(await Send(_ownerAgent, workspace, "invite-member", "InviteMember", new { TenantId = workspace, Email = $"p{i}@example.test" }));

        var refusal = await Refused(await Send(_ownerAgent, workspace, "invite-member", "InviteMember", new { TenantId = workspace, Email = "one.more@example.test" }), HttpStatusCode.BadRequest);

        Assert.That(refusal, Does.Contain("20 people").And.Contain("tomorrow"));
    }

    [Test]
    public async Task The_email_of_an_invitation_reads_as_waiting_sent_or_refused()
    {
        var workspace = await CreateAsync();
        var sent = await InviteAsync(workspace, MemberEmail);
        var refused = await InviteAsync(workspace, "joan@example.test");
        var waiting = await InviteAsync(workspace, "ann@example.test");
        _factory.Accounting.RefuseEmail(refused, "HTTP 400");

        using var platform = _factory.AsPlatform();
        var unsent = (await Read(platform, "platform-001", "list-unsent-invitations")).GetProperty("invitations").EnumerateArray().Select(i => i.GetProperty("invitation_id").GetString()).ToArray();
        Assert.That(unsent, Is.EquivalentTo(new[] { sent, waiting }));
        Assert.That((await Read(platform, "platform-001", "list-unsent-invitations")).GetProperty("invitations")[0].GetProperty("expires_at").ValueKind, Is.EqualTo(JsonValueKind.String), "past it invitation-pm sends nothing");

        await Created(await Send(platform, workspace, "send-invitation-email", "SendInvitationEmail", new { CorrelationId = workspace, TenantId = workspace, InvitationId = sent }));

        var read = (await Read(_ownerAgent, workspace, "list-workspace-members")).GetProperty("invitations").EnumerateArray().ToDictionary(i => i.GetProperty("invitation_id").GetString()!, i => i.GetProperty("emailed").GetString());
        Assert.That((read[sent], read[refused], read[waiting]), Is.EqualTo(("sent", "refused", "waiting")));
    }

    [Test]
    public async Task What_the_process_manager_sends_and_reads_is_the_platforms_alone()
    {
        var workspace = await CreateAsync();
        var invitation = await InviteAsync(workspace, MemberEmail);

        Assert.That(await Catalogue(_ownerAgent, workspace), Does.Not.Contain("send-invitation-email"));
        Assert.That((await Send(_ownerAgent, workspace, "send-invitation-email", "SendInvitationEmail", new { CorrelationId = workspace, TenantId = workspace, InvitationId = invitation })).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That((await _ownerAgent.GetAsync($"{Route(workspace)}/queries/list-unsent-invitations")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    // ── who opens its route ──

    [Test]
    public async Task A_members_session_key_and_exchange_token_open_the_route_a_strangers_do_not()
    {
        var workspace = await WithMemberAsync();

        using var session = _factory.WithSession(_member);
        Assert.That((await Read(session, workspace, "get-account")).GetProperty("role").GetString(), Is.EqualTo("member"));
        Assert.That((await Read(_memberAgent, workspace, "get-account")).GetProperty("role").GetString(), Is.EqualTo("member"));

        using var http = _factory.CreateClient();
        var exchange = await Testbed.Json(await http.PostAsync("/api/best/auth/token", Testbed.Form(("grant_type", "client_credentials"), ("client_id", _member), ("client_secret", _memberKey))));
        using var token = _factory.CreateClient();
        token.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", exchange.GetProperty("access_token").GetString());
        Assert.That((await token.GetAsync($"{Route(workspace)}/queries/get-orders")).StatusCode, Is.EqualTo(HttpStatusCode.OK));

        var stranger = await _strangerAgent.GetAsync($"{Route(workspace)}/queries/get-account");
        Assert.That(stranger.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        var error = (await Testbed.Json(stranger)).GetProperty("error");
        Assert.That(error.GetProperty("code").GetString(), Is.EqualTo("NOT_A_MEMBER"));
        Assert.That(error.GetProperty("message").GetString(), Does.Contain("Do NOT register again"));
        using var strangerSession = _factory.WithSession(_stranger);
        Assert.That((await strangerSession.GetAsync($"{Route(workspace)}/queries/get-account")).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
    }

    [Test]
    public async Task A_key_opens_only_the_workspaces_its_person_is_in_never_another_persons_own_account()
    {
        await WithMemberAsync();

        Assert.That((await _memberAgent.GetAsync($"{Route(_owner)}/queries/get-account")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), "being in the same workspace opens nothing else");
    }

    [Test]
    public async Task A_workspaces_id_in_another_spelling_opens_nothing()
    {
        var workspace = await WithMemberAsync();

        Assert.That((await _memberAgent.GetAsync($"{Route(workspace.ToUpperInvariant())}/queries/get-account")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    [Test]
    public async Task A_store_that_cannot_say_who_is_in_answers_503_never_401()
    {
        var workspace = await WithMemberAsync();
        _factory.Accounting.Readable = false;

        Assert.That((await _memberAgent.GetAsync($"{Route(workspace)}/queries/get-account")).StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable));
        using var session = _factory.WithSession(_member);
        Assert.That((await session.GetAsync($"{Route(workspace)}/queries/get-account")).StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable));
    }

    [Test]
    public async Task Someone_removed_is_refused_from_their_next_call_and_keeps_their_own_account()
    {
        var workspace = await WithMemberAsync();

        await Created(await Send(_ownerAgent, workspace, "remove-member", "RemoveMember", new { TenantId = workspace, MemberId = _member, RemovedBy = _stranger }));

        Assert.That(_factory.Accounting.Sent.Last().Data!.ToString(), Does.Contain(_owner).And.Not.Contain(_stranger));
        Assert.That((await _memberAgent.GetAsync($"{Route(workspace)}/queries/get-account")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        using var session = _factory.WithSession(_member);
        Assert.That((await session.GetAsync($"{Route(workspace)}/queries/get-account")).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That((await Read(_memberAgent, _member, "list-workspaces")).GetProperty("workspaces").GetArrayLength(), Is.Zero);
    }

    [Test]
    [NonParallelizable] // it changes a process-wide static the other fixtures read (Windlet.Ui#193)
    public async Task Their_open_stream_ends_at_its_next_keepalive()
    {
        var workspace = await WithMemberAsync();
        var was = EventsController.KeepAlive;
        EventsController.KeepAlive = TimeSpan.FromMilliseconds(100);
        try
        {
            using var response = await _memberAgent.SendAsync(new HttpRequestMessage(HttpMethod.Get, $"{Route(workspace)}/events/stream"), HttpCompletionOption.ResponseHeadersRead);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cts.Token));
            Assert.That(await reader.ReadLineAsync(cts.Token), Does.Contain("listening"));

            // Still open across keepalives: the key opens its person's account, not the workspace, and that must not read as revoked.
            for (var line = await reader.ReadLineAsync(cts.Token); line?.Contains("keepalive") != true; line = await reader.ReadLineAsync(cts.Token))
                Assert.That(line, Does.Not.Contain("closed"));

            await Created(await Send(_ownerAgent, workspace, "remove-member", "RemoveMember", new { TenantId = workspace, MemberId = _member }));

            string? last = null;
            for (var line = await reader.ReadLineAsync(cts.Token); line is not null; line = await reader.ReadLineAsync(cts.Token))
                if (line.Length > 0) last = line;
            Assert.That(last, Does.Contain("no longer in this workspace"));
        }
        finally
        {
            EventsController.KeepAlive = was;
        }
    }

    // ── its cash and who it is invoiced as (Windlet.Ui#96) ──

    [Test]
    public async Task A_workspace_holds_one_figure_its_people_share_and_only_its_owner_says_who_it_is_invoiced_as()
    {
        var workspace = await WithMemberAsync();
        using var admin = _factory.WithAdminSession(Guid.NewGuid().ToString());
        await Created(await admin.PostAsync("/api/best/tenants/platform-001/commands", Testbed.Envelope("grant-cash", "GrantCash", new { TenantId = workspace, GrantId = "team-1", Amount = 5_000_000L, Reason = "beta credit" })));

        foreach (var person in new[] { _ownerAgent, _memberAgent })
        {
            var cash = await Testbed.Json(await person.GetAsync($"{Route(workspace)}/queries/get-cash"));
            Assert.That(cash.GetProperty("balance").GetInt64(), Is.EqualTo(5_000_000));
        }
        Assert.That((await Testbed.Json(await _ownerAgent.GetAsync($"{Route(_owner)}/queries/get-cash"))).GetProperty("balance").GetInt64(), Is.Zero, "the person's own account is another's");
        Assert.That((await _strangerAgent.GetAsync($"{Route(workspace)}/queries/get-cash")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));

        object Identity() => new { TenantId = workspace, LegalName = "Team Ltd", AddressLines = new[] { "1 High Street" }, Country = "GB", BillingEmail = "bills@example.test" };
        await Refused(await Send(_memberAgent, workspace, "set-billing-identity", "SetBillingIdentity", Identity()), HttpStatusCode.Forbidden);
        await Created(await Send(_ownerAgent, workspace, "set-billing-identity", "SetBillingIdentity", Identity()));
        var account = await Testbed.Json(await _memberAgent.GetAsync($"{Route(workspace)}/queries/get-account"));
        Assert.That(account.GetProperty("billing_identity").GetProperty("legal_name").GetString(), Is.EqualTo("Team Ltd"));
    }

    // ── what each may send ──

    [Test]
    public async Task A_member_is_neither_offered_nor_let_do_what_is_the_owners()
    {
        var workspace = await WithMemberAsync();
        string[] owners = ["remove-member", "hand-over-workspace", "close-workspace", "set-setting", "set-billing-identity"];

        var offered = await Catalogue(_memberAgent, workspace);
        Assert.That(offered, Does.Contain("run-job").And.Contain("invite-member").And.Contain("leave-workspace"));
        foreach (var command in owners) Assert.That(offered, Does.Not.Contain(command));
        var ownerOffered = await Catalogue(_ownerAgent, workspace);
        foreach (var command in owners) Assert.That(ownerOffered, Does.Contain(command));

        Assert.That(await Refused(await Send(_memberAgent, workspace, "remove-member", "RemoveMember", new { TenantId = workspace, MemberId = _owner }), HttpStatusCode.Forbidden), Does.Contain("list-workspace-members"));
        Assert.That(await Refused(await Send(_memberAgent, workspace, "hand-over-workspace", "HandOverWorkspace", new { TenantId = workspace, NewOwnerId = _member }), HttpStatusCode.Forbidden), Does.Contain("owner"));
        Assert.That(await Refused(await Send(_memberAgent, workspace, "close-workspace", "CloseWorkspace", new { TenantId = workspace }), HttpStatusCode.Forbidden), Does.Contain("owner"));
        Assert.That(await Refused(await Send(_memberAgent, workspace, "set-setting", "SetSetting", new { TenantId = workspace, Name = "x", Value = "y" }), HttpStatusCode.Forbidden), Does.Contain("owner"));

        using var memberSession = _factory.WithSession(_member);
        Assert.That(await Catalogue(memberSession, workspace), Does.Not.Contain("register-node"));
        Assert.That(await Refused(await Send(memberSession, workspace, "register-node", "RegisterNode", new { TenantId = workspace, Node = "lab-a" }), HttpStatusCode.Forbidden), Does.Contain("owner"));
        using var ownerSession = _factory.WithSession(_owner);
        Assert.That(await Catalogue(ownerSession, workspace), Does.Contain("register-node"), "its owner, signed in");
    }

    [Test]
    public async Task What_belongs_to_a_persons_own_account_is_not_sent_on_a_workspace_nor_the_reverse()
    {
        var workspace = await WithMemberAsync();

        var onWorkspace = await Catalogue(_ownerAgent, workspace);
        foreach (var command in new[] { "create-workspace", "accept-invitation", "decline-invitation", "revoke-api-key" }) Assert.That(onWorkspace, Does.Not.Contain(command));
        using var session = _factory.WithSession(_owner);
        Assert.That(await Catalogue(session, workspace), Does.Not.Contain("generate-api-key"), "a workspace holds no key of its own");
        Assert.That(await Refused(await Send(session, workspace, "generate-api-key", "GenerateApiKey", new { TenantId = workspace, Label = "x" }), HttpStatusCode.Forbidden), Does.Contain(_owner));

        Assert.That(await Refused(await Send(_ownerAgent, workspace, "revoke-api-key", "RevokeApiKey", new { TenantId = workspace }), HttpStatusCode.Forbidden), Does.Contain("your own account"), "told which route, never a refusal it cannot follow");

        var onOwn = await Catalogue(_ownerAgent, _owner);
        foreach (var command in new[] { "invite-member", "remove-member", "close-workspace", "leave-workspace" }) Assert.That(onOwn, Does.Not.Contain(command));
        Assert.That(await Refused(await Send(_ownerAgent, _owner, "invite-member", "InviteMember", new { TenantId = _owner, Email = "joan@example.test" }), HttpStatusCode.Forbidden), Does.Contain("create-workspace"));
        Assert.That(await Catalogue(_ownerAgent, _owner), Does.Contain("set-setting"), "their own account's settings are theirs");
    }

    [Test]
    public async Task A_payload_naming_another_tenant_is_refused_as_on_any_account()
    {
        var workspace = await WithMemberAsync();

        var response = await Send(_memberAgent, workspace, "run-job", "RunJob", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = _member, Model = Testbed.OwnModel, Image = "busybox:1.36" });

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
    }

    // ── its work is its own ──

    [Test]
    public async Task What_a_member_orders_is_on_the_workspaces_bill_and_says_who_ordered()
    {
        var workspace = await WithMemberAsync();
        await Testbed.OwnCardFor(_factory, workspace);

        var order = (await Created(await _memberAgent.PostAsync($"{Route(workspace)}/commands", RunJob(workspace)))).GetProperty("id").GetString()!;
        _factory.Market.Start(order);

        var orders = (await Read(_ownerAgent, workspace, "get-orders")).GetProperty("orders").EnumerateArray().Select(o => o.GetProperty("order").GetString());
        Assert.That(orders, Does.Contain(order), "anyone in it reads it");
        Assert.That((await Read(_memberAgent, _member, "get-orders")).GetProperty("orders").GetArrayLength(), Is.Zero, "and it is not on the member's own account");
        Assert.That((await Read(_memberAgent, workspace, $"get-order?order={order}")).GetProperty("order").GetProperty("order").GetString(), Is.EqualTo(order), "one order by its id, on the workspace's route");
        Assert.That((await _memberAgent.GetAsync($"{Route(_member)}/queries/get-order?order={order}")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "and not on the member's own account");

        var job = (await Read(_ownerAgent, workspace, "get-usage")).GetProperty("jobs").EnumerateArray().Single();
        Assert.That((job.GetProperty("ordered_by").GetString(), job.GetProperty("ordered_by_kind").GetString()), Is.EqualTo((_member, "agent")));
        Assert.That((await Read(_memberAgent, _member, "get-usage")).GetProperty("jobs").GetArrayLength(), Is.Zero);
    }

    [Test]
    public async Task Each_order_says_what_ran_and_who_placed_it_as_the_read_model_holds_them_on_every_query_that_lists_orders()
    {
        var workspace = await WithMemberAsync();
        await Testbed.OwnCardFor(_factory, workspace);
        var memberKey = _factory.Accounting.Account(_member)!.AgentKeys.First();
        var order = (await Created(await _memberAgent.PostAsync($"{Route(workspace)}/commands", RunJob(workspace)))).GetProperty("id").GetString()!;

        var listed = (await Read(_ownerAgent, workspace, "get-orders")).GetProperty("orders").EnumerateArray().Single(o => o.GetProperty("order").GetString() == order);
        var one = (await Read(_ownerAgent, workspace, $"get-order?order={order}")).GetProperty("order");
        var live = (await Read(_ownerAgent, workspace, "get-workloads")).GetProperty("workloads").EnumerateArray().Single(o => o.GetProperty("order").GetString() == order);
        Assert.Multiple(() =>
        {
            foreach (var o in new[] { listed, one, live })
            {
                Assert.That(o.GetProperty("image").GetString(), Is.EqualTo("busybox:1.36"), "what ran");
                Assert.That((o.GetProperty("ordered_by").GetString(), o.GetProperty("ordered_by_kind").GetString(), o.GetProperty("ordered_by_key").GetString()), Is.EqualTo((_member, "agent", memberKey.Id)),
                    "who placed it: the member, by list-workspace-members' id, and their agent's key");
                Assert.That(o.GetProperty("ordered_by_key_label").GetString(), Is.EqualTo(memberKey.Label is { Length: > 0 } label ? label : null), "the key's label as it was");
                Assert.That(o.GetProperty("args").GetArrayLength(), Is.Zero, "its args, which a member reads too (Windlet.Ui#261): none sent, the image's own CMD ran");
            }
        });

        using var session = _factory.WithSession(_owner);
        var page = (await Created(await Send(session, workspace, "run-job", "RunJob", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = workspace, Model = Testbed.OwnModel, Image = "busybox:1.36" }))).GetProperty("id").GetString()!;
        var byPerson = (await Read(_ownerAgent, workspace, $"get-order?order={page}")).GetProperty("order");
        Assert.That((byPerson.GetProperty("ordered_by").GetString(), byPerson.GetProperty("ordered_by_kind").GetString(), byPerson.GetProperty("ordered_by_key").ValueKind),
            Is.EqualTo((_owner, "person", JsonValueKind.Null)), "a person on a page names no key");
    }

    [Test]
    public async Task An_order_says_what_it_is_for_as_run_job_named_it_on_get_order_and_get_orders_and_a_name_over_80_characters_is_refused_in_words()
    {
        var workspace = await WithMemberAsync();
        await Testbed.OwnCardFor(_factory, workspace);
        var named = (await Created(await Send(_memberAgent, workspace, "run-job", "RunJob",
            new { CorrelationId = Guid.NewGuid().ToString(), TenantId = workspace, Model = Testbed.OwnModel, Image = "busybox:1.36", Name = "  eval full154 on blog " }))).GetProperty("id").GetString()!;
        var unnamed = (await Created(await Send(_memberAgent, workspace, "run-job", "RunJob",
            new { CorrelationId = Guid.NewGuid().ToString(), TenantId = workspace, Model = Testbed.OwnModel, Image = "busybox:1.36" }))).GetProperty("id").GetString()!;

        Assert.That((await Read(_ownerAgent, workspace, $"get-order?order={named}")).GetProperty("order").GetProperty("name").GetString(), Is.EqualTo("eval full154 on blog"));
        var names = (await Read(_ownerAgent, workspace, "get-orders")).GetProperty("orders").EnumerateArray()
            .ToDictionary(o => o.GetProperty("order").GetString()!, o => o.GetProperty("name").ValueKind == JsonValueKind.Null ? null : o.GetProperty("name").GetString());
        Assert.That((names[named], names[unnamed]), Is.EqualTo(("eval full154 on blog", (string?)null)));

        var emoji = string.Concat(Enumerable.Repeat("\U0001F600", 50));
        var astral = (await Created(await Send(_memberAgent, workspace, "run-job", "RunJob",
            new { CorrelationId = Guid.NewGuid().ToString(), TenantId = workspace, Model = Testbed.OwnModel, Image = "busybox:1.36", Name = emoji }))).GetProperty("id").GetString()!;
        Assert.That((await Read(_ownerAgent, workspace, $"get-order?order={astral}")).GetProperty("order").GetProperty("name").GetString(), Is.EqualTo(emoji), "50 characters, whatever their plane");
        foreach (var (sent, kept) in new[] { ("क़", "क़"), ("e\u0007́", "é") })
        {
            var order = (await Created(await Send(_memberAgent, workspace, "run-job", "RunJob",
                new { CorrelationId = Guid.NewGuid().ToString(), TenantId = workspace, Model = Testbed.OwnModel, Image = "busybox:1.36", Name = sent }))).GetProperty("id").GetString()!;
            Assert.That(_factory.Market.SentOf("run-job").Last()["Name"]!.GetValue<string>(), Is.EqualTo(kept), "the name as the market records it: normalised, its controls stripped, and normalised again");
            Assert.That((await Read(_ownerAgent, workspace, $"get-order?order={order}")).GetProperty("order").GetProperty("name").GetString(), Is.EqualTo(kept));
        }
        var bare = (await Created(await Send(_memberAgent, workspace, "run-job", "RunJob",
            new { CorrelationId = Guid.NewGuid().ToString(), TenantId = workspace, Model = Testbed.OwnModel, Image = "busybox:1.36", Name = "\u0007 " }))).GetProperty("id").GetString()!;
        Assert.That((await Read(_ownerAgent, workspace, $"get-order?order={bare}")).GetProperty("order").GetProperty("name").ValueKind, Is.EqualTo(JsonValueKind.Null), "nothing left of it, no name, answered without waiting for one");
        Assert.That(_factory.Market.SentOf("run-job").Last()["Name"], Is.Null, "and the market is sent none");

        var refused = await Refused(await Send(_memberAgent, workspace, "run-job", "RunJob",
            new { CorrelationId = Guid.NewGuid().ToString(), TenantId = workspace, Model = Testbed.OwnModel, Image = "busybox:1.36", Name = new string('n', 81) }), HttpStatusCode.BadRequest);
        Assert.That(refused, Does.Contain("Name"));
    }

    [Test]
    public async Task The_workspaces_usage_names_each_of_a_members_agent_keys_apart_by_its_label_and_a_revoked_one_still_by_its_label()
    {
        var workspace = await WithMemberAsync();
        var (_, node, _) = await Testbed.OwnCardFor(_factory, workspace, "lab-keys");
        using var session = _factory.WithSession(_member);
        var minted = (await Created(await Send(session, _member, "generate-api-key", "GenerateApiKey", new { TenantId = _member, Label = "ci runner" }))).GetProperty("answer");
        var (ciKey, ciId) = (minted.GetProperty("access_token").GetString()!, minted.GetProperty("key_id").GetString()!);
        var firstKey = _factory.Accounting.Account(_member)!.AgentKeys.First();
        using var ci = _factory.WithKey(ciKey);

        var byFirst = (await Created(await _memberAgent.PostAsync($"{Route(workspace)}/commands", RunJob(workspace)))).GetProperty("id").GetString()!;
        var byCi = (await Created(await ci.PostAsync($"{Route(workspace)}/commands", RunJob(workspace)))).GetProperty("id").GetString()!;
        var byCiAgain = (await Created(await ci.PostAsync($"{Route(workspace)}/commands", RunJob(workspace)))).GetProperty("id").GetString()!;
        foreach (var (order, device) in new[] { (byFirst, "gpu-0"), (byCi, "gpu-1"), (byCiAgain, "gpu-2") })
        {
            _factory.Market.Place(order, workspace, node, device);
            _factory.Market.Start(order);
        }
        await Created(await Send(session, _member, "revoke-api-key", "RevokeApiKey", new { TenantId = _member, KeyId = ciId }));

        var usage = await Read(_ownerAgent, workspace, "get-usage");
        var rows = usage.GetProperty("members").EnumerateArray().Where(m => m.GetProperty("member_id").GetString() == _member).ToDictionary(m => m.GetProperty("key").GetString()!);
        var jobs = usage.GetProperty("jobs").EnumerateArray().ToDictionary(j => j.GetProperty("order").GetString()!);
        Assert.Multiple(() =>
        {
            Assert.That(rows.Keys, Is.EquivalentTo(new[] { firstKey.Id, ciId }), "one row for each of the member's agent keys");
            Assert.That((rows[ciId].GetProperty("key_label").GetString(), rows[ciId].GetProperty("kind").GetString(), rows[ciId].GetProperty("jobs").GetInt32()), Is.EqualTo(("ci runner", "agent", 2)),
                "the revoked key's jobs still read by its label (Windlet.Ui#184)");
            Assert.That((rows[firstKey.Id].GetProperty("key_label").GetString(), rows[firstKey.Id].GetProperty("jobs").GetInt32()), Is.EqualTo((firstKey.Label is { Length: > 0 } label ? label : firstKey.Id, 1)), "a key with no label reads by its id, as get-account names it");
            Assert.That((jobs[byCi].GetProperty("ordered_by_key").GetString(), jobs[byCi].GetProperty("ordered_by_key_label").GetString()), Is.EqualTo((ciId, "ci runner")));
            Assert.That(usage.GetRawText(), Does.Not.Contain(ciKey), "the key itself is never read back");
        });

        var page = (await Created(await Send(session, workspace, "run-job", "RunJob", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = workspace, Model = Testbed.OwnModel, Image = "busybox:1.36" }))).GetProperty("id").GetString()!;
        _factory.Market.Place(page, workspace, node, "gpu-3");
        _factory.Market.Start(page);
        var person = (await Read(_ownerAgent, workspace, "get-usage")).GetProperty("jobs").EnumerateArray().Single(j => j.GetProperty("order").GetString() == page);
        Assert.That((person.GetProperty("ordered_by_kind").GetString(), person.GetProperty("ordered_by_key").ValueKind), Is.EqualTo(("person", JsonValueKind.Null)), "a person on a page names no key");
    }

    [Test]
    public async Task The_workspaces_usage_names_who_used_each_of_its_cards_and_how_busy_each_was_over_the_window()
    {
        const long GiB = 1024L * 1024 * 1024;
        var workspace = await WithMemberAsync();
        var (nodeKey, node, _) = await Testbed.NodeKeyFor(_factory, workspace, "lab-h100");
        object Card(string id) => new
        {
            id, vendor = "nvidia", name = "NVIDIA H100 80GB HBM3", memory = new { total_bytes = 80 * GiB, free_bytes = 80 * GiB },
            compute = new[] { new { api = "cuda", version = "13.0" } }, availability = new { state = "free" }
        };
        using (var machine = _factory.WithKey(nodeKey))
            await Created(await machine.PostAsync($"{Route(workspace)}/commands", Testbed.Envelope("report-readings", "ReportReadings",
                new { TenantId = workspace, Node = node, Driver = "580.95", Contract = 2, Devices = new[] { Card("gpu-0"), Card("gpu-1"), Card("gpu-2"), Card("gpu-3") }, HostMemoryBytes = 256 * GiB })));
        _factory.Market.Up(workspace, node);

        await Testbed.OwnCardFor(_factory, _stranger, "strangers-node");
        var members = (await Created(await _memberAgent.PostAsync($"{Route(workspace)}/commands", RunJob(workspace, "NVIDIA H100 80GB HBM3")))).GetProperty("id").GetString()!;
        var owners = (await Created(await _ownerAgent.PostAsync($"{Route(workspace)}/commands", RunJob(workspace, "NVIDIA H100 80GB HBM3")))).GetProperty("id").GetString()!;
        var strangers = (await Created(await _strangerAgent.PostAsync($"{Route(_stranger)}/commands", RunJob(_stranger)))).GetProperty("id").GetString()!;
        _factory.Market.Place(members, workspace, node, "gpu-0");
        _factory.Market.Place(owners, workspace, node, "gpu-1");
        _factory.Market.Place(strangers, workspace, node, "gpu-2");
        _factory.Market.Start(members);
        _factory.Market.Start(owners);
        _factory.Market.Start(strangers);

        var from = DateTime.UtcNow.AddSeconds(-100).ToString("O");
        var usage = await Read(_ownerAgent, workspace, $"get-usage?from={Uri.EscapeDataString(from)}");
        var lab = usage.GetProperty("nodes").EnumerateArray().Single();
        var cards = lab.GetProperty("gpus").EnumerateArray().ToDictionary(g => g.GetProperty("device").GetString()!);
        var who = usage.GetProperty("members").EnumerateArray().ToDictionary(m => m.GetProperty("member_id").GetString()!);
        Assert.Multiple(() =>
        {
            Assert.That(lab.GetProperty("node").GetString(), Is.EqualTo("lab-h100"));
            Assert.That(usage.GetProperty("window_seconds").GetDouble(), Is.EqualTo(100).Within(2));
            Assert.That(cards.Keys, Is.EquivalentTo(new[] { "gpu-0", "gpu-1", "gpu-2", "gpu-3" }), "every card the node reports, the idle one too");
            Assert.That(cards["gpu-0"].GetProperty("model").GetString(), Is.EqualTo("NVIDIA H100 80GB HBM3"));
            Assert.That(cards["gpu-0"].GetProperty("seconds").GetDouble(), Is.EqualTo(5).Within(2), "the member's job has run some five seconds on it");
            Assert.That(cards["gpu-0"].GetProperty("busy_share").GetDouble(), Is.EqualTo(0.05).Within(0.02), "of a hundred-second window");
            Assert.That(cards["gpu-2"].GetProperty("seconds").GetDouble(), Is.EqualTo(5).Within(2), "another account's job keeps a card busy too");
            Assert.That(cards["gpu-3"].GetProperty("seconds").GetDouble(), Is.Zero);
            Assert.That(cards["gpu-3"].GetProperty("busy_share").GetDouble(), Is.Zero, "nothing ran on it");
            Assert.That(lab.GetProperty("seconds").GetDouble(), Is.EqualTo(15).Within(4), "three cards' jobs");
            Assert.That(who.Keys, Is.EquivalentTo(new[] { _member, _owner }), "the members are who ran the workspace's own jobs");
            Assert.That(usage.GetRawText(), Does.Not.Contain(_stranger).And.Not.Contain(strangers), "another account's job is counted on the card, never named");
            Assert.That((who[_member].GetProperty("email").GetString(), who[_member].GetProperty("kind").GetString(), who[_member].GetProperty("jobs").GetInt32()), Is.EqualTo((MemberEmail, "agent", 1)), "as list-workspace-members names them");
            Assert.That(who[_owner].GetProperty("email").GetString(), Is.EqualTo(OwnerEmail));
            Assert.That(who[_member].GetProperty("cost").GetDouble(), Is.Zero, "on the workspace's own machine, nothing is charged");
        });

        var bill = await Read(_ownerAgent, workspace, "get-usage");
        Assert.That((bill.GetProperty("window_seconds").ValueKind, bill.GetProperty("nodes").ValueKind), Is.EqualTo((JsonValueKind.Null, JsonValueKind.Null)),
            "with no from there is no period to be busy in, and the bill reads no node");
        Assert.That(bill.GetProperty("members").GetArrayLength(), Is.EqualTo(2), "who ran the jobs still is");

        var before = DateTime.UtcNow.AddSeconds(-300).ToString("O");
        var earlier = await Read(_ownerAgent, workspace, $"get-usage?from={Uri.EscapeDataString(before)}&to={Uri.EscapeDataString(DateTime.UtcNow.AddSeconds(-60).ToString("O"))}");
        Assert.That(earlier.GetProperty("nodes")[0].GetProperty("seconds").GetDouble(), Is.Zero, "a window that ended before the jobs started holds none of them");
    }

    [Test]
    public async Task A_member_logs_in_to_the_workspaces_namespace_with_their_own_key_as_long_as_they_are_in_it()
    {
        var workspace = await WithMemberAsync();

        async Task<HttpResponseMessage> Login(string user, string key)
        {
            using var http = _factory.CreateClient();
            using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/best/auth/registry-token?service={WindletServerFactory.RegistryHost}&scope=repository:{workspace}/job:pull,push");
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{key}")));
            return await http.SendAsync(request);
        }

        var granted = await Login(workspace, _memberKey);
        Assert.That(granted.StatusCode, Is.EqualTo(HttpStatusCode.OK), await granted.Content.ReadAsStringAsync());
        var claims = new JsonWebToken((await Testbed.Json(granted)).GetProperty("token").GetString()!);
        Assert.That(claims.GetPayloadValue<object>("access").ToString(), Does.Contain($"{workspace}/job"));

        Assert.That((await Login(workspace, _strangerKey)).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));

        await Created(await Send(_ownerAgent, workspace, "remove-member", "RemoveMember", new { TenantId = workspace, MemberId = _member }));
        Assert.That((await Login(workspace, _memberKey)).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    // ── its owner ──

    [Test]
    public async Task A_handover_makes_the_member_its_owner_and_leaves_the_owner_a_member()
    {
        var workspace = await WithMemberAsync();

        Assert.That(await Refused(await Send(_ownerAgent, workspace, "hand-over-workspace", "HandOverWorkspace", new { TenantId = workspace, NewOwnerId = _stranger }), HttpStatusCode.BadRequest), Does.Contain("NewOwnerId").And.Contain("not in this workspace"));
        Assert.That(await Refused(await Send(_ownerAgent, workspace, "hand-over-workspace", "HandOverWorkspace", new { TenantId = workspace, NewOwnerId = _owner }), HttpStatusCode.BadRequest), Does.Contain("own it already"));
        await Created(await Send(_ownerAgent, workspace, "hand-over-workspace", "HandOverWorkspace", new { TenantId = workspace, NewOwnerId = _member }));

        Assert.That((await Read(_memberAgent, workspace, "get-account")).GetProperty("role").GetString(), Is.EqualTo("owner"));
        Assert.That((await Read(_ownerAgent, workspace, "get-account")).GetProperty("role").GetString(), Is.EqualTo("member"));
        var people = (await Read(_ownerAgent, workspace, "list-workspace-members")).GetProperty("members").EnumerateArray().Select(m => m.GetProperty("member_id").GetString()).ToArray();
        Assert.That(people[0], Is.EqualTo(_member), "the owner first");
        Assert.That(await Catalogue(_ownerAgent, workspace), Does.Not.Contain("close-workspace"));
        await Created(await Send(_memberAgent, workspace, "remove-member", "RemoveMember", new { TenantId = workspace, MemberId = _owner }));
    }

    [Test]
    public async Task The_owner_neither_removes_themselves_nor_leaves_and_a_member_leaves_at_once()
    {
        var workspace = await WithMemberAsync();

        Assert.That(await Refused(await Send(_ownerAgent, workspace, "remove-member", "RemoveMember", new { TenantId = workspace, MemberId = _owner }), HttpStatusCode.BadRequest), Does.Contain("hand-over-workspace"));
        Assert.That(await Refused(await Send(_ownerAgent, workspace, "leave-workspace", "LeaveWorkspace", new { TenantId = workspace }), HttpStatusCode.BadRequest), Does.Contain("hand-over-workspace"));

        await Created(await Send(_memberAgent, workspace, "leave-workspace", "LeaveWorkspace", new { TenantId = workspace, MemberId = _owner }));

        Assert.That((await _memberAgent.GetAsync($"{Route(workspace)}/queries/get-account")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), "the one who leaves is the credential's, never what was sent");
        Assert.That((await Read(_ownerAgent, workspace, "get-account")).GetProperty("role").GetString(), Is.EqualTo("owner"));
    }

    [Test]
    public async Task It_does_not_close_while_an_order_of_its_is_running_and_closed_it_opens_for_nobody()
    {
        var workspace = await WithMemberAsync();
        await Testbed.OwnCardFor(_factory, workspace);
        var order = (await Created(await _memberAgent.PostAsync($"{Route(workspace)}/commands", RunJob(workspace)))).GetProperty("id").GetString()!;

        var refusal = await Refused(await Send(_ownerAgent, workspace, "close-workspace", "CloseWorkspace", new { TenantId = workspace }), HttpStatusCode.BadRequest);
        Assert.That(refusal, Does.Contain(order).And.Contain("stop-job"));

        _factory.Market.End(order, "stopped", "by its client");
        await Created(await Send(_ownerAgent, workspace, "close-workspace", "CloseWorkspace", new { TenantId = workspace, ClosedBy = _stranger }));

        Assert.That((await _ownerAgent.GetAsync($"{Route(workspace)}/queries/get-account")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That((await Read(_ownerAgent, _owner, "list-workspaces")).GetProperty("workspaces").GetArrayLength(), Is.Zero);
    }

    [Test]
    public async Task Its_people_are_read_on_its_route_and_a_persons_lists_on_their_own()
    {
        var workspace = await WithMemberAsync();

        Assert.That((await _ownerAgent.GetAsync($"{Route(_owner)}/queries/list-workspace-members")).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That((await _ownerAgent.GetAsync($"{Route(workspace)}/queries/list-workspaces")).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That((await _ownerAgent.GetAsync($"{Route(workspace)}/queries/list-invitations")).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
    }

    [Test]
    public async Task A_workspace_opens_for_nobody_from_when_its_account_reads_closed_before_its_people_are_gone()
    {
        var workspace = await WithMemberAsync();
        Assert.That((await _ownerAgent.GetAsync($"{Route(workspace)}/queries/get-account")).StatusCode, Is.EqualTo(HttpStatusCode.OK));

        _factory.Accounting.Close(workspace);

        Assert.That((await _ownerAgent.GetAsync($"{Route(workspace)}/queries/get-account")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That((await _memberAgent.GetAsync($"{Route(workspace)}/queries/get-account")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    [Test]
    public async Task A_command_not_confirmed_in_time_says_so_never_done()
    {
        var workspace = await WithMemberAsync();
        _factory.Accounting.Applies = false;

        var response = await Send(_ownerAgent, workspace, "remove-member", "RemoveMember", new { TenantId = workspace, MemberId = _member });

        Assert.That(await Refused(response, HttpStatusCode.ServiceUnavailable), Does.Contain("not confirmed yet"));
    }

    [Test]
    public async Task The_recipes_are_published_to_whoever_can_drive_them()
    {
        var workspace = await WithMemberAsync();

        static async Task<string[]> Recipes(HttpClient client, string tenant) =>
            (await Testbed.Json(await client.GetAsync($"{Route(tenant)}/workflows"))).GetProperty("workflows").EnumerateArray().Select(w => w.GetProperty("id").GetString()!).ToArray();

        Assert.That(await Recipes(_ownerAgent, _owner), Does.Contain("io.windlet.workflows.open-a-workspace").And.Not.Contain("io.windlet.workflows.work-in-a-workspace"));
        Assert.That(await Recipes(_memberAgent, workspace), Does.Contain("io.windlet.workflows.work-in-a-workspace").And.Not.Contain("io.windlet.workflows.own-a-workspace").And.Not.Contain("io.windlet.workflows.open-a-workspace"));
        Assert.That(await Recipes(_ownerAgent, workspace), Does.Contain("io.windlet.workflows.own-a-workspace"));
    }

    [Test]
    public async Task A_member_learns_a_recipe_that_is_not_theirs_to_drive_exists_and_who_drives_it()
    {
        var workspace = await WithMemberAsync();
        const string rent = "io.windlet.workflows.change-a-node-setting";

        var index = await Testbed.Json(await _memberAgent.GetAsync($"{Route(workspace)}/workflows"));
        Assert.That(index.GetProperty("workflows").EnumerateArray().Select(w => w.GetProperty("id").GetString()), Has.None.EqualTo(rent), "a node's settings are its owner's, so it is not a member's to drive");
        Assert.That(index.EnumerateObject().Select(p => p.Name), Is.EqualTo(new[] { "workflows" }), "the index keeps BEST's shape: what is withheld is told on the route's entry");
        var note = (await Testbed.Json(await _memberAgent.GetAsync(Route(workspace)))).GetProperty("note").GetString()!;
        Assert.That(note, Does.Contain("not yours to drive on this route").And.Contain(rent + ": ").And.Contain("set-node-setting"), "in the words the command itself is refused with, which say who may");

        var asked = await _memberAgent.GetAsync($"{Route(workspace)}/workflows/{rent}");
        Assert.That(asked.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), "it exists, and is not theirs: never a 404 that reads as no such workflow");
        Assert.That(await asked.Content.ReadAsStringAsync(), Does.Contain("not yours to drive on this route").And.Contain("set-node-setting"));

        var owners = await Testbed.Json(await _ownerAgent.GetAsync($"{Route(workspace)}/workflows"));
        Assert.That(owners.GetProperty("workflows").EnumerateArray().Select(w => w.GetProperty("id").GetString()), Has.Some.EqualTo(rent), "its owner's agent drives it there");
        Assert.That(index.GetProperty("workflows").EnumerateArray().Select(w => w.GetProperty("id").GetString()), Has.Some.EqualTo("io.windlet.workflows.rent-a-machine-on-your-cloud"), "a member rents a machine of their own and brings it on (Windlet.Ui#223)");
        Assert.That((await Testbed.Json(await _ownerAgent.GetAsync(Route(workspace)))).GetProperty("note").GetString(), Does.Not.Contain(rent + ": "), "and its entry withholds nothing of it");
        Assert.That((await _ownerAgent.GetAsync($"{Route(workspace)}/workflows/{rent}")).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That((await _memberAgent.GetAsync($"{Route(workspace)}/workflows/io.windlet.workflows.no-such-thing")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "one that does not exist is still not found");
        Assert.That((await _memberAgent.GetAsync($"{Route(workspace)}/workflows/io.windlet.workflows.change-a-platform-setting")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "one of another lane is not named to an account");
    }
}
