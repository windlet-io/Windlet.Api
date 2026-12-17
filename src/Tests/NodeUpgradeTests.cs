using System.Net;
using System.Text.Json;

namespace Windlet.Tests;

/// <summary>
/// What a node's readings are answered with and what its draining does (Windlet.Ui#34): the build the platform wants every node on and
/// whether the node's account lets it upgrade itself; a node draining to upgrade is read as draining on its owner's, the fleet's and
/// the board's views, and its devices are not free on get-menu, until its readings say it takes orders again; a node whose build
/// speaks a contract below the two the platform serves is held the same way, told why in the answer and on those views.
/// </summary>
[TestFixture]
public class NodeUpgradeTests
{
    private const string Wanted = "9a2921af55229be51762db476cc1422b2b3bffb5";
    private WindletServerFactory _factory = null!;
    private string _host = null!;
    private string _node = null!;
    private HttpClient _peer = null!;

    private static readonly object Device = new
    {
        id = "gpu-0", name = "a test device", memory = new { total_bytes = 32L * 1024 * 1024 * 1024, free_bytes = 32L * 1024 * 1024 * 1024 },
        compute = new[] { new { api = "cuda", version = "13.0" } }, availability = new { state = "free" }
    };

    [SetUp]
    public async Task SetUp()
    {
        _factory = new WindletServerFactory();
        _host = Guid.NewGuid().ToString();
        var (key, node, _) = await Testbed.NodeKeyFor(_factory, _host, "lab-u");
        _node = node;
        _peer = _factory.WithKey(key);
    }

    [TearDown]
    public void TearDown()
    {
        _peer.Dispose();
        _factory.Dispose();
    }

    private async Task<JsonElement> Report(bool? draining = null, int? contract = 2, string? build = null, string? failedBuild = null)
    {
        var sent = await _peer.PostAsync($"/api/best/tenants/{_host}/commands",
            Testbed.Envelope("report-readings", "ReportReadings", new
            {
                TenantId = _host, Node = _node, Build = build, Contract = contract, FailedBuild = failedBuild, Devices = new[] { Device },
                HostMemoryBytes = 64L * 1024 * 1024 * 1024, Draining = draining
            }));
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), await sent.Content.ReadAsStringAsync());
        return (await Testbed.Json(sent)).GetProperty("answer");
    }

    private async Task<bool> CardFree()
    {
        using var owner = _factory.WithSession(_host);
        var menu = await Testbed.Json(await owner.GetAsync($"/api/best/tenants/{_host}/queries/get-menu"));
        return menu.GetProperty("own_models").EnumerateArray().Any(m => m.GetProperty("devices_free").GetInt32() > 0);
    }

    private async Task<(bool Owner, bool Fleet, bool Board)> Draining()
    {
        using var owner = _factory.WithSession(_host);
        var mine = await Testbed.Json(await owner.GetAsync($"/api/best/tenants/{_host}/queries/get-node?node={_node}"));
        using var admin = _factory.WithAdminSession(Guid.NewGuid().ToString());
        var fleet = await Testbed.Json(await admin.GetAsync($"/api/best/tenants/platform-001/queries/get-fleet-node?node={_node}&account={_host}"));
        var board = await Testbed.Json(await _factory.AsPlatform().GetAsync("/api/best/tenants/platform-001/queries/get-market-board"));
        return (mine.GetProperty("node").GetProperty("draining").GetBoolean(), fleet.GetProperty("node").GetProperty("draining").GetBoolean(),
            board.GetProperty("nodes").EnumerateArray().Single(n => n.GetProperty("name").GetString() == _node).GetProperty("draining").GetBoolean());
    }

    [Test]
    public async Task Readings_are_answered_with_the_wanted_build_and_the_accounts_choice_manual_until_it_opts_in()
    {
        var none = await Report();
        Assert.That((none.GetProperty("wanted_build").ValueKind, none.GetProperty("upgrades").GetString()), Is.EqualTo((JsonValueKind.Null, "manual")),
            "no release told: no build wanted, and a node upgrades by its owner's hand");

        _factory.Releases.Wanted = Wanted;
        using var owner = _factory.WithSession(_host);
        var set = await owner.PostAsync($"/api/best/tenants/{_host}/commands",
            Testbed.Envelope("set-setting", "SetSetting", new { TenantId = _host, Name = "node.upgrades", Value = "automatic" }));
        Assert.That(set.StatusCode, Is.EqualTo(HttpStatusCode.Created), await set.Content.ReadAsStringAsync());

        var opted = await Report();
        Assert.That((opted.GetProperty("wanted_build").GetString(), opted.GetProperty("upgrades").GetString()), Is.EqualTo((Wanted, "automatic")));
    }

    [Test]
    public async Task An_account_whose_settings_cannot_be_read_is_answered_manual()
    {
        using var owner = _factory.WithSession(_host);
        await owner.PostAsync($"/api/best/tenants/{_host}/commands",
            Testbed.Envelope("set-setting", "SetSetting", new { TenantId = _host, Name = "node.upgrades", Value = "automatic" }));
        _factory.Accounting.SettingsReadable = false;
        Assert.That((await Report()).GetProperty("upgrades").GetString(), Is.EqualTo("manual"), "never upgraded on a setting the platform could not read");
    }

    [Test]
    public async Task The_accounts_choice_is_read_once_for_many_readings_and_again_once_it_is_set()
    {
        var before = _factory.Accounting.SettingsReads;
        for (var i = 0; i < 5; i++) Assert.That((await Report()).GetProperty("upgrades").GetString(), Is.EqualTo("manual"));
        Assert.That(_factory.Accounting.SettingsReads - before, Is.EqualTo(1), "never read at the readings' pace");

        using var owner = _factory.WithSession(_host);
        await owner.PostAsync($"/api/best/tenants/{_host}/commands",
            Testbed.Envelope("set-setting", "SetSetting", new { TenantId = _host, Name = "node.upgrades", Value = "automatic" }));
        Assert.That((await Report()).GetProperty("upgrades").GetString(), Is.EqualTo("automatic"), "told at the node's next readings");
    }

    [Test]
    public async Task A_draining_node_is_read_as_draining_everywhere_and_has_nothing_free_until_it_takes_orders_again()
    {
        await Report();
        _factory.Market.Up(_host, _node);
        Assert.That(await Draining(), Is.EqualTo((false, false, false)));
        Assert.That(await CardFree(), Is.True);

        await Report(draining: true);
        Assert.That(await Draining(), Is.EqualTo((true, true, true)));
        Assert.That(await CardFree(), Is.False, "no order is started on a node about to restart");

        await Report(draining: false);
        Assert.That(await Draining(), Is.EqualTo((false, false, false)));
        Assert.That(await CardFree(), Is.True);
    }

    private async Task<(JsonElement Owner, JsonElement Fleet, bool Board)> Held()
    {
        using var owner = _factory.WithSession(_host);
        var mine = await Testbed.Json(await owner.GetAsync($"/api/best/tenants/{_host}/queries/get-node?node={_node}"));
        using var admin = _factory.WithAdminSession(Guid.NewGuid().ToString());
        var fleet = await Testbed.Json(await admin.GetAsync($"/api/best/tenants/platform-001/queries/get-fleet-node?node={_node}&account={_host}"));
        var board = await Testbed.Json(await _factory.AsPlatform().GetAsync("/api/best/tenants/platform-001/queries/get-market-board"));
        return (mine.GetProperty("node"), fleet.GetProperty("node"),
            board.GetProperty("nodes").EnumerateArray().Single(n => n.GetProperty("name").GetString() == _node).GetProperty("held").GetBoolean());
    }

    [Test]
    public async Task A_node_that_names_neither_its_contract_nor_its_build_is_held_saying_why_until_it_upgrades()
    {
        var answer = await Report(contract: null);
        _factory.Market.Up(_host, _node);
        Assert.That(answer.GetProperty("held").GetString(), Does.Contain("contract 0").And.Contain("curl -fsSL").And.Contain("| sudo sh"),
            "the node's log says why and what its owner runs");
        var (owner, fleet, board) = await Held();
        Assert.That((owner.GetProperty("contract").GetInt32(), fleet.GetProperty("contract").GetInt32(), board), Is.EqualTo((0, 0, true)));
        Assert.That(owner.GetProperty("held").GetString(), Is.EqualTo(answer.GetProperty("held").GetString()));
        Assert.That(fleet.GetProperty("held").GetString(), Is.EqualTo(answer.GetProperty("held").GetString()));
        Assert.That(await CardFree(), Is.False, "up and counted, never placed on");

        Assert.That((await Report()).GetProperty("held").ValueKind, Is.EqualTo(JsonValueKind.Null), "upgraded: served at its next readings");
        (owner, _, board) = await Held();
        Assert.That((owner.GetProperty("contract").GetInt32(), owner.GetProperty("held").ValueKind, board), Is.EqualTo((2, JsonValueKind.Null, false)));
        Assert.That(await CardFree(), Is.True);
    }

    [Test]
    public async Task A_node_that_names_its_build_and_no_contract_speaks_1_and_is_held_now_that_2_and_3_are_served()
    {
        var answer = await Report(contract: null, build: Wanted);
        _factory.Market.Up(_host, _node);
        Assert.That(answer.GetProperty("held").GetString(), Does.Contain("contract 1").And.Contain("serves 2 and 3").And.Contain("Move a machine from Windlet.Node").And.Contain(Windlet.Services.Platform.NodeOnboarding.Installer).And.Not.Contain("onboard-node sent again"), "a held Windlet.Node is moved to windlet-node member, never sent its old installer");
        var (owner, _, board) = await Held();
        Assert.That((owner.GetProperty("contract").GetInt32(), board), Is.EqualTo((1, true)));
        Assert.That(await CardFree(), Is.False);
    }

    [Test]
    public async Task Windlet_node_on_contract_2_and_a_windlet_node_member_on_3_are_both_served()
    {
        foreach (var contract in new[] { 2, Windlet.Services.Platform.NodeContract.Member })
        {
            Assert.That((await Report(contract: contract)).GetProperty("held").ValueKind, Is.EqualTo(JsonValueKind.Null), $"contract {contract}");
            _factory.Market.Up(_host, _node);
            var (owner, _, board) = await Held();
            Assert.That((owner.GetProperty("contract").GetInt32(), board), Is.EqualTo((contract, false)));
            Assert.That(await CardFree(), Is.True);
        }
    }

    [Test]
    public async Task A_node_before_its_first_readings_names_no_contract_and_is_not_held()
    {
        using var owner = _factory.WithSession(_host);
        var node = (await Testbed.Json(await owner.GetAsync($"/api/best/tenants/{_host}/queries/get-node?node={_node}"))).GetProperty("node");
        Assert.That((node.GetProperty("contract").ValueKind, node.GetProperty("held").ValueKind), Is.EqualTo((JsonValueKind.Null, JsonValueKind.Null)));
    }

    [Test]
    public async Task The_build_a_nodes_installer_put_back_is_read_by_its_owner_and_the_administrators()
    {
        await Report(failedBuild: Wanted);
        var (owner, fleet, _) = await Held();
        Assert.That((owner.GetProperty("failed_build").GetString(), fleet.GetProperty("failed_build").GetString()), Is.EqualTo((Wanted, Wanted)));

        await Report();
        (owner, _, _) = await Held();
        Assert.That(owner.GetProperty("failed_build").ValueKind, Is.EqualTo(JsonValueKind.Null), "as its latest readings said");
    }

    [Test]
    public async Task A_contract_or_a_failed_build_out_of_shape_is_refused_naming_it()
    {
        foreach (var (field, value) in new (string, object)[] { ("Contract", 0), ("Contract", "2"), ("FailedBuild", "main"), ("FailedBuild", Wanted.ToUpperInvariant()) })
        {
            var sent = await _peer.PostAsync($"/api/best/tenants/{_host}/commands",
                Testbed.Envelope("report-readings", "ReportReadings", new Dictionary<string, object?> { ["TenantId"] = _host, ["Node"] = _node, ["Devices"] = new[] { Device }, [field] = value }));
            Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), $"{field} = {value}");
            Assert.That(await sent.Content.ReadAsStringAsync(), Does.Contain(field));
        }
    }

    [Test]
    public async Task Draining_takes_true_false_or_nothing()
    {
        var sent = await _peer.PostAsync($"/api/best/tenants/{_host}/commands",
            Testbed.Envelope("report-readings", "ReportReadings", new { TenantId = _host, Node = _node, Devices = new[] { Device }, Draining = "yes" }));
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await sent.Content.ReadAsStringAsync(), Does.Contain("Draining"));
    }
}
