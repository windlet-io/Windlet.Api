using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Api.Baas.Auth;
using CloudEventData;
using Contracts.Model.Accounting;
using Services;
using Tests.Fakes;
using Services.Queries;
using Contracts;

namespace Tests;

/// <summary>
/// Shared workspaces (Synion.Docs#94): a person's session or key opens a workspace they are a member of, the schema's
/// x-workspace says where each command may be sent, and the edge writes who acted. Over the real BaaS pipeline.
/// </summary>
[TestFixture]
public class WorkspaceTests
{
    private const string Ana = "6f2a1c4e-1111-4bbb-9ccc-000000000001";
    private const string Ben = "6f2a1c4e-2222-4bbb-9ccc-000000000002";
    private const string Cleo = "6f2a1c4e-3333-4bbb-9ccc-000000000003";
    private const string Workspace = "7c1e2d3f-4a5b-4c6d-8e9f-0a1b2c3d4e5f";
    private const string AnaKey = "ana-secret-key", BenKey = "ben-secret-key", CleoKey = "cleo-secret-key";
    private const string Invitation = "a1b2c3d4-0000-4000-8000-000000000001";

    private BaasServerFactory _factory = null!;
    private FakeDataReader _reader = null!;

    [SetUp]
    public void SetUp()
    {
        _reader = new FakeDataReader { FakeUserProfile = Person(Ana, "ana@example.com", AnaKey) };
        _reader.Profiles[Ben] = Person(Ben, "ben@example.com", BenKey);
        _reader.Profiles[Cleo] = Person(Cleo, "cleo@example.com", CleoKey);
        _reader.Profiles[Workspace] = new UserProfile { Id = Workspace, LicenseName = "Beta", Kind = "workspace", Name = "Acme video team", OwnerId = Ana };
        _reader.Members =
        [
            new MemberDto { DocType = "Member", WorkspaceId = Workspace, MemberId = Ana, Email = "ana@example.com", Role = WorkspaceRoles.Owner, CreatedAt = DateTime.UtcNow.AddDays(-1) },
            new MemberDto { DocType = "Member", WorkspaceId = Workspace, MemberId = Ben, Email = "ben@example.com", Role = WorkspaceRoles.Member, CreatedAt = DateTime.UtcNow }
        ];
        _factory = new BaasServerFactory(_reader);
    }

    [TearDown]
    public void TearDown() => _factory.Dispose();

    private static UserProfile Person(string id, string email, string key) => new() { Id = id, LicenseName = "Beta", Email = email, Hash = AuthConstants.Sha256Hex(key) };

    private HttpClient As(string key)
    {
        var c = _factory.CreateClient();
        c.DefaultRequestHeaders.Add(AuthConstants.ApiKeyHeaderName, key);
        return c;
    }

    private static StringContent Envelope(string schema, string type, object data, string tenant) =>
        new(JsonSerializer.Serialize(new
        {
            specversion = "1.0", id = Guid.NewGuid().ToString(), source = "urn:test:agent", type, datacontenttype = "application/json",
            dataschema = $"http://localhost/api/best/tenants/{tenant}/commands/{schema}/1.0", data
        }), Encoding.UTF8, "application/json");

    private static Task<HttpResponseMessage> Send(HttpClient c, string tenant, string schema, string type, object data) =>
        c.PostAsync($"/api/best/tenants/{tenant}/commands", Envelope(schema, type, data, tenant));

    private static JsonObject Queued(string schema, Func<JsonObject, bool>? where = null) =>
        Services.InMemoryMessageSender.GetAllRequests().Where(r => r.DataSchema?.ToString() == $"{schema}/1.0")
            .Select(r => r.Data switch { JsonObject o => o, var d => JsonNode.Parse(d is string s ? s : JsonSerializer.Serialize(d))!.AsObject() })
            .Last(o => where is null || where(o));

    private static async Task<string[]> CommandNames(HttpClient c, string tenant) =>
        JsonDocument.Parse(await (await c.GetAsync($"/api/best/tenants/{tenant}/commands")).Content.ReadAsStringAsync())
            .RootElement.GetProperty("commands").EnumerateArray().Select(x => x.GetProperty("schema").GetString()!).ToArray();

    // ── the door ──────────────────────────────────────────────────────────────

    [Test]
    public async Task A_member_s_own_key_opens_the_workspace_and_its_catalogue_lists_what_is_sent_there()
    {
        using var ben = As(BenKey);
        var members = await ben.GetAsync($"/api/best/tenants/{Workspace}/queries/list-workspace-members");
        Assert.That(members.StatusCode, Is.EqualTo(HttpStatusCode.OK), await members.Content.ReadAsStringAsync());
        Assert.That(await members.Content.ReadAsStringAsync(), Does.Contain("ana@example.com").And.Contain("Acme video team"));

        var asMember = await CommandNames(ben, Workspace);
        Assert.That(asMember, Does.Contain("start-project").And.Contain("invite-member").And.Contain("leave-workspace"));
        Assert.That(asMember, Does.Not.Contain("set-model-provider-key").And.Not.Contain("remove-member").And.Not.Contain("close-workspace"), "the owner's");
        Assert.That(asMember, Does.Not.Contain("create-workspace").And.Not.Contain("close-account").And.Not.Contain("revoke-api-key"), "a person's own");

        using var ana = As(AnaKey);
        Assert.That(await CommandNames(ana, Workspace), Does.Contain("set-model-provider-key").And.Contain("remove-member").And.Contain("close-workspace"));
    }

    [Test]
    public async Task A_member_works_in_the_workspace_a_stranger_s_key_is_not_a_credential_there_and_a_removed_member_s_stops_at_once()
    {
        using var ben = As(BenKey);
        var started = await Send(ben, Workspace, "start-project", "StartProject", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = Workspace, Name = "Launch video" });
        Assert.That(started.StatusCode, Is.EqualTo(HttpStatusCode.Created), await started.Content.ReadAsStringAsync());
        Assert.That(Queued("start-project")["TenantId"]!.GetValue<string>(), Is.EqualTo(Workspace), "made in the workspace, not in Ben's account");

        using var cleo = As(CleoKey);
        Assert.That((await cleo.GetAsync($"/api/best/tenants/{Workspace}/queries")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        var searches = _reader.KeyLookups;
        Assert.That((await cleo.GetAsync($"/api/best/tenants/{Ana}/queries")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That(_reader.KeyLookups, Is.EqualTo(searches), "on a person's route a key that does not open it costs no search");

        _reader.Members.RemoveAll(m => m.MemberId == Ben);
        Assert.That((await ben.GetAsync($"/api/best/tenants/{Workspace}/queries")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), "the Member document is read at every call");
        Assert.That((await ben.GetAsync($"/api/best/tenants/{Ben}/queries")).StatusCode, Is.EqualTo(HttpStatusCode.OK), "his own account is untouched");
    }

    [Test]
    public async Task A_member_changes_no_key_and_sends_no_personal_command_in_a_workspace()
    {
        using var ben = As(BenKey);
        var key = await Send(ben, Workspace, "set-model-provider-key", "SetModelProviderKey", new { TenantId = Workspace, Provider = "openai", Key = "sk-test-1234567890abcdef" });
        Assert.That(key.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That(await key.Content.ReadAsStringAsync(), Does.Contain("OPERATION_NOT_ALLOWED").And.Contain("owner"));

        var close = await Send(ben, Workspace, "close-account", "CloseAccount", new { CorrelationId = Workspace, TenantId = Workspace });
        Assert.That(close.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That(await close.Content.ReadAsStringAsync(), Does.Contain("your own account"));

        using var ana = As(AnaKey);
        var nested = await Send(ana, Workspace, "create-workspace", "CreateWorkspace", new { TenantId = Workspace, Name = "Inside" });
        Assert.That(nested.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), "a workspace is opened from a person's own account");
        var invite = await Send(ana, Ana, "invite-member", "InviteMember", new { TenantId = Ana, Email = "x@example.com" });
        Assert.That(invite.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), "nobody is invited into a person's own account");
    }

    // ── the edge ──────────────────────────────────────────────────────────────

    [Test]
    public async Task A_workspace_is_opened_under_an_id_the_studio_chose_with_its_owner_s_email()
    {
        using var ana = As(AnaKey);
        var r = await Send(ana, Ana, "create-workspace", "CreateWorkspace", new { CorrelationId = Ben, TenantId = Ana, Name = "Acme video team", OwnerEmail = "someone@else.com" });
        Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.Created), await r.Content.ReadAsStringAsync());
        var sent = Queued("create-workspace", o => o["Name"]?.GetValue<string>() == "Acme video team");
        var id = sent["CorrelationId"]!.GetValue<string>();
        Assert.That(id, Is.Not.EqualTo(Ben), "never an id the caller chose: a workspace must never land on someone's account");
        Assert.That(Guid.TryParse(id, out _), Is.True);
        Assert.That(sent["OwnerEmail"]!.GetValue<string>(), Is.EqualTo("ana@example.com"));
        Assert.That(JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.GetProperty("correlationId").GetString(), Is.EqualTo(id), "the 201 says which");
    }

    [Test]
    public async Task An_invitation_names_who_invited_and_an_address_already_in_or_waiting_is_refused_in_words()
    {
        using var ben = As(BenKey);
        var r = await Send(ben, Workspace, "invite-member", "InviteMember", new { TenantId = Workspace, Email = " Cleo@Example.com ", InvitedBy = Ana });
        Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.Created), await r.Content.ReadAsStringAsync());
        var sent = Queued("invite-member", o => o["Email"]?.GetValue<string>() == "cleo@example.com");
        Assert.That((sent["CorrelationId"]!.GetValue<string>(), sent["InvitedBy"]!.GetValue<string>(), sent["InvitedByEmail"]!.GetValue<string>()),
            Is.EqualTo((Workspace, Ben, "ben@example.com")), "who invited is the caller, whatever the payload said");
        Assert.That(Guid.TryParse(sent["InvitationId"]!.GetValue<string>(), out _), Is.True);

        var member = await Send(ben, Workspace, "invite-member", "InviteMember", new { TenantId = Workspace, Email = "ana@example.com" });
        Assert.That(member.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await member.Content.ReadAsStringAsync(), Does.Contain("already in this workspace"));

        _reader.Invitations.Add(new InvitationDto { Id = Invitation, DocType = "Invitation", WorkspaceId = Workspace, Email = "cleo@example.com", Status = "pending", CreatedAt = DateTime.UtcNow, ExpiresAt = DateTime.UtcNow.AddDays(14) });
        var waiting = await Send(ben, Workspace, "invite-member", "InviteMember", new { TenantId = Workspace, Email = "cleo@example.com" });
        Assert.That(await waiting.Content.ReadAsStringAsync(), Does.Contain("still waiting"));

        var notAnEmail = await Send(ben, Workspace, "invite-member", "InviteMember", new { TenantId = Workspace, Email = "cleo at example" });
        Assert.That(await notAnEmail.Content.ReadAsStringAsync(), Does.Contain("one email address"));
    }

    [Test]
    public async Task Only_the_account_with_the_invited_address_answers_and_the_answer_names_it()
    {
        _reader.Invitations.Add(new InvitationDto { Id = Invitation, DocType = "Invitation", WorkspaceId = Workspace, Name = "Acme video team", Email = "cleo@example.com", Status = "pending", CreatedAt = DateTime.UtcNow, ExpiresAt = DateTime.UtcNow.AddDays(14) });

        using var cleo = As(CleoKey);
        var waiting = await cleo.GetAsync($"/api/best/tenants/{Cleo}/queries/list-invitations");
        Assert.That(await waiting.Content.ReadAsStringAsync(), Does.Contain(Invitation).And.Contain("Acme video team"));

        var accepted = await Send(cleo, Cleo, "accept-invitation", "AcceptInvitation", new { TenantId = Cleo, InvitationId = Invitation, MemberId = Ana });
        Assert.That(accepted.StatusCode, Is.EqualTo(HttpStatusCode.Created), await accepted.Content.ReadAsStringAsync());
        var sent = Queued("accept-invitation", o => o["MemberId"]?.GetValue<string>() == Cleo);
        Assert.That((sent["CorrelationId"]!.GetValue<string>(), sent["MemberEmail"]!.GetValue<string>()), Is.EqualTo((Workspace, "cleo@example.com")));

        using var ana = As(AnaKey);
        var other = await Send(ana, Ana, "accept-invitation", "AcceptInvitation", new { TenantId = Ana, InvitationId = Invitation });
        Assert.That(other.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await other.Content.ReadAsStringAsync(), Does.Contain("another email address"));

        _reader.Invitations[0].ExpiresAt = DateTime.UtcNow.AddMinutes(-1);
        var late = await Send(cleo, Cleo, "accept-invitation", "AcceptInvitation", new { TenantId = Cleo, InvitationId = Invitation });
        Assert.That(await late.Content.ReadAsStringAsync(), Does.Contain("expired"));
    }

    [Test]
    public async Task The_owner_removes_a_member_but_never_themselves_and_does_not_leave()
    {
        using var ana = As(AnaKey);
        var self = await Send(ana, Workspace, "remove-member", "RemoveMember", new { TenantId = Workspace, MemberId = Ana });
        Assert.That(await self.Content.ReadAsStringAsync(), Does.Contain("does not remove themselves"));
        var stranger = await Send(ana, Workspace, "remove-member", "RemoveMember", new { TenantId = Workspace, MemberId = Cleo });
        Assert.That(await stranger.Content.ReadAsStringAsync(), Does.Contain("not in this workspace"));
        var leave = await Send(ana, Workspace, "leave-workspace", "LeaveWorkspace", new { TenantId = Workspace });
        Assert.That(await leave.Content.ReadAsStringAsync(), Does.Contain("hand it to a member first"), "the owner never leaves");

        var removed = await Send(ana, Workspace, "remove-member", "RemoveMember", new { TenantId = Workspace, MemberId = Ben.ToUpperInvariant() });
        Assert.That(removed.StatusCode, Is.EqualTo(HttpStatusCode.Created), await removed.Content.ReadAsStringAsync());
        var sent = Queued("remove-member", o => o["MemberId"]?.GetValue<string>() == Ben);
        Assert.That((sent["RemovedBy"]!.GetValue<string>(), sent["CorrelationId"]!.GetValue<string>()), Is.EqualTo((Ana, Workspace)));
    }

    [Test]
    public async Task The_owner_hands_over_only_to_a_member_and_a_member_hands_over_nothing()
    {
        using var ana = As(AnaKey);
        var self = await Send(ana, Workspace, "hand-over-workspace", "HandOverWorkspace", new { TenantId = Workspace, NewOwnerId = Ana });
        Assert.That(await self.Content.ReadAsStringAsync(), Does.Contain("own it already"));
        var stranger = await Send(ana, Workspace, "hand-over-workspace", "HandOverWorkspace", new { TenantId = Workspace, NewOwnerId = Cleo });
        Assert.That(await stranger.Content.ReadAsStringAsync(), Does.Contain("not in this workspace"));
        using (var ben = As(BenKey))
        {
            var taken = await Send(ben, Workspace, "hand-over-workspace", "HandOverWorkspace", new { TenantId = Workspace, NewOwnerId = Ben });
            Assert.That(taken.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), "the owner's alone");
        }

        var handed = await Send(ana, Workspace, "hand-over-workspace", "HandOverWorkspace", new { TenantId = Workspace, NewOwnerId = Ben.ToUpperInvariant() });
        Assert.That(handed.StatusCode, Is.EqualTo(HttpStatusCode.Created), await handed.Content.ReadAsStringAsync());
        var sent = Queued("hand-over-workspace", o => o["NewOwnerId"]?.GetValue<string>() == Ben);
        Assert.That((sent["HandedBy"]!.GetValue<string>(), sent["CorrelationId"]!.GetValue<string>()), Is.EqualTo((Ana, Workspace)));
    }

    [Test]
    public async Task The_owner_never_leaves_even_alone_and_an_owner_s_account_closes_after_a_hand_over_or_a_close()
    {
        _reader.Members.RemoveAll(m => m.MemberId == Ben);
        using var ana = As(AnaKey);
        var leave = await Send(ana, Workspace, "leave-workspace", "LeaveWorkspace", new { TenantId = Workspace });
        Assert.That(await leave.Content.ReadAsStringAsync(), Does.Contain("close-workspace"), "alone, closing is the command that asks first");

        var close = await Send(ana, Ana, "close-account", "CloseAccount", new { CorrelationId = Ana, TenantId = Ana });
        Assert.That(await close.Content.ReadAsStringAsync(), Does.Contain("hand-over-workspace"), "the way out names the hand-over");
    }

    [Test]
    public async Task A_hand_over_goes_to_nobody_whose_account_is_closed_or_who_owns_the_most_workspaces()
    {
        using var ana = As(AnaKey);
        _reader.Profiles[Ben].ClosedAt = DateTime.UtcNow.AddDays(-1);
        var closed = await Send(ana, Workspace, "hand-over-workspace", "HandOverWorkspace", new { TenantId = Workspace, NewOwnerId = Ben });
        Assert.That(await closed.Content.ReadAsStringAsync(), Does.Contain("account is closed"), "a closed account opens no workspace: it would be left ownerless");

        _reader.Profiles[Ben].ClosedAt = null;
        for (var i = 0; i < WorkspaceEdge.MaxOwned; i++)
            _reader.Members.Add(new MemberDto { DocType = "Member", WorkspaceId = $"b0000000-0000-4000-8000-0000000000{i:00}", MemberId = Ben, Email = "ben@example.com", Role = WorkspaceRoles.Owner });
        var full = await Send(ana, Workspace, "hand-over-workspace", "HandOverWorkspace", new { TenantId = Workspace, NewOwnerId = Ben });
        Assert.That(await full.Content.ReadAsStringAsync(), Does.Contain($"owns {WorkspaceEdge.MaxOwned} workspaces"));
    }

    // ── who sent it (Synion.Docs#98) ──────────────────────────────────────────

    [Test]
    public async Task Every_command_names_its_sender_after_validation_and_no_caller_names_its_own()
    {
        using var ben = As(BenKey);
        var own = await Send(ben, Workspace, "start-project", "StartProject", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = Workspace, Name = "Mine", SenderId = Ana, SenderKind = "page" });
        Assert.That(own.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "the strict schema refuses a sender the caller wrote");

        var project = Guid.NewGuid().ToString();
        ben.DefaultRequestHeaders.Add(CommandSender.OnBehalfOfHeader, $"page:{Ana}");
        var sent = await Send(ben, Workspace, "start-project", "StartProject", new { CorrelationId = project, TenantId = Workspace, Name = "Shared" });
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), await sent.Content.ReadAsStringAsync());
        var queued = Queued("start-project", o => o["CorrelationId"]?.GetValue<string>() == project);
        Assert.That((queued["SenderId"]!.GetValue<string>(), queued["SenderKind"]!.GetValue<string>()), Is.EqualTo((Ben, "agent")),
            "the person whose key it is, on the workspace's route too; a person's key cannot name someone else");
    }

    [Test]
    public async Task The_platform_credential_names_the_flow_s_sender_and_otherwise_itself()
    {
        using var platform = As("dev-platform-secret-synion");
        var first = Guid.NewGuid().ToString();
        platform.DefaultRequestHeaders.Add(CommandSender.OnBehalfOfHeader, $"agent:{Ana}");
        Assert.That((await Send(platform, Workspace, "start-project", "StartProject", new { CorrelationId = first, TenantId = Workspace, Name = "For Ana" })).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        var carried = Queued("start-project", o => o["CorrelationId"]?.GetValue<string>() == first);
        Assert.That((carried["SenderId"]!.GetValue<string>(), carried["SenderKind"]!.GetValue<string>()), Is.EqualTo((Ana, "agent")));

        platform.DefaultRequestHeaders.Remove(CommandSender.OnBehalfOfHeader);
        platform.DefaultRequestHeaders.Add(CommandSender.OnBehalfOfHeader, "nobody");
        var second = Guid.NewGuid().ToString();
        Assert.That((await Send(platform, Workspace, "start-project", "StartProject", new { CorrelationId = second, TenantId = Workspace, Name = "For nobody" })).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        var itself = Queued("start-project", o => o["CorrelationId"]?.GetValue<string>() == second);
        Assert.That((itself["SenderId"]!.GetValue<string>(), itself["SenderKind"]!.GetValue<string>()), Is.EqualTo(("platform", "system")), "a header that names no one is no one");
    }

    [Test]
    public void A_sender_header_is_one_kind_and_one_id()
    {
        Assert.That(CommandSender.Parse("agent:6f2a1c4e"), Is.EqualTo(new CommandSender("6f2a1c4e", "agent")));
        Assert.That(CommandSender.Parse(" Page : abc "), Is.EqualTo(new CommandSender("abc", "page")));
        Assert.That(new[] { null, "", "abc", ":abc", "owner:abc", "page:", "page:a b", "page:" + new string('a', 129) }.Select(CommandSender.Parse), Is.All.Null);
    }

    [Test]
    public async Task The_history_names_each_change_s_author_a_member_by_address_and_someone_gone_as_a_former_member()
    {
        var at = DateTime.UtcNow;
        _reader.Changes =
        [
            new ChangeDto { Id = "change:1", DocType = "Change", TenantId = Workspace, CreatedAt = at.AddMinutes(-3), SenderId = Ana, SenderKind = "page", CommandType = "StartProduction", ProjectId = "p1", ProductionId = "x1" },
            new ChangeDto { Id = "change:2", DocType = "Change", TenantId = Workspace, CreatedAt = at.AddMinutes(-2), SenderId = Ben, SenderKind = "agent", CommandType = "RenameProduction", ProjectId = "p1", ProductionId = "x1" },
            new ChangeDto { Id = "change:3", DocType = "Change", TenantId = Workspace, CreatedAt = at.AddMinutes(-1), SenderId = Cleo, SenderKind = "page", CommandType = "StartProject", ProjectId = "p2" },
            new ChangeDto { Id = "change:4", DocType = "Change", TenantId = Workspace, CreatedAt = at, SenderId = "admin-1", SenderKind = "admin", CommandType = "SubmitSupportReply" }
        ];
        using var ben = As(BenKey);
        var all = JsonNode.Parse(await (await ben.GetAsync($"/api/best/tenants/{Workspace}/queries/list-changes")).Content.ReadAsStringAsync())!["changes"]!.AsArray();
        Assert.That(all.Select(c => c!["who"]!["email"]?.GetValue<string>() ?? (c!["who"]!["former"]!.GetValue<bool>() ? "former" : c!["who"]!["name"]?.GetValue<string>())),
            Is.EqualTo(new[] { "Sudio support", "former", "ben@example.com", "ana@example.com" }), "newest first; Cleo is not in it");
        Assert.That(all[0]!["who"]!["id"]!.GetValue<string>(), Is.Empty, "Sudio support is named, never identified");
        _reader.Profiles[Ben].ClosedAt = at;
        var closed = JsonNode.Parse(await (await As(AnaKey).GetAsync($"/api/best/tenants/{Workspace}/queries/list-changes")).Content.ReadAsStringAsync())!["changes"]!.AsArray();
        Assert.That(closed[2]!["who"]!["email"], Is.Null, "a member whose account closed reads as a former member");
        Assert.That(closed[2]!["who"]!["former"]!.GetValue<bool>(), Is.True);
        _reader.Profiles[Ben].ClosedAt = null;
        var none = JsonNode.Parse(await (await ben.GetAsync($"/api/best/tenants/{Workspace}/queries/list-changes?projectId=p2&productionId=x1")).Content.ReadAsStringAsync())!["changes"]!.AsArray();
        Assert.That(none, Is.Empty, "both filters hold: x1 is not a production of p2");
        var one = JsonNode.Parse(await (await ben.GetAsync($"/api/best/tenants/{Workspace}/queries/list-changes?productionId=X1")).Content.ReadAsStringAsync())!["changes"]!.AsArray();
        Assert.That(one.Select(c => c!["command"]!.GetValue<string>()), Is.EqualTo(new[] { "RenameProduction", "StartProduction" }));
        Assert.That(one.Select(c => c!["who"]!["kind"]!.GetValue<string>()), Is.EqualTo(new[] { "agent", "page" }));
    }

    // ── the rules, in words ───────────────────────────────────────────────────

    [Test]
    public void Each_rule_lets_in_who_it_names_and_says_why_to_the_others()
    {
        Assert.That(WorkspaceGate.Refusal("close-account", WorkspaceGate.Personal, WorkspaceRoles.Own, Ana), Is.Null);
        Assert.That(WorkspaceGate.Refusal("close-account", WorkspaceGate.Personal, WorkspaceRoles.Owner, Ana), Does.Contain($"/api/best/tenants/{Ana}"));
        Assert.That(WorkspaceGate.Refusal("invite-member", WorkspaceGate.InWorkspace, WorkspaceRoles.Member, Ben), Is.Null);
        Assert.That(WorkspaceGate.Refusal("invite-member", WorkspaceGate.InWorkspace, WorkspaceRoles.Own, Ben), Does.Contain("list-workspaces"));
        Assert.That(WorkspaceGate.Refusal("set-feature-setting", WorkspaceGate.Owner, WorkspaceRoles.Own, Ana), Is.Null, "a person's own account is theirs to set");
        Assert.That(WorkspaceGate.Refusal("set-feature-setting", WorkspaceGate.Owner, WorkspaceRoles.Owner, Ana), Is.Null);
        Assert.That(WorkspaceGate.Refusal("set-feature-setting", WorkspaceGate.Owner, WorkspaceRoles.Member, Ben), Does.Contain("owner"));
        Assert.That(WorkspaceGate.Refusal("close-workspace", WorkspaceGate.WorkspaceOwner, WorkspaceRoles.Own, Ana), Does.Contain("workspace's route"));
        Assert.That(WorkspaceGate.Refusal("close-workspace", WorkspaceGate.WorkspaceOwner, WorkspaceRoles.Member, Ben), Does.Contain("Only the workspace's owner"));
        Assert.That(WorkspaceGate.Refusal("start-project", null, WorkspaceRoles.Member, Ben), Is.Null, "everything else: any member");
    }

    [Test]
    public async Task The_platform_credential_is_named_by_nobody_but_gets_the_ids_it_did_not_mint()
    {
        var ce = new CloudEventRequest { Data = new JsonObject { ["TenantId"] = Ana, ["Name"] = "Lane" } };
        Assert.That(await WorkspaceEdge.EnrichAsync("create-workspace", ce, Ana, null, _reader, DateTime.UtcNow), Is.Null);
        var data = (JsonObject)ce.Data!;
        Assert.That(Guid.TryParse(data["CorrelationId"]!.GetValue<string>(), out _), Is.True);
        Assert.That(data.ContainsKey("OwnerEmail"), Is.False, "the platform names the owner itself");
    }
}

/// <summary>The Api host (the UI's server and the director call it): the same Member document opens a workspace's routes, never a personal one.</summary>
[TestFixture]
public class WorkspaceApiHostTests
{
    private const string Ana = "6f2a1c4e-1111-4bbb-9ccc-000000000001";
    private const string Ben = "6f2a1c4e-2222-4bbb-9ccc-000000000002";
    private const string Cleo = "6f2a1c4e-3333-4bbb-9ccc-000000000003";
    private const string Workspace = "7c1e2d3f-4a5b-4c6d-8e9f-0a1b2c3d4e5f";

    private ApiServerFactory _factory = null!;

    [SetUp]
    public void SetUp()
    {
        var reader = new FakeDataReader { FakeUserProfile = new UserProfile { Id = Ana, LicenseName = "Beta", Email = "ana@example.com", Hash = AuthConstants.Sha256Hex("ana-key") } };
        reader.Profiles[Ben] = new UserProfile { Id = Ben, LicenseName = "Beta", Email = "ben@example.com", Hash = AuthConstants.Sha256Hex("ben-key") };
        reader.Profiles[Cleo] = new UserProfile { Id = Cleo, LicenseName = "Beta", Email = "cleo@example.com", Hash = AuthConstants.Sha256Hex("cleo-key") };
        reader.Profiles[Workspace] = new UserProfile { Id = Workspace, LicenseName = "Beta", Kind = "workspace", Name = "Acme video team", OwnerId = Ana };
        reader.Members =
        [
            new MemberDto { DocType = "Member", WorkspaceId = Workspace, MemberId = Ana, Role = WorkspaceRoles.Owner },
            new MemberDto { DocType = "Member", WorkspaceId = Workspace, MemberId = Ben, Role = WorkspaceRoles.Member }
        ];
        _factory = new ApiServerFactory(reader);
    }

    [TearDown]
    public void TearDown() => _factory.Dispose();

    private HttpClient As(string key)
    {
        var c = _factory.CreateClient();
        c.DefaultRequestHeaders.Add(Api.Auth.AuthConstants.ApiKeyHeaderName, key);
        return c;
    }

    [Test]
    public async Task A_member_reads_the_workspace_but_never_its_personal_routes_and_only_the_owner_its_settings()
    {
        using var ben = As("ben-key");
        var projects = await ben.GetAsync($"/api/synion/tenants/{Workspace}/projects");
        Assert.That(projects.StatusCode, Is.EqualTo(HttpStatusCode.OK), await projects.Content.ReadAsStringAsync());
        Assert.That((await ben.PostAsync($"/api/synion/tenants/{Workspace}/apikeys", null)).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), "a workspace takes no key");
        Assert.That((await ben.GetAsync($"/api/synion/tenants/{Workspace}/support")).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), "a support thread is a person's");
        Assert.That((await ben.GetAsync($"/api/synion/tenants/{Workspace}/integrations/youtube/connect-url")).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), "the channel is the owner's");

        using var ana = As("ana-key");
        Assert.That((await ana.GetAsync($"/api/synion/tenants/{Workspace}/integrations/youtube/connect-url")).StatusCode, Is.Not.EqualTo(HttpStatusCode.Forbidden));

        using var cleo = As("cleo-key");
        Assert.That((await cleo.GetAsync($"/api/synion/tenants/{Workspace}/projects")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), "a stranger's key is no credential there");
    }

    [Test]
    public async Task A_member_reads_the_workspace_s_history_and_a_stranger_does_not()
    {
        using var ben = As("ben-key");
        var history = await ben.GetAsync($"/api/synion/tenants/{Workspace}/changes?productionId=x1");
        Assert.That(history.StatusCode, Is.EqualTo(HttpStatusCode.OK), await history.Content.ReadAsStringAsync());
        Assert.That(await history.Content.ReadAsStringAsync(), Does.Contain("\"changes\""));
        using var cleo = As("cleo-key");
        Assert.That((await cleo.GetAsync($"/api/synion/tenants/{Workspace}/changes")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    [Test]
    public async Task The_page_reads_how_the_person_stands_and_the_lists_where_they_belong()
    {
        using var ben = As("ben-key");
        var tenant = await ben.GetAsync($"/api/synion/tenants/{Workspace}");
        var body = JsonDocument.Parse(await tenant.Content.ReadAsStringAsync()).RootElement;
        Assert.That((body.GetProperty("standing").GetString(), body.GetProperty("workspace").GetProperty("name").GetString()), Is.EqualTo(("member", "Acme video team")));
        Assert.That((await ben.GetAsync($"/api/synion/tenants/{Workspace}/members")).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That((await ben.GetAsync($"/api/synion/tenants/{Workspace}/workspaces")).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), "a person's list is read on their own route");
        Assert.That((await ben.GetAsync($"/api/synion/tenants/{Workspace}/invitations")).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        var own = await ben.GetAsync($"/api/synion/tenants/{Ben}/workspaces");
        Assert.That(await own.Content.ReadAsStringAsync(), Does.Contain(Workspace));
        var mine = JsonDocument.Parse(await (await ben.GetAsync($"/api/synion/tenants/{Ben}")).Content.ReadAsStringAsync()).RootElement;
        Assert.That(mine.GetProperty("standing").GetString(), Is.EqualTo("own"));
    }
}

/// <summary>Review findings on the workspace gates and edge (Synion.Docs#94): each one a door that was ajar.</summary>
[TestFixture]
public class WorkspaceReviewTests
{
    private const string Ana = "6f2a1c4e-1111-4bbb-9ccc-000000000001";
    private const string Ben = "6f2a1c4e-2222-4bbb-9ccc-000000000002";
    private const string Workspace = "7c1e2d3f-4a5b-4c6d-8e9f-0a1b2c3d4e5f";

    private static FakeDataReader Reader()
    {
        var reader = new FakeDataReader { FakeUserProfile = new UserProfile { Id = Ana, LicenseName = "Beta", Email = "ana@example.com", Hash = AuthConstants.Sha256Hex("ana-key") } };
        reader.Profiles[Ben] = new UserProfile { Id = Ben, LicenseName = "Beta", Email = "ben@example.com", Hash = AuthConstants.Sha256Hex("ben-key") };
        reader.Profiles[Workspace] = new UserProfile { Id = Workspace, LicenseName = "Beta", Kind = "workspace", Name = "Acme video team", OwnerId = Ana };
        reader.Members =
        [
            new MemberDto { DocType = "Member", WorkspaceId = Workspace, MemberId = Ana, Email = "ana@example.com", Role = WorkspaceRoles.Owner, Name = "Acme video team" },
            new MemberDto { DocType = "Member", WorkspaceId = Workspace, MemberId = Ben, Email = "ben@example.com", Role = WorkspaceRoles.Member, Name = "Acme video team" }
        ];
        return reader;
    }

    [Test]
    public async Task A_workspace_is_let_in_on_its_own_id_only_never_another_spelling_of_it()
    {
        var reader = Reader();
        Assert.That((await WorkspaceAccess.RoleAsync(reader, Ben, Workspace)).Role, Is.EqualTo(WorkspaceRoles.Member));
        Assert.That((await WorkspaceAccess.RoleAsync(reader, Ben, Workspace.ToUpperInvariant())).Role, Is.Null, "the work would be keyed under a second id");
    }

    [Test]
    public async Task A_closed_account_opens_no_workspace_and_an_owner_cannot_close_theirs_under_one()
    {
        var reader = Reader();
        reader.Profiles[Ben].ClosedAt = DateTime.UtcNow;
        Assert.That((await WorkspaceAccess.RoleAsync(reader, Ben, Workspace)).Role, Is.Null, "closing is for good, its workspaces included");

        var close = new CloudEventRequest { Data = new JsonObject { ["CorrelationId"] = Ana, ["TenantId"] = Ana } };
        Assert.That(await WorkspaceEdge.EnrichAsync("close-account", close, Ana, Ana, reader, DateTime.UtcNow), Does.Contain("You own the workspace 'Acme video team'"));
        var benClose = new CloudEventRequest { Data = new JsonObject { ["CorrelationId"] = Ben, ["TenantId"] = Ben } };
        Assert.That(await WorkspaceEdge.EnrichAsync("close-account", benClose, Ben, Ben, reader, DateTime.UtcNow), Is.Null, "a member closes as anyone does");
    }

    [Test]
    public async Task What_the_aggregate_would_drop_is_refused_in_words_first()
    {
        var reader = Reader();
        var blank = new CloudEventRequest { Data = new JsonObject { ["TenantId"] = Ana, ["Name"] = "   " } };
        Assert.That(await WorkspaceEdge.EnrichAsync("create-workspace", blank, Ana, Ana, reader, DateTime.UtcNow), Does.StartWith("Name must say something"));

        reader.Profiles["cleo"] = new UserProfile { Id = "cleo", LicenseName = "Beta", Email = "cleo@example.com" };
        for (var i = reader.Members.Count; i < WorkspaceEdge.MaxMembers; i++)
            reader.Members.Add(new MemberDto { DocType = "Member", WorkspaceId = Workspace, MemberId = $"p{i}", Role = WorkspaceRoles.Member });
        reader.Invitations.Add(new InvitationDto { Id = "a1b2c3d4-0000-4000-8000-000000000001", DocType = "Invitation", WorkspaceId = Workspace, Email = "cleo@example.com", Status = "pending", ExpiresAt = DateTime.UtcNow.AddDays(1) });
        var accept = new CloudEventRequest { Data = new JsonObject { ["TenantId"] = "cleo", ["InvitationId"] = "a1b2c3d4-0000-4000-8000-000000000001" } };
        Assert.That(await WorkspaceEdge.EnrichAsync("accept-invitation", accept, "cleo", "cleo", reader, DateTime.UtcNow), Does.StartWith("That workspace is full"));
    }

    [Test]
    public async Task Onboarding_takes_the_email_Hanko_verified_never_the_one_the_payload_says()
    {
        using var factory = new HankoFactory(Reader());
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "session-of-dora");
        var body = new StringContent(JsonSerializer.Serialize(new
        {
            specversion = "1.0", id = Guid.NewGuid().ToString(), source = "accounting", type = "OnboardIndividual", datacontenttype = "application/json",
            dataschema = "onboard-individual/1.0", data = new { UserId = "dora", Email = "victim@example.com", License = "Beta" }
        }), Encoding.UTF8, "application/json");
        var r = await http.PostAsync("/api/synion", body);
        Assert.That((int)r.StatusCode, Is.EqualTo(202), await r.Content.ReadAsStringAsync());
        var sent = Services.InMemoryMessageSender.GetAllRequests().Where(q => q.DataSchema?.ToString() == "onboard-individual/1.0")
            .Select(q => q.Data is JsonObject o ? o : JsonNode.Parse(q.Data is string s ? s : JsonSerializer.Serialize(q.Data))!.AsObject())
            .Last(o => o["UserId"]?.GetValue<string>() == "dora");
        Assert.That(sent["Email"]!.GetValue<string>(), Is.EqualTo("dora@verified.example"), "an invitation to victim@ must never be hers to accept");
    }

    /// <summary>The Development host (any caller) with Hanko's /me answered for one session.</summary>
    private sealed class HankoFactory(FakeDataReader reader) : ApiServerFactory(reader)
    {
        protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseEnvironment("Development");
            builder.ConfigureServices(services =>
            {
                foreach (var d in services.Where(d => d.ServiceType == typeof(Api.Auth.IHankoPeople)).ToList()) services.Remove(d);
                services.AddSingleton<Api.Auth.IHankoPeople>(new People());
            });
        }
    }

    private sealed class People : Api.Auth.IHankoPeople
    {
        public Task<(bool Read, string? Email)> PrimaryEmailAsync(string sessionToken, CancellationToken ct) =>
            Task.FromResult(sessionToken == "session-of-dora" ? (true, (string?)"dora@verified.example") : (false, (string?)null));
    }
}

/// <summary>The director and the channel's owner on a workspace (review findings, Synion.Docs#94).</summary>
[TestFixture]
public class WorkspaceDirectorTests
{
    [Test]
    public async Task The_director_reads_the_catalogue_of_the_route_and_the_caller_it_acts_for_not_one_another_cached()
    {
        var best = new RouteBest();
        var assistant = new Services.Assistant.StudioAssistant(new NoModel(), new PageContextOver(best), new RealSchemaProvider(), new Contracts.Model.AppSettings(), Microsoft.Extensions.Logging.Abstractions.NullLogger<Services.Assistant.StudioAssistant>.Instance);
        var person = new Services.Assistant.AssistantCredential("session-of-ana", null);

        Assert.That(await assistant.EntryAsync("ana", person, "create-workspace", CancellationToken.None), Is.Not.Null);
        Assert.That(await assistant.EntryAsync("workspace-1", person, "invite-member", CancellationToken.None), Is.Not.Null, "the workspace's own list, not the person's cached one");
        Assert.That(await assistant.EntryAsync("workspace-1", person, "create-workspace", CancellationToken.None), Is.Null);
    }

    // Synion.Docs#103: asked on a workspace's page to "open a new workspace of my own", the director started a PROJECT in the workspace:
    // nothing it read said the page was in a shared workspace, or where the person's own commands go.
    [Test]
    public async Task The_page_context_names_the_account_it_is_in_the_person_s_role_and_their_own_route()
    {
        const string ana = "6f2a1c4e-1111-4bbb-9ccc-000000000001", ben = "6f2a1c4e-2222-4bbb-9ccc-000000000002", workspace = "7c1e2d3f-4a5b-4c6d-8e9f-0a1b2c3d4e5f";
        var best = new ProfileBest(new()
        {
            [workspace] = $$$"""{"tenantId":"{{{workspace}}}","workspace":{"name":"Acme video team","ownerId":"{{{ana}}}"}}""",
            [ben] = $$"""{"tenantId":"{{ben}}","workspace":null}"""
        });
        var page = new Services.Assistant.AssistantPage { Path = $"/tenants/{workspace}/projects" };

        async Task<JsonNode> Account(string tenant, string? person, Services.Assistant.AssistantPage? on = null) =>
            JsonNode.Parse(await Services.Assistant.PageContext.ReadAsync(new PageContextOver(best), tenant, new Services.Assistant.AssistantCredential("session", null, person), on ?? page, CancellationToken.None))!["account"]!;

        var asMember = await Account(workspace, ben.ToUpperInvariant());
        Assert.That((asMember["kind"]!.GetValue<string>(), asMember["name"]!.GetValue<string>(), asMember["yourRole"]!.GetValue<string>(), asMember["yourOwnRoute"]!.GetValue<string>()),
            Is.EqualTo(("shared workspace", "Acme video team", "member", ben)));
        Assert.That(asMember["says"]!.GetValue<string>(), Does.Contain("create-workspace").And.Contain("yourOwnRoute"));
        Assert.That((await Account(workspace, ana))["yourRole"]!.GetValue<string>(), Is.EqualTo("owner"));

        var own = await Account(ben, ben, new Services.Assistant.AssistantPage { Path = $"/tenants/{ben}/account" });
        Assert.That((own["kind"]!.GetValue<string>(), own["id"]!.GetValue<string>(), own["yourOwnRoute"]), Is.EqualTo(("own", ben, (JsonNode?)null)), "on a page of no project too: their own account, said so");

        var unread = await Account("8a000000-0000-4000-8000-000000000009", ben);
        Assert.That((unread["unread"]!.GetValue<string>(), unread["yourOwnRoute"]!.GetValue<string>()), Is.EqualTo(("get-tenant-profile could not be read just now: ask it yourself.", ben)), "never guessed");
        Assert.That(own["limitsNearlyReached"], Is.Null, "no usage, nothing near: nothing said");
    }

    // get-page-context (2026-10-21, sudio-review): a page offers only what the workspace door lets the person send there. A member of a
    // shared workspace is not offered the owner's set-default-project on its project's page; the owner and the person's own account are.
    [Test]
    public async Task A_page_offers_a_member_none_of_the_owners_commands()
    {
        const string ana = "6f2a1c4e-1111-4bbb-9ccc-000000000001", ben = "6f2a1c4e-2222-4bbb-9ccc-000000000002", workspace = "7c1e2d3f-4a5b-4c6d-8e9f-0a1b2c3d4e5f";
        const string project = "cccccccc-0000-4000-8000-000000000001";
        var best = new Tests.Fakes.PageContextOver(new ProjectPageBest(new()
        {
            [workspace] = $$$"""{"tenantId":"{{{workspace}}}","workspace":{"name":"Acme video team","ownerId":"{{{ana}}}"}}""",
            [ben] = $$"""{"tenantId":"{{ben}}","workspace":null}"""
        }, project));
        async Task<string[]> Offered(string tenant, string person) =>
            JsonNode.Parse(await Services.Assistant.PageContext.ReadAsync(best, tenant, new Services.Assistant.AssistantCredential("session", null, person),
                    new Services.Assistant.AssistantPage { Path = $"/tenants/{tenant}/projects/{project}" }, CancellationToken.None))!["actions"]!.AsArray()
                .Select(a => a!["command"]!.GetValue<string>()).ToArray();

        var asMember = await Offered(workspace, ben);
        Assert.That(asMember, Does.Not.Contain("set-default-project"), "the owner's to send: the door would answer 403");
        Assert.That(asMember, Does.Contain("rename-project").And.Contain("start-production"), "what a member may send is still offered");
        Assert.That(await Offered(workspace, ana), Does.Contain("set-default-project"), "the workspace's owner");
        Assert.That(await Offered(ben, ben), Does.Contain("set-default-project"), "their own account");
    }

    private sealed class ProjectPageBest(Dictionary<string, string> profiles, string project) : Services.Assistant.IBestSurface
    {
        public Task<Services.Assistant.BestAnswer> GetAsync(string tenantId, string path, Services.Assistant.AssistantCredential credential, CancellationToken ct) =>
            Task.FromResult(path switch
            {
                "queries/get-tenant-profile" when profiles.TryGetValue(tenantId, out var body) => new Services.Assistant.BestAnswer(200, body),
                _ when path == $"queries/get-project?projectId={project}" => new Services.Assistant.BestAnswer(200, $$"""{"id":"{{project}}","name":"Ledgerline","status":"active"}"""),
                _ when path == $"queries/list-productions?projectId={project}" => new Services.Assistant.BestAnswer(200, """{"productions":[]}"""),
                _ => new Services.Assistant.BestAnswer(404, """{"error":{"code":"NOT_FOUND"}}""")
            });
        public Task<Services.Assistant.BestAnswer> PostCommandAsync(string tenantId, JsonObject cloudEvent, Services.Assistant.AssistantCredential credential, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    // Sudio.Docs#131: the director reads the account on every turn; the limits the person has reached or is one away from come with it,
    // with when the next frees up, so it says so before they meet one. The rest of the usage stays on get-tenant-profile.
    [Test]
    public async Task The_page_context_names_the_daily_limits_reached_or_one_away_with_when_the_next_frees_up()
    {
        const string ben = "6f2a1c4e-2222-4bbb-9ccc-000000000002";
        var best = new ProfileBest(new()
        {
            [ben] = $$$"""
                {"tenantId":"{{{ben}}}","workspace":null,"usage":{"limits":[
                  {"name":"boardsPerDay","label":"Storyboards","used":20,"limit":20,"remaining":0,"nextFreeAt":"2026-10-21T10:05:00Z"},
                  {"name":"filmsPerDay","label":"Films","used":4,"limit":5,"remaining":1,"nextFreeAt":"2026-10-21T09:00:00Z"},
                  {"name":"sharesPerDay","label":"Video links made","used":1,"limit":20,"remaining":19,"nextFreeAt":"2026-10-21T08:00:00Z"}]}}
                """
        });
        var account = JsonNode.Parse(await Services.Assistant.PageContext.ReadAsync(new PageContextOver(best), ben, new Services.Assistant.AssistantCredential("session", null, ben),
            new Services.Assistant.AssistantPage { Path = $"/tenants/{ben}/projects" }, CancellationToken.None))!["account"]!;
        var near = account["limitsNearlyReached"]!.AsArray();
        Assert.That(near.Select(l => (l!["limit"]!.GetValue<string>(), l["used"]!.GetValue<int>(), l["of"]!.GetValue<int>(), l["nextFreeAt"]!.GetValue<string>())),
            Is.EqualTo(new[] { ("Storyboards", 20, 20, "2026-10-21T10:05:00Z"), ("Films", 4, 5, "2026-10-21T09:00:00Z") }), "a limit with room to spare is not said");
    }

    private sealed class ProfileBest(Dictionary<string, string> profiles) : Services.Assistant.IBestSurface
    {
        public Task<Services.Assistant.BestAnswer> GetAsync(string tenantId, string path, Services.Assistant.AssistantCredential credential, CancellationToken ct) =>
            Task.FromResult(path == "queries/get-tenant-profile" && profiles.TryGetValue(tenantId, out var body)
                ? new Services.Assistant.BestAnswer(200, body)
                : path == "queries/list-projects" ? new Services.Assistant.BestAnswer(200, """{"projects":[]}""") : new Services.Assistant.BestAnswer(404, """{"error":{"code":"NOT_FOUND"}}"""));
        public Task<Services.Assistant.BestAnswer> PostCommandAsync(string tenantId, JsonObject cloudEvent, Services.Assistant.AssistantCredential credential, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    [Test]
    public void The_director_acts_on_the_workspace_it_names_and_otherwise_on_the_page_s_account()
    {
        const string page = "6f2a1c4e-1111-4bbb-9ccc-000000000001", workspace = "7c1e2d3f-4a5b-4c6d-8e9f-0a1b2c3d4e5f";
        Assert.That(Services.Assistant.AssistantTools.Account(new JsonObject { ["route"] = workspace.ToUpperInvariant() }, page), Is.EqualTo(workspace));
        Assert.That(Services.Assistant.AssistantTools.Account(new JsonObject(), page), Is.EqualTo(page));
        Assert.That(Services.Assistant.AssistantTools.Account(new JsonObject { ["route"] = "../platform-001" }, page), Is.Null, "a route that is no id is refused, never read as the page");
        Assert.That(Services.Assistant.AssistantTools.Account(new JsonObject { ["route"] = workspace.Replace("-", "") }, page), Is.Null);
        Assert.That(Services.Assistant.AssistantTools.Account(new JsonObject { ["route"] = $"tenants/{workspace}" }, page), Is.EqualTo(workspace), "the route's path names the same account");
        Assert.That(Services.Assistant.AssistantTools.Account(new JsonObject { ["route"] = $"/api/best/tenants/{workspace}/commands" }, page), Is.EqualTo(workspace));
        Assert.That(Services.Assistant.AssistantTools.Account(new JsonObject { ["route"] = "tenants/../platform-001" }, page), Is.Null);
        Assert.That(Services.Assistant.AssistantTools.Account(new JsonObject { ["route"] = $"tenants/{workspace.Replace("-", "")}    /x" }, page), Is.Null, "the id without its dashes, padded to the length, is no route");
    }

    [Test]
    public async Task A_command_missing_from_the_cached_catalogue_is_read_again_so_a_new_owner_is_not_refused_for_ten_minutes()
    {
        var best = new GrowingBest();
        var assistant = new Services.Assistant.StudioAssistant(new NoModel(), new PageContextOver(best), new RealSchemaProvider(), new Contracts.Model.AppSettings(), Microsoft.Extensions.Logging.Abstractions.NullLogger<Services.Assistant.StudioAssistant>.Instance);
        var ben = new Services.Assistant.AssistantCredential("session-of-ben", null);

        Assert.That(await assistant.EntryAsync("workspace-1", ben, "invite-member", CancellationToken.None), Is.Not.Null);
        best.Owner = true;   // handed over meanwhile
        Assert.That(await assistant.EntryAsync("workspace-1", ben, "close-workspace", CancellationToken.None), Is.Not.Null);
    }

    private sealed class GrowingBest : Services.Assistant.IBestSurface
    {
        public bool Owner { get; set; }
        public Task<Services.Assistant.BestAnswer> GetAsync(string tenantId, string path, Services.Assistant.AssistantCredential credential, CancellationToken ct) =>
            Task.FromResult(new Services.Assistant.BestAnswer(200, Owner
                ? """{"commands":[{"schema":"invite-member","version":"1.0"},{"schema":"close-workspace","version":"1.0"}]}"""
                : """{"commands":[{"schema":"invite-member","version":"1.0"}]}"""));
        public Task<Services.Assistant.BestAnswer> PostCommandAsync(string tenantId, JsonObject cloudEvent, Services.Assistant.AssistantCredential credential, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    [Test]
    public async Task A_channel_is_the_account_owner_s_to_connect_the_person_s_own_or_a_workspace_they_own()
    {
        var reader = new FakeDataReader { Members = [
            new MemberDto { DocType = "Member", WorkspaceId = "ws1", MemberId = "ana", Role = WorkspaceRoles.Owner },
            new MemberDto { DocType = "Member", WorkspaceId = "ws1", MemberId = "ben", Role = WorkspaceRoles.Member }] };
        Assert.That((await WorkspaceAccess.OwnsAsync(reader, "ana", "ana")).Owns, Is.True);
        Assert.That((await WorkspaceAccess.OwnsAsync(reader, "ana", "ws1")).Owns, Is.True);
        Assert.That((await WorkspaceAccess.OwnsAsync(reader, "ben", "ws1")).Owns, Is.False);
        Assert.That((await WorkspaceAccess.OwnsAsync(reader, "ben", "ana")).Owns, Is.False);
    }

    private sealed class RouteBest : Services.Assistant.IBestSurface
    {
        public Task<Services.Assistant.BestAnswer> GetAsync(string tenantId, string path, Services.Assistant.AssistantCredential credential, CancellationToken ct) =>
            Task.FromResult(new Services.Assistant.BestAnswer(200, tenantId == "ana"
                ? """{"commands":[{"schema":"create-workspace","version":"1.0"}]}"""
                : """{"commands":[{"schema":"invite-member","version":"1.0"}]}"""));
        public Task<Services.Assistant.BestAnswer> PostCommandAsync(string tenantId, JsonObject cloudEvent, Services.Assistant.AssistantCredential credential, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private sealed class NoModel : Microsoft.Extensions.AI.IChatClient
    {
        public Task<Microsoft.Extensions.AI.ChatResponse> GetResponseAsync(IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages, Microsoft.Extensions.AI.ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<Microsoft.Extensions.AI.ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages, Microsoft.Extensions.AI.ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}

/// <summary>The invitations' emails at the Api (Synion.Docs#96): the cap at the edge, the work list of the process manager, the state a member sees.</summary>
[TestFixture]
public class InvitationEmailTests
{
    private const string Ana = "6f2a1c4e-1111-4bbb-9ccc-000000000001";
    private const string Workspace = "7c1e2d3f-4a5b-4c6d-8e9f-0a1b2c3d4e5f";

    private static FakeDataReader Reader()
    {
        var reader = new FakeDataReader { FakeUserProfile = new UserProfile { Id = Ana, LicenseName = "Beta", Email = "ana@example.com" } };
        reader.Profiles[Workspace] = new UserProfile { Id = Workspace, LicenseName = "Beta", Kind = "workspace", Name = "Acme", OwnerId = Ana };
        reader.Members = [new MemberDto { DocType = "Member", WorkspaceId = Workspace, MemberId = Ana, Email = "ana@example.com", Role = WorkspaceRoles.Owner }];
        return reader;
    }

    private static InvitationDto Invitation(string id, string email, DateTime at, DateTime? emailedAt = null, string? error = null, string status = "pending") =>
        new() { Id = id, DocType = "Invitation", WorkspaceId = Workspace, Email = email, InvitedBy = Ana, Status = status, CreatedAt = at, ExpiresAt = at.AddDays(14), EmailedAt = emailedAt, EmailError = error };

    [Test]
    public async Task One_person_invites_at_most_twenty_people_to_a_workspace_in_a_day()
    {
        var reader = Reader();
        var now = DateTime.UtcNow;
        for (var i = 0; i < WorkspaceEdge.MaxInvitesPerDay; i++)
            reader.Invitations.Add(Invitation($"a1b2c3d4-0000-4000-8000-0000000001{i:00}", $"p{i}@example.com", now.AddHours(-1), status: "declined"));
        var ce = new CloudEventRequest { Data = new JsonObject { ["TenantId"] = Workspace, ["Email"] = "one-more@example.com" } };
        Assert.That(await WorkspaceEdge.EnrichAsync("invite-member", ce, Workspace, Ana, reader, now), Does.Contain("today"));
        reader.Invitations.ForEach(i => i.CreatedAt = now.AddDays(-2));
        Assert.That(await WorkspaceEdge.EnrichAsync("invite-member", ce, Workspace, Ana, reader, now), Is.Null, "yesterday's count no more");
    }

    [Test]
    public async Task The_day_s_count_holds_however_many_newer_invitations_the_workspace_has()
    {
        var reader = Reader();
        var now = DateTime.UtcNow;
        for (var i = 0; i < WorkspaceEdge.MaxInvitesPerDay; i++)
            reader.Invitations.Add(Invitation($"a1b2c3d4-0000-4000-8000-0000000001{i:00}", $"p{i}@example.com", now.AddHours(-3), status: "accepted"));
        for (var i = 0; i < 200; i++)
            reader.Invitations.Add(new InvitationDto { Id = $"b1b2c3d4-0000-4000-8000-000000000{i:000}", DocType = "Invitation", WorkspaceId = Workspace,
                Email = $"q{i}@example.com", InvitedBy = "6f2a1c4e-3333-4bbb-9ccc-000000000003", Status = "declined", CreatedAt = now.AddHours(-1), ExpiresAt = now.AddDays(13) });
        var ce = new CloudEventRequest { Data = new JsonObject { ["TenantId"] = Workspace, ["Email"] = "one-more@example.com" } };
        Assert.That(await WorkspaceEdge.EnrichAsync("invite-member", ce, Workspace, Ana, reader, now), Does.Contain("today"),
            "two hundred newer invitations by someone else do not hide this person's twenty");
    }

    [Test]
    public async Task The_process_manager_reads_the_waiting_invitations_not_yet_emailed_and_a_member_reads_each_one_s_email()
    {
        var reader = Reader();
        var now = DateTime.UtcNow;
        reader.Invitations.Add(Invitation("a1b2c3d4-0000-4000-8000-000000000001", "new@example.com", now.AddMinutes(-5)));
        reader.Invitations.Add(Invitation("a1b2c3d4-0000-4000-8000-000000000002", "sent@example.com", now.AddMinutes(-4), emailedAt: now.AddMinutes(-3)));
        reader.Invitations.Add(Invitation("a1b2c3d4-0000-4000-8000-000000000003", "bad@invalid", now.AddMinutes(-3), error: "HTTP 400"));
        reader.Invitations.Add(Invitation("a1b2c3d4-0000-4000-8000-000000000004", "late@example.com", now.AddDays(-15)));

        var platform = new PlatformQueryEndpoint();
        WorkspaceQueries.RegisterPlatform(platform, reader, () => now);
        var unsent = await platform.ExecuteAsync("platform-001", "list-unsent-invitations", new Dictionary<string, string?>(), QueryLanes.Platform);
        Assert.That(JsonSerializer.Serialize(unsent.Data), Does.Contain("000000000001").And.Not.Contain("000000000002").And.Not.Contain("000000000003").And.Not.Contain("000000000004"));

        var tenant = new QueryEndpoint();
        WorkspaceQueries.RegisterWith(tenant, reader, () => now);
        var members = JsonSerializer.Serialize((await tenant.ExecuteAsync(Workspace, "list-workspace-members", new Dictionary<string, string?>())).Data);
        Assert.That(members, Does.Contain("\"emailed\":\"waiting\"").And.Contain("\"emailed\":\"sent\"").And.Contain("\"emailed\":\"refused\""));
    }
}
