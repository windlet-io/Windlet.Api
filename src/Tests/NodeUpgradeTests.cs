using System.Net;
using System.Text.Json;

namespace Windlet.Tests;

/// <summary>
/// What a node's readings are answered with and what its draining does (spec#134): the build the platform wants every node on and
/// whether the node's account lets it upgrade itself; a node draining to upgrade is read as draining on its owner's, the fleet's and
/// the board's views, and its devices are not free on get-menu, until its readings say it takes orders again.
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

    private async Task<JsonElement> Report(bool? draining = null)
    {
        var sent = await _peer.PostAsync($"/api/best/tenants/{_host}/commands",
            Testbed.Envelope("report-readings", "ReportReadings", new { TenantId = _host, Node = _node, Devices = new[] { Device }, Draining = draining }));
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), await sent.Content.ReadAsStringAsync());
        return (await Testbed.Json(sent)).GetProperty("answer");
    }

    private async Task<bool> SmallAvailableNow()
    {
        using var anyone = _factory.CreateClient();
        var menu = await Testbed.Json(await anyone.GetAsync("/api/best/public/queries/get-menu"));
        return menu.GetProperty("sizes").EnumerateArray().Single(s => s.GetProperty("name").GetString() == "small").GetProperty("available_now").GetBoolean();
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
        Assert.That(await SmallAvailableNow(), Is.True);

        await Report(draining: true);
        Assert.That(await Draining(), Is.EqualTo((true, true, true)));
        Assert.That(await SmallAvailableNow(), Is.False, "no order is started on a node about to restart");

        await Report(draining: false);
        Assert.That(await Draining(), Is.EqualTo((false, false, false)));
        Assert.That(await SmallAvailableNow(), Is.True);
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
