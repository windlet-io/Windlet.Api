using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Text.Json.Nodes;
using Windlet.Contracts;
using Windlet.Services;
using Windlet.Services.Platform;

namespace Windlet.Tests;

/// <summary>
/// A workspace's roles and permissions (Windlet.Ui#172, Remundo's pattern) and what they open: anyone in it brings a machine of their own on with one command
/// and manages the nodes they brought on (Windlet.Ui#223); its owner, admins and their agents manage every node, and a member is told who may.
/// </summary>
[TestFixture]
public class WorkspaceRoleTests
{
    private const string OwnerEmail = "owner@example.test";
    private const string MemberEmail = "maria@example.test";

    private WindletServerFactory _factory = null!;
    private string _owner = null!, _member = null!, _workspace = null!;
    private HttpClient _ownerAgent = null!, _memberAgent = null!;

    [SetUp]
    public async Task SetUp()
    {
        _factory = new WindletServerFactory();
        (_owner, _ownerAgent) = await Person(OwnerEmail);
        (_member, _memberAgent) = await Person(MemberEmail);
        _workspace = (await Created(await Send(_ownerAgent, _owner, "create-workspace", "CreateWorkspace", new { TenantId = _owner, Name = "Acme" }))).GetProperty("id").GetString()!;
        await Created(await Send(_ownerAgent, _workspace, "invite-member", "InviteMember", new { TenantId = _workspace, Email = MemberEmail }));
        var invitation = (await Read(_ownerAgent, _workspace, "list-workspace-members")).GetProperty("invitations").EnumerateArray().Single().GetProperty("invitation_id").GetString()!;
        await Created(await Send(_memberAgent, _member, "accept-invitation", "AcceptInvitation", new { TenantId = _member, InvitationId = invitation }));
    }

    [TearDown]
    public void TearDown()
    {
        _ownerAgent.Dispose();
        _memberAgent.Dispose();
        _factory.Dispose();
    }

    private async Task<(string Id, HttpClient Agent)> Person(string email)
    {
        var id = Guid.NewGuid().ToString();
        var key = await Testbed.KeyFor(_factory, id);
        _factory.Accounting.SetEmail(id, email);
        return (id, _factory.WithKey(key));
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

    private static async Task<string[]> Catalogue(HttpClient client, string tenant) =>
        (await Testbed.Json(await client.GetAsync($"{Route(tenant)}/commands"))).GetProperty("commands").EnumerateArray().Select(c => c.GetProperty("schema").GetString()!).ToArray();

    private Task<HttpResponseMessage> SetRole(HttpClient by, string member, string role) =>
        Send(by, _workspace, "set-member-role", "SetMemberRole", new { TenantId = _workspace, MemberId = member, RoleId = role });

    private List<JsonObject> SentRoles() => _factory.Accounting.Sent.Where(r => r.DataSchema?.ToString()?.Contains("set-member-role") == true).Select(r => (JsonObject)r.Data!).ToList();

    private async Task MakeAdminAsync() => await Created(await SetRole(_ownerAgent, _member, "admin"));

    private static Task<HttpResponseMessage> Onboard(HttpClient by, string tenant, string name = "lab-a") =>
        Send(by, tenant, "onboard-node", "OnboardNode", new { TenantId = tenant, Name = name });

    private Task<HttpResponseMessage> Claim(string account, string node, string script, string key = "the-machines-own-key") =>
        _factory.CreateClient().PostAsJsonAsync(NodeOnboarding.ClaimPath, new { account, node, token = Regex.Match(script, "WINDLET_NODE_MEMBER_ONBOARDING_TOKEN=(\\S+)").Groups[1].Value, key_hash = Keys.Sha256Hex(key) });

    private static async Task<string> ScriptOf(HttpResponseMessage sent) => (await Created(sent)).GetProperty("answer").GetProperty("startup_script").GetString()!;

    // ── who may ──

    private Task<HttpResponseMessage> Lifecycle(HttpClient by, string command, string type, string node = "lab-a") =>
        Send(by, _workspace, command, type, new { TenantId = _workspace, Node = node });

    [Test]
    public async Task A_member_is_offered_the_node_commands_and_not_set_member_role()
    {
        var offered = await Catalogue(_memberAgent, _workspace);

        Assert.That(offered, Does.Contain("onboard-node").And.Contain("open-node").And.Contain("close-node").And.Contain("retire-node"));
        Assert.That(offered, Does.Not.Contain("set-member-role"));
    }

    [Test]
    public async Task A_member_brings_a_machine_of_their_own_on_and_takes_it_off_and_the_node_says_who_brought_it_on()
    {
        var claimed = await Claim(_workspace, "lab-a", await ScriptOf(await Onboard(_memberAgent, _workspace)));
        Assert.That(claimed.StatusCode, Is.EqualTo(HttpStatusCode.OK), await claimed.Content.ReadAsStringAsync());

        var node = (await Read(_ownerAgent, _workspace, "get-nodes")).GetProperty("nodes").EnumerateArray().Single();
        Assert.That((node.GetProperty("status").GetString(), node.GetProperty("brought_on_by").GetString()), Is.EqualTo(("open", _member)));
        await Created(await Lifecycle(_memberAgent, "close-node", "CloseNode"));
        await Created(await Lifecycle(_memberAgent, "open-node", "OpenNode"));
        await Created(await Lifecycle(_memberAgent, "close-node", "CloseNode"));
        await Created(await Lifecycle(_memberAgent, "retire-node", "RetireNode"));
        Assert.That((await Read(_memberAgent, _workspace, "get-node?node=lab-a")).GetProperty("node").GetProperty("status").GetString(), Is.EqualTo("retired"));
    }

    [Test]
    public async Task A_member_is_refused_a_node_someone_else_brought_on_and_told_who_may()
    {
        await Claim(_workspace, "lab-a", await ScriptOf(await Onboard(_ownerAgent, _workspace)));

        foreach (var (command, type) in new[] { ("close-node", "CloseNode"), ("retire-node", "RetireNode"), ("open-node", "OpenNode") })
        {
            var said = await Refused(await Lifecycle(_memberAgent, command, type), HttpStatusCode.Forbidden);
            Assert.That(said, Does.StartWith("Node: node lab-a").And.Contain("someone else").And.Contain("owner or admin").And.Contain("list-workspace-members"), command);
            Assert.That(_factory.Market.SentOf(command), Is.Empty, $"{command}: nothing refused reaches the market");
        }
        Assert.That((await Read(_ownerAgent, _workspace, "get-node?node=lab-a")).GetProperty("node").GetProperty("status").GetString(), Is.EqualTo("open"));
    }

    [Test]
    public async Task A_member_cannot_take_the_startup_script_of_a_machine_someone_else_is_bringing_on()
    {
        var owners = await ScriptOf(await Onboard(_ownerAgent, _workspace, "lab-b"));

        Assert.That(await Refused(await Onboard(_memberAgent, _workspace, "lab-b"), HttpStatusCode.Forbidden), Does.StartWith("Name: node lab-b").And.Contain("another Name"));

        Assert.That((await Claim(_workspace, "lab-b", owners)).StatusCode, Is.EqualTo(HttpStatusCode.OK), "the owner's script still works");
        var mine = await ScriptOf(await Onboard(_memberAgent, _workspace, "lab-c"));
        Assert.That(await ScriptOf(await Onboard(_memberAgent, _workspace, "lab-c")), Is.Not.EqualTo(mine), "their own, still onboarding, takes a new script");
    }

    [Test]
    public async Task An_admins_agent_brings_a_machine_on_with_one_command_and_the_node_is_the_workspaces_and_takes_orders()
    {
        await MakeAdminAsync();
        Assert.That(await Catalogue(_memberAgent, _workspace), Does.Contain("onboard-node").And.Contain("retire-node"));

        var sent = await Onboard(_memberAgent, _workspace);
        var answer = (await Created(sent)).GetProperty("answer");
        var script = answer.GetProperty("startup_script").GetString()!;

        Assert.That(script, Does.Contain($"WINDLET_NODE_MEMBER_ACCOUNT={_workspace}").And.Contain("WINDLET_NODE_MEMBER_NODE=lab-a"));
        Assert.That(answer.GetProperty("note").GetString(), Does.Contain("get-node").And.Not.Contain("open-node"), "on an account there is nothing more to send");
        Assert.That((await Read(_ownerAgent, _workspace, "get-node?node=lab-a")).GetProperty("node").GetProperty("status").GetString(), Is.EqualTo("onboarding"));

        var claimed = await Claim(_workspace, "lab-a", script);

        Assert.That(claimed.StatusCode, Is.EqualTo(HttpStatusCode.OK), await claimed.Content.ReadAsStringAsync());
        var joined = await Testbed.Json(claimed);
        Assert.That((joined.GetProperty("account").GetString(), joined.GetProperty("endpoint").GetString()), Is.EqualTo((_workspace, $"http://localhost{Route(_workspace)}")));
        var node = (await Read(_memberAgent, _workspace, "get-nodes")).GetProperty("nodes").EnumerateArray().Single();
        Assert.That((node.GetProperty("name").GetString(), node.GetProperty("status").GetString()), Is.EqualTo(("lab-a", "open")));
    }

    [Test]
    public async Task A_person_sends_it_on_their_own_account_and_a_workspaces_owner_on_the_workspace()
    {
        Assert.That(await ScriptOf(await Onboard(_memberAgent, _member)), Does.Contain($"WINDLET_NODE_MEMBER_ACCOUNT={_member}"));
        Assert.That(await ScriptOf(await Onboard(_ownerAgent, _workspace)), Does.Contain($"WINDLET_NODE_MEMBER_ACCOUNT={_workspace}"));
    }

    [Test]
    public async Task A_role_taken_back_holds_from_the_next_request()
    {
        await Claim(_workspace, "lab-a", await ScriptOf(await Onboard(_ownerAgent, _workspace)));
        await MakeAdminAsync();
        await Created(await Lifecycle(_memberAgent, "close-node", "CloseNode"));

        await Created(await SetRole(_ownerAgent, _member, "member"));

        await Refused(await Lifecycle(_memberAgent, "open-node", "OpenNode"), HttpStatusCode.Forbidden);
    }

    [Test]
    public async Task An_admin_manages_a_node_someone_else_brought_on()
    {
        await Claim(_workspace, "lab-a", await ScriptOf(await Onboard(_ownerAgent, _workspace)));
        await MakeAdminAsync();

        await Created(await Lifecycle(_memberAgent, "close-node", "CloseNode"));
        await Created(await Lifecycle(_memberAgent, "retire-node", "RetireNode"));
    }

    [Test]
    public async Task An_admin_works_as_a_member_does_and_holds_nothing_of_the_owners()
    {
        await MakeAdminAsync();

        await Created(await Send(_memberAgent, _workspace, "invite-member", "InviteMember", new { TenantId = _workspace, Email = "luca@example.test" }));
        var offered = await Catalogue(_memberAgent, _workspace);

        Assert.That(offered, Does.Contain("run-job").And.Contain("leave-workspace"));
        foreach (var command in new[] { "remove-member", "hand-over-workspace", "close-workspace", "set-setting", "set-member-role", "register-node" })
            Assert.That(offered, Does.Not.Contain(command));
        Assert.That(await Refused(await SetRole(_memberAgent, _owner, "member"), HttpStatusCode.Forbidden), Does.Contain("owner"));
    }

    [Test]
    public async Task A_members_recipe_leads_them_to_who_may()
    {
        var recipe = await _memberAgent.GetStringAsync($"{Route(_workspace)}/workflows/io.windlet.workflows.work-in-a-workspace");

        Assert.That(recipe, Does.Contain("list-workspace-roles").And.Contain("onboard-node"));
    }

    // ── set-member-role ──

    [Test]
    public async Task The_roles_a_caller_may_not_set_are_refused_in_words()
    {
        var sent = SentRoles().Count;
        Assert.That(await Refused(await SetRole(_memberAgent, _member, "admin"), HttpStatusCode.Forbidden), Does.Contain("owner"), "a member sets none");
        Assert.That(await Refused(await SetRole(_ownerAgent, _owner, "member"), HttpStatusCode.BadRequest), Does.Contain("own role"));
        Assert.That(await Refused(await SetRole(_ownerAgent, _member, "owner"), HttpStatusCode.BadRequest), Does.Contain("hand-over-workspace"));
        Assert.That(await Refused(await SetRole(_ownerAgent, Guid.NewGuid().ToString(), "admin"), HttpStatusCode.BadRequest), Does.Contain("not in this workspace"));
        Assert.That(await Refused(await SetRole(_ownerAgent, _member, "member"), HttpStatusCode.BadRequest), Does.Contain("already"));
        Assert.That(await Refused(await SetRole(_ownerAgent, _member, "root"), HttpStatusCode.BadRequest), Does.Contain("list-workspace-roles"));
        Assert.That(SentRoles(), Has.Count.EqualTo(sent));
    }

    [Test]
    public async Task Who_set_it_and_where_are_the_platforms_to_write()
    {
        await Created(await Send(_ownerAgent, _workspace, "set-member-role", "SetMemberRole", new { TenantId = _workspace, MemberId = _member, RoleId = "admin", SetBy = _member, CorrelationId = Guid.NewGuid().ToString() }));

        var sent = SentRoles().Single();
        Assert.That((sent["SetBy"]!.GetValue<string>(), sent["CorrelationId"]!.GetValue<string>()), Is.EqualTo((_owner, _workspace)));
    }

    [Test]
    public async Task It_is_sent_on_a_workspace_and_not_on_a_persons_own_account()
    {
        Assert.That(await Catalogue(_ownerAgent, _owner), Does.Not.Contain("set-member-role"));
        await Refused(await Send(_ownerAgent, _owner, "set-member-role", "SetMemberRole", new { TenantId = _owner, MemberId = _member, RoleId = "admin" }), HttpStatusCode.Forbidden);
    }

    [Test]
    public async Task The_new_owner_set_by_a_handover_stops_being_an_admin_and_the_list_shows_each_role()
    {
        await MakeAdminAsync();
        var members = (await Read(_ownerAgent, _workspace, "list-workspace-members")).GetProperty("members").EnumerateArray().Select(m => m.GetProperty("role").GetString()).ToArray();

        Assert.That(members, Is.EqualTo(new[] { "owner", "admin" }));
        await Created(await Send(_ownerAgent, _workspace, "hand-over-workspace", "HandOverWorkspace", new { TenantId = _workspace, NewOwnerId = _member }));
        Assert.That(await Catalogue(_memberAgent, _workspace), Does.Contain("set-member-role"));
        Assert.That(await Catalogue(_ownerAgent, _workspace), Does.Not.Contain("set-member-role"), "the former owner is a member from the hand-over");
    }

    // ── what the roles open, generated ──

    [Test]
    public async Task List_workspace_roles_is_generated_from_what_the_gates_enforce()
    {
        var roles = (await Read(_memberAgent, _workspace, "list-workspace-roles")).GetProperty("roles").EnumerateArray().ToDictionary(r => r.GetProperty("id").GetString()!);
        string[] Commands(string id) => roles[id].GetProperty("commands").EnumerateArray().Select(c => c.GetString()!).ToArray();
        string[] MaySet(string id) => roles[id].GetProperty("may_set").EnumerateArray().Select(c => c.GetString()!).ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(roles.Keys, Is.EquivalentTo(new[] { "owner", "admin", "member" }));
            Assert.That(Commands("admin"), Is.EquivalentTo(new[] { "close-node", "onboard-node", "open-node", "retire-node" }));
            Assert.That(Commands("owner"), Is.EquivalentTo(new[] { "close-node", "onboard-node", "open-node", "retire-node", "set-member-role" }));
            Assert.That(Commands("member"), Is.EquivalentTo(new[] { "close-node", "onboard-node", "open-node", "retire-node" }));
            Assert.That(roles["member"].GetProperty("permissions").EnumerateArray().Select(p => p.GetProperty("key").GetString()), Is.EqualTo(new[] { "NodesBringOn" }));
            Assert.That(roles["admin"].GetProperty("permissions").EnumerateArray().Select(p => p.GetProperty("key").GetString()), Is.EquivalentTo(new[] { "NodesBringOn", "NodesManage" }));
            Assert.That(MaySet("owner"), Is.EquivalentTo(new[] { "admin", "member" }));
            Assert.That(MaySet("admin"), Is.Empty);
        });
    }

    [Test]
    public void Every_key_a_schema_names_is_in_the_catalogue_and_every_other_key_is_one_the_node_edge_reads()
    {
        var named = Directory.GetFiles(Testbed.SchemasDir(), "schema.json", SearchOption.AllDirectories)
            .Select(f => JsonDocument.Parse(File.ReadAllText(f)).RootElement)
            .Where(s => s.TryGetProperty("x-permission", out _)).Select(s => s.GetProperty("x-permission").GetString()!).Distinct().ToList();

        Assert.That(named.Append(WorkspacePermissions.NodesManage), Is.EquivalentTo(WorkspacePermissions.All.Select(p => p.Key)));
        Assert.That(WorkspaceGate.ManagesOnlyOwnNodes("member"), Is.True);
        Assert.That(new[] { "admin", "owner", "own", null }.Select(WorkspaceGate.ManagesOnlyOwnNodes), Has.All.False);
    }

    [Test]
    public void A_key_no_catalogue_holds_opens_nothing_and_an_unknown_role_holds_nothing()
    {
        Assert.That(WorkspaceGate.Refusal("x", null, "owner", "p", "NoSuchKey"), Is.Not.Null);
        Assert.That(WorkspaceGate.Refusal("x", null, "root", "p", WorkspacePermissions.NodesManage), Is.Not.Null);
        Assert.That(WorkspaceSystemRoles.PermissionsOf("root"), Is.Empty);
    }

    // ── the node's life on an account ──

    [Test]
    public async Task A_token_claims_only_on_its_own_account()
    {
        await MakeAdminAsync();
        var script = await ScriptOf(await Onboard(_memberAgent, _workspace));

        Assert.That((await Claim(_owner, "lab-a", script)).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That((await Claim("", "lab-a", script)).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That((await Claim(_workspace, "lab-a", script.Replace("WINDLET_NODE_MEMBER_ONBOARDING_TOKEN=", "WINDLET_NODE_MEMBER_ONBOARDING_TOKEN=x"))).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    [Test]
    public async Task An_admin_closes_a_node_and_retires_it_and_a_refusal_names_what_they_can_read()
    {
        await MakeAdminAsync();
        await Claim(_workspace, "lab-a", await ScriptOf(await Onboard(_memberAgent, _workspace)));

        var onMarket = await Refused(await Send(_memberAgent, _workspace, "retire-node", "RetireNode", new { TenantId = _workspace, Node = "lab-a" }), HttpStatusCode.BadRequest);
        Assert.That(onMarket, Does.Contain("close-node"));
        await Created(await Send(_memberAgent, _workspace, "close-node", "CloseNode", new { TenantId = _workspace, Node = "lab-a" }));
        await Created(await Send(_memberAgent, _workspace, "retire-node", "RetireNode", new { TenantId = _workspace, Node = "lab-a" }));

        Assert.That((await Read(_memberAgent, _workspace, "get-node?node=lab-a")).GetProperty("node").GetProperty("status").GetString(), Is.EqualTo("retired"));
        Assert.That(await Refused(await Send(_memberAgent, _workspace, "close-node", "CloseNode", new { TenantId = _workspace, Node = "nobody" }), HttpStatusCode.BadRequest), Does.Contain("get-nodes"));
    }

    [Test]
    public async Task A_closed_account_brings_no_machine_on_though_its_session_still_opens()
    {
        using var session = _factory.WithSession(_owner);
        _factory.Accounting.Close(_owner);

        Assert.That(await Refused(await Send(session, _owner, "onboard-node", "OnboardNode", new { TenantId = _owner, Name = "lab-a" }), HttpStatusCode.BadRequest), Does.Contain("closed"));
        Assert.That(_factory.Market.SentOf("onboard-node"), Is.Empty);
    }

    [Test]
    public async Task A_closed_account_still_takes_its_machine_off_the_market_and_cannot_put_it_back()
    {
        using var session = _factory.WithSession(_owner);
        await Claim(_owner, "lab-a", await ScriptOf(await Onboard(_ownerAgent, _owner)));
        _factory.Accounting.Close(_owner);

        await Created(await Send(session, _owner, "close-node", "CloseNode", new { TenantId = _owner, Node = "lab-a" }));

        Assert.That(await Refused(await Send(session, _owner, "open-node", "OpenNode", new { TenantId = _owner, Node = "lab-a" }), HttpStatusCode.BadRequest), Does.Contain("close-node and retire-node"));
        await Created(await Send(session, _owner, "retire-node", "RetireNode", new { TenantId = _owner, Node = "lab-a" }));
    }

    [Test]
    public async Task A_nodes_route_is_its_own_account_and_another_accounts_id_is_refused()
    {
        await MakeAdminAsync();

        var refused = await Send(_memberAgent, _workspace, "onboard-node", "OnboardNode", new { TenantId = _owner, Name = "lab-a" });

        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
    }

    [Test]
    public async Task Registering_a_name_that_was_onboarded_is_refused_in_words()
    {
        using var ownerSession = _factory.WithSession(_owner);
        var script = await ScriptOf(await Onboard(_ownerAgent, _workspace));
        Assert.That(await Refused(await Send(ownerSession, _workspace, "register-node", "RegisterNode", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = _workspace, Name = "lab-a" }), HttpStatusCode.BadRequest), Does.Contain("onboarding"));

        await Claim(_workspace, "lab-a", script);

        Assert.That(await Refused(await Send(ownerSession, _workspace, "register-node", "RegisterNode", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = _workspace, Name = "lab-a" }), HttpStatusCode.BadRequest), Does.Contain("was onboarded"));
    }

    [Test]
    public async Task A_name_registered_on_the_account_is_not_onboarded()
    {
        using var ownerSession = _factory.WithSession(_owner);
        await Created(await Send(ownerSession, _workspace, "register-node", "RegisterNode", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = _workspace, Name = "lab-a" }));

        Assert.That(await Refused(await Onboard(_ownerAgent, _workspace), HttpStatusCode.BadRequest), Does.Contain("already"));
    }

    [Test]
    public void The_recipe_leads_there_and_the_schema_says_who()
    {
        var schema = JsonDocument.Parse(File.ReadAllText(Path.Combine(Testbed.SchemasDir(), "onboard-node", "1.0", "schema.json"))).RootElement;

        Assert.That(schema.GetProperty("description").GetString(), Does.Contain("by anyone in it (owner, admin or member) or their agent's key"));
        Assert.That(schema.GetProperty("x-scope").GetString(), Is.EqualTo("tenant-or-admin"));
    }
}
