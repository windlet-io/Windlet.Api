using System.Net;
using System.Text.Json;

namespace Windlet.Tests;

/// <summary>
/// An order that asks for a network (Windlet.Ui#104): run-job takes Network, requires a named disk and writes the sites the platform's setting
/// holds onto the order; a node says it offers one in its readings, and the fleet, the board and the menu read it back. An order
/// that says nothing, or none, is the order it always was.
/// </summary>
[TestFixture]
public class JobNetworkTests
{
    private const string Lane = "/api/best/tenants/platform-001";
    private WindletServerFactory _factory = null!;
    private string _renter = null!;
    private HttpClient _agent = null!;
    private string _operator = null!;

    private static readonly object A100 = new
    {
        id = "GPU-a100", vendor = "nvidia", name = "NVIDIA A100 80GB PCIe",
        memory = new { total_bytes = 80L * 1024 * 1024 * 1024, free_bytes = 80L * 1024 * 1024 * 1024 },
        compute = new[] { new { api = "cuda", version = "13.0" } }, availability = new { state = "free" }
    };

    [SetUp]
    public async Task SetUp()
    {
        _factory = new WindletServerFactory();
        _renter = Guid.NewGuid().ToString();
        _operator = Guid.NewGuid().ToString();
        _agent = _factory.WithKey(await Testbed.KeyFor(_factory, _renter));
    }

    [TearDown]
    public void TearDown()
    {
        _agent.Dispose();
        _factory.Dispose();
    }

    private Task<HttpResponseMessage> RunJob(string order, object extra)
    {
        var body = new Dictionary<string, object?> { ["CorrelationId"] = order, ["TenantId"] = _renter, ["Model"] = Testbed.OwnModel, ["Image"] = "ghcr.io/ggml-org/llama.cpp:light", ["DeadlineSeconds"] = 600 };
        foreach (var property in extra.GetType().GetProperties()) body[property.Name] = property.GetValue(extra);
        return _agent.PostAsync($"/api/best/tenants/{_renter}/commands", Testbed.Envelope("run-job", "RunJob", body));
    }

    private async Task Node(string name, bool? offers)
    {
        var (key, node, _) = await Testbed.NodeKeyFor(_factory, _operator, name);
        using var client = _factory.WithKey(key);
        var sent = await client.PostAsync($"/api/best/tenants/{_operator}/commands", Testbed.Envelope("report-readings", "ReportReadings",
            new { TenantId = _operator, Node = node, Driver = "580.95", Contract = 2, Devices = new[] { A100 }, HostMemoryBytes = 200L * 1024 * 1024 * 1024, JobNetwork = offers }));
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), await sent.Content.ReadAsStringAsync());
    }

    private async Task<JsonElement> Board() =>
        await Testbed.Json(await _factory.AsPlatform().GetAsync($"{Lane}/queries/get-market-board"));

    private async Task<JsonElement> Menu()
    {
        var read = await _agent.GetAsync($"/api/best/tenants/{_renter}/queries/get-menu");
        Assert.That(read.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        return await Testbed.Json(read);
    }

    private const long Disk = 20L * 1024 * 1024 * 1024;

    [Test]
    public async Task An_order_for_sites_carries_the_platforms_list_and_is_read_back_as_such()
    {
        await Testbed.OwnCardFor(_factory, _renter, network: true);
        var order = Guid.NewGuid().ToString();
        var sent = await RunJob(order, new { Network = "sites", DiskBytes = Disk });
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), await sent.Content.ReadAsStringAsync());

        var (_, held) = await _factory.Market.TryGetOrderAsync(order);
        Assert.That(held!.Network, Is.EqualTo("sites"));
        Assert.That(held.Sites, Does.Contain("huggingface.co").And.Contain("pypi.org"));
        Assert.That(held.Sites, Does.Not.Contain("github.com"), "off at first: its releases serve arbitrary binaries");

        var orders = await Testbed.Json(await _agent.GetAsync($"/api/best/tenants/{_renter}/queries/get-orders"));
        Assert.That(orders.GetProperty("orders").EnumerateArray().Single().GetProperty("network").GetString(), Is.EqualTo("sites"));
        Assert.That((await Board()).GetProperty("orders").EnumerateArray().Single().GetProperty("network").GetString(), Is.EqualTo("sites"));
    }

    [TestCase(null)]
    [TestCase("none")]
    public async Task An_order_that_asks_for_no_network_is_the_order_it_always_was(string? network)
    {
        await Testbed.OwnCardFor(_factory, _renter, network: true);
        var order = Guid.NewGuid().ToString();
        var sent = await (network is null ? RunJob(order, new { }) : RunJob(order, new { Network = network }));
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), await sent.Content.ReadAsStringAsync());

        var (_, held) = await _factory.Market.TryGetOrderAsync(order);
        Assert.That((held!.Network, held.Sites), Is.EqualTo(((string?)null, (IReadOnlyList<string>)Array.Empty<string>())));
        var orders = await Testbed.Json(await _agent.GetAsync($"/api/best/tenants/{_renter}/queries/get-orders"));
        Assert.That(orders.GetProperty("orders").EnumerateArray().Single().GetProperty("network").GetString(), Is.EqualTo("none"));
    }

    [Test]
    public async Task An_order_for_sites_that_names_no_disk_is_refused_in_words_and_nothing_is_ordered()
    {
        await Testbed.OwnCardFor(_factory, _renter, network: true);
        var order = Guid.NewGuid().ToString();
        var refused = await RunJob(order, new { Network = "sites" });
        var said = await refused.Content.ReadAsStringAsync();
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), said);
        Assert.That(said, Does.Contain("DiskBytes").And.Contain("/work"));
        Assert.That((await _factory.Market.TryGetOrderAsync(order)).Item2, Is.Null);
    }

    [TestCase("open")]
    [TestCase("all")]
    [TestCase("SITES")]
    public async Task A_network_that_is_not_one_is_refused_naming_the_field(string network)
    {
        await Testbed.OwnCardFor(_factory, _renter, network: true);
        var refused = await RunJob(Guid.NewGuid().ToString(), new { Network = network, DiskBytes = Disk });
        var said = await refused.Content.ReadAsStringAsync();
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), said);
        Assert.That(said, Does.Contain("Network"));
    }

    [Test]
    public async Task An_account_cannot_name_its_own_sites()
    {
        await Testbed.OwnCardFor(_factory, _renter, network: true);
        var refused = await RunJob(Guid.NewGuid().ToString(), new { Network = "sites", DiskBytes = Disk, Sites = new[] { "ifconfig.me" } });
        var said = await refused.Content.ReadAsStringAsync();
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), said);
        Assert.That(said, Does.Contain("Sites"));
    }

    [Test]
    public async Task What_a_node_says_it_offers_reaches_the_board_and_the_menu_lists_the_sites()
    {
        await Node("lab-a", null);
        var menu = await Menu();
        Assert.That(menu.GetProperty("job_network").GetProperty("sites").EnumerateArray().Select(s => s.GetString()), Does.Contain("pypi.org"));
        Assert.That((await Board()).GetProperty("nodes").EnumerateArray().Single().GetProperty("job_network").GetBoolean(), Is.False);

        await Node("lab-b", true);
        Assert.That((await Menu()).GetProperty("job_network").EnumerateObject().Select(p => p.Name), Is.EqualTo(new[] { "sites" }), "no size or offer: get-node says which of the account's nodes give it (Windlet.Ui#234)");
        var board = (await Board()).GetProperty("nodes").EnumerateArray().ToDictionary(n => n.GetProperty("name").GetString()!, n => n.GetProperty("job_network").GetBoolean());
        Assert.That((board["lab-a"], board["lab-b"]), Is.EqualTo((false, true)));
    }

    [Test]
    public async Task The_queries_that_answer_it_declare_it()
    {
        var nodes = await (await _agent.GetAsync($"/api/best/tenants/{_renter}/queries/get-nodes/1.0")).Content.ReadAsStringAsync();
        Assert.That(nodes, Does.Contain("job_network"));
        var settings = await (await _factory.AsPlatform().GetAsync($"{Lane}/queries/get-platform-settings/1.0")).Content.ReadAsStringAsync();
        Assert.That(settings, Does.Contain("\"sites\""));
    }

    [Test]
    public void A_node_gives_an_order_the_network_it_asked_for_only_when_it_said_so_and_any_node_gives_none()
    {
        var offers = new Windlet.Contracts.Model.Platform.NodeRecord { Id = "n-1", Name = "n-1", AccountId = "a-1", JobNetwork = true };
        var silent = new Windlet.Contracts.Model.Platform.NodeRecord { Id = "n-2", Name = "n-2", AccountId = "a-1" };
        Assert.That(Windlet.Services.Platform.Placement.GivesNetwork(offers, "sites"), Is.True);
        Assert.That(Windlet.Services.Platform.Placement.GivesNetwork(silent, "sites"), Is.False);
        Assert.That(Windlet.Services.Platform.Placement.GivesNetwork(silent, null), Is.True);
    }

    [Test]
    public void The_startup_script_turns_the_network_on_for_a_machine_of_the_fleet() =>
        Assert.That(Windlet.Services.Platform.NodeOnboarding.Script("https://windlet.io", "fleet", "verda-1", "token", "2026-11-01T00:00:00Z"), Does.Contain("WINDLET_NODE_MEMBER_JOB_NETWORK=on"));

    [Test]
    public void The_startup_script_installs_nftables_for_the_nodes_firewall_before_the_installer_when_the_machine_has_no_nft()
    {
        var script = Windlet.Services.Platform.NodeOnboarding.Script("https://windlet.io", "fleet", "verda-1", "token", "2026-11-01T00:00:00Z");
        var nft = script.IndexOf("if ! command -v nft", StringComparison.Ordinal);
        Assert.That(nft, Is.GreaterThan(0).And.LessThan(script.IndexOf("sh \"$installer\"", StringComparison.Ordinal)));
        Assert.That(script, Does.Contain("apt-get -o DPkg::Lock::Timeout=300 update -q >/dev/null && DEBIAN_FRONTEND=noninteractive apt-get -o DPkg::Lock::Timeout=300 install -y -q nftables >/dev/null && break; sleep 20; done; command -v nft >/dev/null 2>&1 || (echo"), "with no nft after its tries, the script stops before the installer rather than bring a node on with no firewall");
    }

    [Test]
    public void The_startup_script_names_the_platforms_public_registry_as_the_doors_and_never_a_local_one()
    {
        var DoorRegistry = Windlet.Services.Platform.NodeOnboarding.DoorRegistry;
        Assert.That((DoorRegistry("registry.windlet.io"), DoorRegistry("Registry.Windlet.IO "), DoorRegistry("localhost:5187"), DoorRegistry("127.0.0.1:5000"), DoorRegistry("registry"), DoorRegistry(null)),
            Is.EqualTo(("registry.windlet.io", "registry.windlet.io", (string?)null, (string?)null, (string?)null, (string?)null)));
        Assert.That(new[] { " localhost", "registry.localhost:5187", "10.0.0.5:5000", "192.168.1.20:5000", "8.8.8.8", "a.example/path", "a.example,b.example", "a b.example" }.Select(DoorRegistry), Is.All.Null);
        Assert.That(DoorRegistry("registry.example:5000"), Is.EqualTo("registry.example:5000"));
        var script = Windlet.Services.Platform.NodeOnboarding.Script("https://windlet.io", "fleet", "verda-1", "token", "2026-11-01T00:00:00Z", null, "registry.windlet.io");
        Assert.That(script, Does.Contain("echo WINDLET_NODE_MEMBER_DOOR_REGISTRY=registry.windlet.io >> /etc/windlet-node-member/env"));
        Assert.That(Windlet.Services.Platform.NodeOnboarding.Script("https://windlet.io", "fleet", "verda-1", "token", "2026-11-01T00:00:00Z"), Does.Not.Contain("DOOR_REGISTRY"));
    }

    [Test]
    public void The_startup_script_writes_the_owner_settings_it_is_given_and_leaves_the_rest_to_the_node()
    {
        var Script = Windlet.Services.Platform.NodeOnboarding.Script;
        var plain = Script("https://windlet.io", "fleet", "verda-1", "token", "2026-11-01T00:00:00Z", null);
        Assert.That(plain, Does.Not.Contain("WINDLET_NODE_MEMBER_DISK_FLOOR").And.Not.Contain("WINDLET_NODE_MEMBER_IMAGE_BOUND").And.Contain("MemTotal").And.Contain("WINDLET_NODE_MEMBER_JOB_NETWORK=on"));

        var set = Script("https://windlet.io", "fleet", "verda-1", "token", "2026-11-01T00:00:00Z", new(30, 60, 12));
        Assert.That(set, Does.Contain("echo WINDLET_NODE_MEMBER_DISK_FLOOR=30G >> /etc/windlet-node-member/env")
            .And.Contain("echo WINDLET_NODE_MEMBER_IMAGE_BOUND=60G >> /etc/windlet-node-member/env")
            .And.Contain("memory=12\n").And.Contain("JobMemoryGiB: this machine has"));
        Assert.That(plain, Does.Not.Contain("JobMemoryGiB"), "the machine's own memory less the host's share cannot be over the machine");
        Assert.That(set.IndexOf("JobMemoryGiB: this machine has", StringComparison.Ordinal), Is.LessThan(set.IndexOf("WINDLET_NODE_MEMBER_ONBOARDING_TOKEN", StringComparison.Ordinal)), "it stops before the token is on the machine's disk or anything is installed");
    }

    [TestCase("pypi.org,HuggingFace.co, pypi.org ", "pypi.org,huggingface.co")]
    public void A_list_of_sites_is_recorded_lowercase_and_each_once(string asked, string recorded)
    {
        var (value, refusal) = Windlet.Services.Platform.PlatformSettings.Find("jobs.allowed_sites")!.Canonical(System.Text.Json.Nodes.JsonValue.Create(asked));
        Assert.That((value, refusal), Is.EqualTo((recorded, (string?)null)));
    }

    [TestCase("")]
    [TestCase(" , ")]
    [TestCase("*")]
    [TestCase("*.hf.co")]
    [TestCase("https://pypi.org")]
    [TestCase("pypi.org:443")]
    [TestCase("pypi.org/simple")]
    [TestCase("8.8.8.8")]
    [TestCase("169.254.169.254")]
    [TestCase("localhost")]
    [TestCase("registry.localhost")]
    [TestCase("internal")]
    [TestCase("pypi.org,*")]
    public void A_list_that_could_say_more_than_exact_hosts_is_refused_naming_value(string asked)
    {
        var (value, refusal) = Windlet.Services.Platform.PlatformSettings.Find("jobs.allowed_sites")!.Canonical(System.Text.Json.Nodes.JsonValue.Create(asked));
        Assert.That(value, Is.Null);
        Assert.That(refusal, Does.Contain("Value"));
    }

    [Test]
    public void A_list_past_its_bound_or_that_is_not_text_is_refused()
    {
        var definition = Windlet.Services.Platform.PlatformSettings.Find("jobs.allowed_sites")!;
        var many = string.Join(',', Enumerable.Range(0, 65).Select(i => $"a{i}.example.com"));
        Assert.That(definition.Canonical(System.Text.Json.Nodes.JsonValue.Create(many)).Refusal, Does.Contain("at most 64"));
        Assert.That(definition.Canonical(System.Text.Json.Nodes.JsonValue.Create(5)).Refusal, Does.Contain("Value"));
        Assert.That(definition.Canonical(null).Refusal, Does.Contain("Value"));
    }
}
