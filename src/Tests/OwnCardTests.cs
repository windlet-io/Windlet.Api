using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Windlet.Api.Services;
using Windlet.Services.Platform;

namespace Windlet.Tests;

/// <summary>
/// An account's own cards (spec#291, the private fleet): get-menu lists the cards on the account's own nodes by model, run-job's Model orders
/// one with no platform offer naming it, at no price, and the order waits for and is placed on the account's own nodes alone, whatever
/// market.own_nodes_only says.
/// </summary>
[TestFixture]
public class OwnCardTests
{
    private const long GiB = 1024L * 1024 * 1024;
    private const string H100 = "NVIDIA H100 80GB HBM3";
    private WindletServerFactory _factory = null!;
    private string _renter = null!;
    private HttpClient _agent = null!;
    private string _stranger = null!;

    private static object Card(string name, long memory = 80 * GiB) => new
    {
        id = "GPU-own-0", vendor = "nvidia", name, memory = new { total_bytes = memory, free_bytes = memory },
        compute = new[] { new { api = "cuda", version = "13.0" } }, availability = new { state = "free" }
    };

    [SetUp]
    public async Task SetUp()
    {
        _factory = new WindletServerFactory();
        _renter = Guid.NewGuid().ToString();
        _stranger = Guid.NewGuid().ToString();
        _agent = _factory.WithKey(await Testbed.KeyFor(_factory, _renter));
    }

    [TearDown]
    public void TearDown()
    {
        _agent.Dispose();
        _factory.Dispose();
    }

    private async Task<string> Node(string account, string name, object card, bool up = true, long freeDisk = 400 * GiB, long hostMemory = 200 * GiB)
    {
        var (key, node, _) = await Testbed.NodeKeyFor(_factory, account, name);
        using var client = _factory.WithKey(key);
        var sent = await client.PostAsync($"/api/best/tenants/{account}/commands", Testbed.Envelope("report-readings", "ReportReadings",
            new { TenantId = account, Node = node, Driver = "580.95", Contract = 2, Devices = new[] { card }, HostMemoryBytes = hostMemory, FreeDiskBytes = freeDisk }));
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), await sent.Content.ReadAsStringAsync());
        if (up) _factory.Market.Up(account, node);
        return node;
    }

    private Task<HttpResponseMessage> RunJob(string order, object what)
    {
        var body = new Dictionary<string, object?> { ["CorrelationId"] = order, ["TenantId"] = _renter, ["Image"] = "busybox:1.36", ["DeadlineSeconds"] = 600 };
        foreach (var property in what.GetType().GetProperties()) body[property.Name] = property.GetValue(what);
        return _agent.PostAsync($"/api/best/tenants/{_renter}/commands", Testbed.Envelope("run-job", "RunJob", body));
    }

    private async Task<JsonElement> OwnModels() =>
        (await Testbed.Json(await _agent.GetAsync($"/api/best/tenants/{_renter}/queries/get-menu"))).GetProperty("own_models");

    private async Task<string[]?> WaitsFor(string order) =>
        (await Testbed.Json(await _agent.GetAsync($"/api/best/tenants/{_renter}/queries/get-orders"))).GetProperty("orders").EnumerateArray()
            .Single(o => o.GetProperty("order").GetString() == order).GetProperty("waits_for") is { ValueKind: JsonValueKind.Array } w ? [.. w.EnumerateArray().Select(r => r.GetString()!)] : null;

    [Test]
    public async Task An_account_orders_a_card_no_offer_names_by_its_model_on_its_own_nodes_alone_at_no_price()
    {
        Assert.That((await OwnModels()).GetArrayLength(), Is.Zero, "no node of its own");
        await Node(_stranger, "strangers-h100", Card(H100));

        var refused = await RunJob(Guid.NewGuid().ToString(), new { Model = H100 });
        var said = await refused.Content.ReadAsStringAsync();
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), said);
        Assert.That(said, Does.Contain("Model").And.Contain("register-node"), "a stranger's H100 is no card of the account's");

        await Node(_renter, "own-h100", Card(H100), up: false);
        var models = await OwnModels();
        var h100 = models.EnumerateArray().Single();
        Assert.That((h100.GetProperty("model").GetString(), h100.GetProperty("memory_bytes").GetInt64(), h100.GetProperty("devices").GetInt32()), Is.EqualTo((H100, 80 * GiB, 0)),
            "listed while its node is not up, counted only once it is; the stranger's is not the account's");

        var order = Guid.NewGuid().ToString();
        var sent = await RunJob(order, new { Model = "nvidia h100 80gb hbm3 " });
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), await sent.Content.ReadAsStringAsync());
        Assert.That(await WaitsFor(order), Is.EqualTo(new[] { Placement.ShortDown }), "only its own card serves it, and its node is not up: the stranger's free H100 never takes it, with market.own_nodes_only off");

        await Node(_renter, "own-h100-2", Card(H100));
        h100 = (await OwnModels()).EnumerateArray().Single();
        Assert.That((h100.GetProperty("devices").GetInt32(), h100.GetProperty("devices_free").GetInt32()), Is.EqualTo((1, 1)));
        Assert.That(await WaitsFor(order), Is.Empty, "its own card could take it now");

        var board = await Testbed.Json(await _factory.AsPlatform().GetAsync("/api/best/tenants/platform-001/queries/get-market-board"));
        var queued = board.GetProperty("orders").EnumerateArray().Single(o => o.GetProperty("order").GetString() == order);
        var accepted = queued.GetProperty("accepted").EnumerateArray().Single();
        Assert.That((accepted.GetProperty("offer").GetString(), accepted.GetProperty("price_per_second").GetDouble(), accepted.GetProperty("device_names")[0].GetString()),
            Is.EqualTo((Placement.OwnOffer, 0d, H100)), "market-pm places it by the card's name, on the account's own nodes, at no price");
        Assert.That(queued.GetProperty("memory_bytes").GetInt64(), Is.EqualTo(80 * GiB), "the card's own device memory");
    }

    [Test]
    public async Task A_model_the_account_has_no_card_of_or_named_beside_a_size_is_refused_in_words()
    {
        await Node(_renter, "own-l40s", Card("NVIDIA L40S", 48 * GiB));
        var refused = await RunJob(Guid.NewGuid().ToString(), new { Model = H100 });
        var said = await refused.Content.ReadAsStringAsync();
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), said);
        Assert.That(said, Does.Contain("NVIDIA L40S").And.Contain("own_models"), "names the account's own cards");

        var both = await RunJob(Guid.NewGuid().ToString(), new { Model = "NVIDIA L40S", Size = "small" });
        Assert.That(both.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await both.Content.ReadAsStringAsync(), Does.Contain("one of Model, Offer, Filter or Size"));
    }

    [Test]
    public async Task A_card_on_a_node_short_of_the_orders_disk_shows_none_free_and_its_order_may_ask_for_less()
    {
        await Node(_renter, "own-small-disk", Card(H100), freeDisk: 20 * GiB);
        var h100 = (await OwnModels()).EnumerateArray().Single();
        Assert.That(h100.GetProperty("disk_bytes").GetInt64(), Is.GreaterThan(20 * GiB), "the disk an order by this model takes unless it names another");
        Assert.That(h100.GetProperty("devices_free").GetInt32(), Is.Zero, "own_models never differs from where the order can go");

        var whole = Guid.NewGuid().ToString();
        var sent = await RunJob(whole, new { Model = H100 });
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), await sent.Content.ReadAsStringAsync());
        Assert.That(await WaitsFor(whole), Is.EqualTo(new[] { Placement.ShortDisk }));

        var small = Guid.NewGuid().ToString();
        sent = await RunJob(small, new { Model = H100, DiskBytes = 10 * GiB });
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), await sent.Content.ReadAsStringAsync());
        Assert.That(await WaitsFor(small), Is.Empty, "the account's own machine is its own to size");
    }

    [Test]
    public async Task A_card_on_a_fresh_machine_reads_free_and_its_order_without_DiskBytes_takes_the_own_card_disk_setting()
    {
        await Node(_renter, "own-fresh", Card(H100), freeDisk: 148 * GiB);
        _factory.Accounting.HoldPlatformSetting(PlatformSettings.MarketOwnDiskBytes, (160 * GiB).ToString());
        var h100 = (await OwnModels()).EnumerateArray().Single();
        Assert.That((h100.GetProperty("disk_bytes").GetInt64(), h100.GetProperty("devices_free").GetInt32()), Is.EqualTo((160 * GiB, 0)),
            "own_models counts by the setting: a disk past the node's free one leaves no card free");
        Assert.That(h100.GetProperty("short_of").EnumerateArray().Select(r => r.GetString()), Is.EqualTo(new[] { Placement.ShortDisk }), "and says why: the card is free, the disk is short");
        var most = h100.GetProperty("disk_most_bytes").GetInt64();
        Assert.That(most, Is.EqualTo(148 * GiB), "with the most disk an order may name and still go there: the node's own free disk, to the byte");
        var fits = Guid.NewGuid().ToString();
        var fitted = await RunJob(fits, new { Model = H100, DiskBytes = most });
        Assert.That(fitted.StatusCode, Is.EqualTo(HttpStatusCode.Created), await fitted.Content.ReadAsStringAsync());
        Assert.That(await WaitsFor(fits), Is.Empty, "an order naming that much waits for nothing");

        _factory.Accounting.HoldPlatformSetting(PlatformSettings.MarketOwnDiskBytes, PlatformSettings.Find(PlatformSettings.MarketOwnDiskBytes)!.Default.ToString());
        h100 = (await OwnModels()).EnumerateArray().Single();
        Assert.That((h100.GetProperty("disk_bytes").GetInt64(), h100.GetProperty("devices_free").GetInt32()), Is.EqualTo((50 * GiB, 1)),
            "by default an H100 on a fresh machine with 148 GiB free reads free, though its size's disk is 150 GiB");

        var order = Guid.NewGuid().ToString();
        var sent = await RunJob(order, new { Model = H100 });
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), await sent.Content.ReadAsStringAsync());
        Assert.That(await WaitsFor(order), Is.Empty, "an order that names no DiskBytes waits on nothing");
    }

    [Test]
    public async Task An_order_by_a_model_may_name_no_more_disk_than_the_menus_most()
    {
        await Node(_renter, "own-h100", Card(H100));
        var menu = await Testbed.Json(await _agent.GetAsync($"/api/best/tenants/{_renter}/queries/get-menu"));
        var most = menu.GetProperty("max_disk_bytes").GetInt64();
        var refused = await RunJob(Guid.NewGuid().ToString(), new { Model = H100, DiskBytes = most + GiB });
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await refused.Content.ReadAsStringAsync(), Does.Contain("DiskBytes").And.Contain("max_disk_bytes"), "a node's disk helper makes no larger disk than the menu sells");
    }

    [Test]
    public void An_own_cards_disk_is_held_to_the_menus_most_or_to_its_own_when_the_menu_names_none()
    {
        Assert.That(MarketCommands.OwnCardDisk(10 * GiB, 150 * GiB, null, "model H100"), Is.EqualTo(10 * GiB), "less than it would take is its own to ask");
        Assert.That(() => MarketCommands.OwnCardDisk(151 * GiB, 150 * GiB, null, "model H100"), Throws.Exception.With.Message.Contains("max_disk_bytes"), "no most named: no more than it would take");
        Assert.That(MarketCommands.OwnCardDisk(400 * GiB, 150 * GiB, 500 * GiB, "model H100"), Is.EqualTo(400 * GiB));
        Assert.That(() => MarketCommands.OwnCardDisk(501 * GiB, 150 * GiB, 500 * GiB, "model H100"), Throws.Exception.With.Message.Contains("max_disk_bytes").And.Message.Not.Contains("sells no disk"));
    }

    [Test]
    public void An_own_cards_default_disk_past_the_menus_most_is_refused_naming_the_setting_never_clamped()
    {
        Assert.That(MarketCommands.OwnCardDefaultDisk(50 * GiB, 500 * GiB, "model H100"), Is.EqualTo(50 * GiB));
        Assert.That(MarketCommands.OwnCardDefaultDisk(600 * GiB, null, "model H100"), Is.EqualTo(600 * GiB), "no most named: nothing to hold it to");
        Assert.That(() => MarketCommands.OwnCardDefaultDisk(600 * GiB, 500 * GiB, "model H100"),
            Throws.Exception.With.Message.Contains("market.own_disk_bytes").And.Message.Contains("max_disk_bytes").And.Message.Contains("DiskBytes"));
    }

    [Test]
    public async Task An_order_by_a_model_with_no_DiskBytes_is_refused_when_the_own_card_disk_is_past_the_menus_most()
    {
        await Node(_renter, "own-h100", Card(H100));
        var menu = await Testbed.Json(await _agent.GetAsync($"/api/best/tenants/{_renter}/queries/get-menu"));
        var most = menu.GetProperty("max_disk_bytes").GetInt64();
        _factory.Accounting.HoldPlatformSetting(PlatformSettings.MarketOwnDiskBytes, (most + GiB).ToString());
        var refused = await RunJob(Guid.NewGuid().ToString(), new { Model = H100 });
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await refused.Content.ReadAsStringAsync(), Does.Contain("market.own_disk_bytes"));
        var named = await RunJob(Guid.NewGuid().ToString(), new { Model = H100, DiskBytes = most });
        Assert.That(named.StatusCode, Is.EqualTo(HttpStatusCode.Created), await named.Content.ReadAsStringAsync());
    }

    [Test]
    public void Every_command_sent_on_an_accounts_route_leaves_TenantId_out_of_required_and_says_the_route_writes_it()
    {
        var schemas = Directory.GetFiles(Path.Combine(Testbed.SrcDir(), "Api", "Schemas"), "schema.json", SearchOption.AllDirectories);
        var checkedAny = false;
        foreach (var file in schemas)
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            var root = doc.RootElement;
            if (!root.TryGetProperty("x-scope", out var scope) || scope.GetString() is not ("tenant" or "tenant-or-admin")) continue;
            if (!root.GetProperty("properties").TryGetProperty("TenantId", out var tenant)) continue;
            checkedAny = true;
            var required = root.TryGetProperty("required", out var r) ? r.EnumerateArray().Select(x => x.GetString()).ToArray() : [];
            Assert.That(required, Does.Not.Contain("TenantId"), $"{file}: the account's route writes TenantId when it is left out (spec#306, spec#309)");
            Assert.That(tenant.TryGetProperty("description", out var said) ? said.GetString() : null, Does.Contain("left out"), $"{file}: says so");
        }
        Assert.That(checkedAny, Is.True);
    }

    [Test]
    public async Task An_order_by_a_model_that_leaves_TenantId_out_is_the_routes_accounts_and_goes_to_its_own_card()
    {
        await Node(_renter, "own-h100", Card(H100));
        var order = Guid.NewGuid().ToString();
        var sent = await _agent.PostAsync($"/api/best/tenants/{_renter}/commands", Testbed.Envelope("run-job", "RunJob",
            new { CorrelationId = order, Image = "busybox:1.36", DeadlineSeconds = 600, Model = H100 }));
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), await sent.Content.ReadAsStringAsync());
        Assert.That(await WaitsFor(order), Is.Empty, "the order is the route's account's, so its own card takes it");
    }

    [Test]
    public async Task The_platform_credential_on_an_accounts_route_gets_the_routes_account_for_an_account_command_that_leaves_TenantId_out()
    {
        await Node(_renter, "own-h100", Card(H100));
        using var platform = _factory.AsPlatform();
        var order = Guid.NewGuid().ToString();
        var sent = await platform.PostAsync($"/api/best/tenants/{_renter}/commands", Testbed.Envelope("run-job", "RunJob",
            new { CorrelationId = order, Image = "busybox:1.36", DeadlineSeconds = 600, Model = H100 }));
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), await sent.Content.ReadAsStringAsync());
        Assert.That(await WaitsFor(order), Is.Empty, "the order is the route's account's, never a null one");
    }

    [Test]
    public async Task Onboarding_a_machine_on_an_account_says_first_what_any_of_its_own_cards_needs_whatever_the_model()
    {
        var sent = await _agent.PostAsync($"/api/best/tenants/{_renter}/commands", Testbed.Envelope("onboard-node", "OnboardNode", new { Name = "own-needs" }));
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), await sent.Content.ReadAsStringAsync());
        var answer = (await Testbed.Json(sent)).GetProperty("answer");
        var own = answer.GetProperty("needs")[0];
        Assert.Multiple(() =>
        {
            Assert.That((own.GetProperty("offer").GetString(), own.GetProperty("model").ValueKind), Is.EqualTo(("own", JsonValueKind.Null)));
            Assert.That(own.GetProperty("disk_gib").GetInt64(), Is.EqualTo(50 + 25 + 50), "the system's, the 25 GiB image bound's images and the larger of the 50 GiB floor and market.own_disk_bytes");
            Assert.That((own.GetProperty("memory_gib").GetInt64(), own.GetProperty("job_memory_gib").GetInt64(), own.GetProperty("image_bound_gib").GetInt64()), Is.EqualTo((12L, 4L, 25L)),
                "the host's 8 GiB and the 4 GiB a job holds when its order names no memory, as Windlet.Node's DEFAULT_JOB_MEMORY");
            Assert.That(own.GetProperty("link_bytes_per_second").ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(answer.GetProperty("note").GetString(), Does.Contain("offer own with no model").And.Contain("image_bound_bytes").And.Contain("is no floor"));
        });
    }

    [Test]
    public async Task An_own_order_records_the_memory_its_job_holds_and_own_models_counts_the_cards_a_nodes_job_memory_holds()
    {
        var (key, node, _) = await Testbed.NodeKeyFor(_factory, _renter, "own-three");
        using (var client = _factory.WithKey(key))
        {
            object Gpu(int i) => new
            {
                id = $"GPU-own-{i}", vendor = "nvidia", name = H100, memory = new { total_bytes = 80 * GiB, free_bytes = 80 * GiB },
                compute = new[] { new { api = "cuda", version = "13.0" } }, availability = new { state = "free" }
            };
            var sent = await client.PostAsync($"/api/best/tenants/{_renter}/commands", Testbed.Envelope("report-readings", "ReportReadings",
                new { TenantId = _renter, Node = node, Driver = "580.95", Contract = 2, Devices = new[] { Gpu(0), Gpu(1), Gpu(2) }, HostMemoryBytes = 8 * GiB, FreeDiskBytes = 400 * GiB }));
            Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), await sent.Content.ReadAsStringAsync());
        }
        _factory.Market.Up(_renter, node);
        var h100 = (await OwnModels()).EnumerateArray().Single();
        Assert.That((h100.GetProperty("devices").GetInt32(), h100.GetProperty("devices_free").GetInt32()), Is.EqualTo((3, 2)),
            "8 GiB of job memory holds two jobs of market.own_job_memory_bytes' 4 GiB, so the third card reads taken (spec#312)");

        var order = Guid.NewGuid().ToString();
        var placed = await RunJob(order, new { Model = H100 });
        Assert.That(placed.StatusCode, Is.EqualTo(HttpStatusCode.Created), await placed.Content.ReadAsStringAsync());
        Assert.That(_factory.Market.SentOf("run-job").Last()["HostMemoryBytes"]!.GetValue<long>(), Is.EqualTo(4 * GiB), "the order records the memory its node gives its job");

        _factory.Accounting.HoldPlatformSetting(PlatformSettings.MarketOwnJobMemoryBytes, (8 * GiB).ToString());
        h100 = (await OwnModels()).EnumerateArray().Single();
        Assert.That(h100.GetProperty("devices_free").GetInt32(), Is.EqualTo(1), "the setting is what is counted");
    }

    [Test]
    public async Task A_model_no_node_whose_job_memory_holds_its_job_has_is_refused_naming_the_setting()
    {
        await Node(_renter, "own-small-memory", Card(H100, 80 * GiB), hostMemory: 2 * GiB);
        var refused = await RunJob(Guid.NewGuid().ToString(), new { Model = H100 });
        var said = await refused.Content.ReadAsStringAsync();
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), said);
        Assert.That(said, Does.Contain("market.own_job_memory_bytes").And.Contain("4 GiB").And.Contain("2 GiB").And.Contain("job_memory_bytes").And.Contain("set-node-setting"),
            "it says what a job holds, what the node gives, and both fixes, never waiting until it fails (spec#312)");

        _factory.Accounting.HoldPlatformSetting(PlatformSettings.MarketOwnJobMemoryBytes, (32 * GiB).ToString());
        var onboarded = await _agent.PostAsync($"/api/best/tenants/{_renter}/commands", Testbed.Envelope("onboard-node", "OnboardNode", new { Name = "own-small-pool", JobMemoryGiB = 20 }));
        Assert.That(onboarded.StatusCode, Is.EqualTo(HttpStatusCode.Created), await onboarded.Content.ReadAsStringAsync());
        Assert.That((await Testbed.Json(onboarded)).GetProperty("answer").GetProperty("note").GetString(), Does.Contain("With JobMemoryGiB 20, the account's own cards take no run-job Model order, each of whose jobs holds 32 GiB"),
            "onboarding says so before the machine is set up, when the setting is past the sizes' own floor that onboard-node already refuses under");
    }

    [Test]
    public async Task Get_node_tells_the_nodes_free_disk()
    {
        await Node(_renter, "own-h100", Card(H100), freeDisk: 148 * GiB);
        var answer = await Testbed.Json(await _agent.GetAsync($"/api/best/tenants/{_renter}/queries/get-node?node=own-h100"));
        Assert.That(answer.GetProperty("node").GetProperty("free_disk_bytes").GetInt64(), Is.EqualTo(148 * GiB));
    }

    [Test]
    public async Task Get_nodes_schema_lists_every_field_a_device_is_answered_with()
    {
        var card = new
        {
            id = "GPU-own-0", vendor = "nvidia", name = H100, memory = new { total_bytes = 80 * GiB, free_bytes = 80 * GiB },
            compute = new[] { new { api = "cuda", version = "13.0" } }, temperature_c = 33.0, power_w = 36.0, utilisation_pct = 0.0, energy_j = 104889.0,
            availability = new { state = "free" }
        };
        await Node(_renter, "own-h100", card);
        var answer = await Testbed.Json(await _agent.GetAsync($"/api/best/tenants/{_renter}/queries/get-node?node=own-h100"));
        var device = answer.GetProperty("node").GetProperty("devices")[0];
        var schema = await Testbed.Json(await _agent.GetAsync($"/api/best/tenants/{_renter}/queries/get-node/1.0"));
        var listed = schema.GetProperty("response").GetProperty("properties").GetProperty("node").GetProperty("properties").GetProperty("devices")
            .GetProperty("items").GetProperty("properties").EnumerateObject().Select(p => p.Name).ToHashSet();
        Assert.That(device.EnumerateObject().Select(p => p.Name).Where(n => !listed.Contains(n)), Is.Empty, "a field get-node answers is in its schema");
        Assert.That(device.GetProperty("energy_j").GetDouble(), Is.EqualTo(104889.0));
    }

    [TestCase("io.windlet.workflows.run-a-job")]
    [TestCase("io.windlet.workflows.push-and-run-an-image")]
    [TestCase("io.windlet.workflows.connect-a-node")]
    public void The_recipes_an_account_follows_say_how_to_order_its_own_card(string id)
    {
        var recipe = JsonSerializer.Serialize(BestWorkflowCatalogue.BuildRecipe(id, "https://h"));
        Assert.That(recipe, Does.Contain("own_models").And.Contain("Model"));
    }

    [Test]
    public void Run_a_job_first_finds_where_the_person_works_and_orders_on_the_workspaces_route()
    {
        var recipe = JsonSerializer.SerializeToElement(BestWorkflowCatalogue.BuildRecipe("io.windlet.workflows.run-a-job", "https://h")!, JsonSerializerOptions.Web);
        var first = recipe.GetProperty("steps")[0];
        var guidance = first.GetProperty("guidance").GetString()!;
        Assert.Multiple(() =>
        {
            Assert.That(first.GetProperty("dataschema").GetString(), Is.EqualTo("https://h/queries/list-workspaces/1.0"), "an agent new to Windlet finds the team's workspace before it orders (spec#317)");
            Assert.That(guidance, Does.Contain("--tenant {workspace_id}").And.Contain("/api/best/tenants/{workspace_id}"));
            Assert.That(guidance, Does.Contain("own account has none unless they brought one on"));
            Assert.That(guidance, Does.Contain("the only one whose machines_up is above 0"), "an agent told to use the team's GPU picks the workspace where machines are up (spec#319)");
            Assert.That(recipe.GetProperty("description").GetString(), Does.Contain("workspace's route"));
        });
    }

    [Test]
    public async Task An_accounts_route_tells_a_newcomer_of_its_workspaces_before_its_menu()
    {
        using var renter = _factory.WithKey(await Testbed.KeyFor(_factory, _renter));
        var index = await Testbed.Json(await renter.GetAsync($"/api/best/tenants/{_renter}"));
        Assert.That(index.GetProperty("note").GetString(), Does.Contain("list-workspaces").And.Contain("--tenant <workspace id>"), "a team's machines are its workspace's (spec#317)");
    }

    [Test]
    public void Run_jobs_TenantId_says_the_route_decides_it()
    {
        var schema = JsonNode.Parse(File.ReadAllText(Path.Combine(Testbed.SchemasDir(), "run-job", "1.0", "schema.json")))!;
        var tenant = schema["properties"]!["TenantId"]!["description"]!.GetValue<string>();
        Assert.That(tenant, Does.Contain("the route decides: left out").And.Contain("send the id of the route you are on").And.Contain("--tenant"), "spec#317");
    }

    [Test]
    public void No_recipe_says_a_doubled_comma()
    {
        var texts = BestWorkflowCatalogue.Names().Keys
            .Select(id => (id, recipe: JsonSerializer.SerializeToElement(BestWorkflowCatalogue.BuildRecipe(id, "https://h")!, JsonSerializerOptions.Web)))
            .SelectMany(r => r.recipe.GetProperty("steps").EnumerateArray().Select(s => (r.id, text: s.GetProperty("guidance").GetString()!)).Append((r.id, text: r.recipe.GetProperty("description").GetString()!)))
            .ToList();
        Assert.That(texts, Is.Not.Empty);
        Assert.That(texts.Where(t => t.text.Contains(",,", StringComparison.Ordinal)).Select(t => t.id), Is.Empty, "every recipe reads as sentences");
    }

    [Test]
    public void Every_step_that_reads_an_order_back_names_its_parameter()
    {
        var steps = BestWorkflowCatalogue.Names().Keys
            .SelectMany(id => JsonSerializer.SerializeToElement(BestWorkflowCatalogue.BuildRecipe(id, "https://h")!, JsonSerializerOptions.Web).GetProperty("steps").EnumerateArray().Select(s => (id, s)))
            .Where(x => x.s.GetProperty("dataschema").GetString() is { } d && (d.EndsWith("/get-order/1.0") || d.EndsWith("/get-job-logs/1.0") || d.EndsWith("/get-job-output/1.0")))
            .ToList();
        var unnamed = steps.Where(x => !x.s.GetProperty("guidance").GetString()!.Contains("order = ", StringComparison.Ordinal)).Select(x => $"{x.id} {x.s.GetProperty("dataschema")}").ToList();
        Assert.Multiple(() =>
        {
            Assert.That(steps, Is.Not.Empty);
            Assert.That(unnamed, Is.Empty, "an agent need not guess get-order's parameter (spec#317)");
        });
    }

    [Test]
    public async Task The_public_surface_and_the_admin_lane_list_no_own_models()
    {
        await Node(_renter, "own-h100", Card(H100));
        using var anonymous = _factory.CreateClient();
        var open = await Testbed.Json(await anonymous.GetAsync("/api/best/public/queries/get-menu"));
        Assert.That(open.TryGetProperty("own_models", out var none) ? none.ValueKind : JsonValueKind.Null, Is.EqualTo(JsonValueKind.Null));
    }

    [Test]
    public async Task While_own_nodes_only_holds_the_public_surface_lists_nothing_and_an_account_still_reads_its_own()
    {
        await Node(_renter, "own-h100", Card(H100));
        using var admin = _factory.WithKey(await Testbed.AdminKeyFor(_factory, Guid.NewGuid().ToString()));
        using var anonymous = _factory.CreateClient();
        var set = await admin.PostAsync("/api/best/tenants/platform-001/commands", Testbed.Envelope("set-platform-setting", "SetPlatformSetting", new { Name = "market.own_nodes_only", Value = 1 }));
        Assert.That(set.StatusCode, Is.EqualTo(HttpStatusCode.Created), await set.Content.ReadAsStringAsync());
        try
        {
            var open = await Testbed.Json(await anonymous.GetAsync("/api/best/public/queries/get-menu"));
            Assert.Multiple(() =>
            {
                Assert.That(open.GetProperty("sizes").GetArrayLength(), Is.Zero);
                Assert.That(open.GetProperty("offers").GetArrayLength(), Is.Zero);
                Assert.That(open.GetProperty("filters").GetArrayLength(), Is.Zero);
                Assert.That(open.GetProperty("currency").ValueKind, Is.EqualTo(JsonValueKind.Null), "no price, so no currency");
            });
            using var renter = _factory.WithKey(await Testbed.KeyFor(_factory, _renter));
            var mine = await Testbed.Json(await renter.GetAsync($"/api/best/tenants/{_renter}/queries/get-menu"));
            Assert.That(mine.GetProperty("own_models").GetArrayLength(), Is.EqualTo(1), "an account's own menu stands");
        }
        finally
        {
            await admin.PostAsync("/api/best/tenants/platform-001/commands", Testbed.Envelope("set-platform-setting", "SetPlatformSetting", new { Name = "market.own_nodes_only", Value = 0 }));
        }
    }

    [Test]
    public async Task An_accounts_menu_says_no_order_is_charged_while_own_nodes_only_holds_and_charged_otherwise()
    {
        await Node(_renter, "own-h100", Card(H100));
        using var admin = _factory.WithKey(await Testbed.AdminKeyFor(_factory, Guid.NewGuid().ToString()));
        using var renter = _factory.WithKey(await Testbed.KeyFor(_factory, _renter));
        var before = await Testbed.Json(await renter.GetAsync($"/api/best/tenants/{_renter}/queries/get-menu"));
        Assert.That(before.GetProperty("charged").GetBoolean(), Is.True, "an order off the account's own nodes is charged at its price");
        Assert.That(Prices(before).Where(p => p > 0), Is.Not.Empty, "while charged, the menu quotes its prices");
        var set = await admin.PostAsync("/api/best/tenants/platform-001/commands", Testbed.Envelope("set-platform-setting", "SetPlatformSetting", new { Name = "market.own_nodes_only", Value = 1 }));
        Assert.That(set.StatusCode, Is.EqualTo(HttpStatusCode.Created), await set.Content.ReadAsStringAsync());
        try
        {
            var mine = await Testbed.Json(await renter.GetAsync($"/api/best/tenants/{_renter}/queries/get-menu"));
            Assert.Multiple(() =>
            {
                Assert.That(mine.GetProperty("charged").GetBoolean(), Is.False, "every order runs on the account's own nodes, at no price (spec#293)");
                Assert.That(mine.GetProperty("sizes").GetArrayLength(), Is.GreaterThan(0), "the sizes are still answered, for when it is lifted");
                Assert.That(mine.GetProperty("offers").GetArrayLength(), Is.GreaterThan(0));
                Assert.That(Prices(mine), Is.Not.Empty.And.All.EqualTo(0), "no price beside charged false (spec#318)");
                Assert.That(mine.GetProperty("currency").ValueKind, Is.EqualTo(JsonValueKind.String), "the administrators' prices page still reads the currency");
            });
        }
        finally
        {
            await admin.PostAsync("/api/best/tenants/platform-001/commands", Testbed.Envelope("set-platform-setting", "SetPlatformSetting", new { Name = "market.own_nodes_only", Value = 0 }));
        }
    }

    [Test]
    public async Task Run_jobs_impact_is_financial_only_while_an_order_is_charged()
    {
        using var admin = _factory.WithKey(await Testbed.AdminKeyFor(_factory, Guid.NewGuid().ToString()));
        using var renter = _factory.WithKey(await Testbed.KeyFor(_factory, _renter));
        async Task<(JsonElement Entry, JsonElement Schema)> Impact()
        {
            var catalogue = await Testbed.Json(await renter.GetAsync($"/api/best/tenants/{_renter}/commands"));
            var entry = catalogue.GetProperty("commands").EnumerateArray().Single(c => c.GetProperty("schema").GetString() == "run-job").GetProperty("impact");
            var schema = await Testbed.Json(await renter.GetAsync($"/api/best/tenants/{_renter}/commands/run-job/1.0"));
            return (entry, schema.GetProperty("impact"));
        }
        var charged = await Impact();
        Assert.That(charged.Entry.GetProperty("categories").EnumerateArray().Select(c => c.GetString()), Does.Contain("financial"), "an order off the account's own machines is billed");
        var set = await admin.PostAsync("/api/best/tenants/platform-001/commands", Testbed.Envelope("set-platform-setting", "SetPlatformSetting", new { Name = "market.own_nodes_only", Value = 1 }));
        Assert.That(set.StatusCode, Is.EqualTo(HttpStatusCode.Created), await set.Content.ReadAsStringAsync());
        try
        {
            var free = await Impact();
            Assert.Multiple(() =>
            {
                foreach (var impact in new[] { free.Entry, free.Schema })
                {
                    Assert.That(impact.GetProperty("categories").EnumerateArray().Select(c => c.GetString()), Is.EqualTo(new[] { "operations" }), "nothing is charged, so no client asks about money (spec#318)");
                    Assert.That(impact.GetProperty("warning").GetString(), Does.Contain("about the job, not money").And.Contain("pass --yes"), "an agent with no terminal is told what to do");
                }
            });
        }
        finally
        {
            await admin.PostAsync("/api/best/tenants/platform-001/commands", Testbed.Envelope("set-platform-setting", "SetPlatformSetting", new { Name = "market.own_nodes_only", Value = 0 }));
        }
    }

    // Every price get-menu quotes: each size's, each offer's per second and per hour, each filter's range, and the extra disk's.
    private static IEnumerable<double> Prices(JsonElement menu)
    {
        foreach (var size in menu.GetProperty("sizes").EnumerateArray()) yield return size.GetProperty("price_per_second").GetDouble();
        foreach (var offer in menu.GetProperty("offers").EnumerateArray())
        {
            yield return offer.GetProperty("price_per_second").GetDouble();
            yield return offer.GetProperty("price_per_hour").GetDouble();
        }
        foreach (var filter in menu.GetProperty("filters").EnumerateArray())
            foreach (var name in new[] { "price_per_second", "price_per_hour" })
                if (filter.GetProperty(name) is { ValueKind: JsonValueKind.Object } range)
                {
                    yield return range.GetProperty("low").GetDouble();
                    yield return range.GetProperty("high").GetDouble();
                }
        if (menu.GetProperty("extra_disk_price_per_gib_second") is { ValueKind: JsonValueKind.Number } disk) yield return disk.GetDouble();
    }

    [Test]
    public void Every_renter_recipe_that_speaks_of_a_price_or_a_bill_says_first_it_holds_only_while_get_menu_says_charged()
    {
        // Not the platform's charge: the administrators' lane, the hidden cash and invoices, and a model or cloud provider's own bill.
        string[] apart = ["rent-a-machine-on-your-cloud", "see-your-cash", "buy-cash", "see-your-invoices", "set-who-your-invoices-name", "use-your-own-model-key", "approve-an-admin-agent", "onboard-a-node",
            "take-a-node-off-the-market", "change-a-platform-setting", "change-the-menu", "set-the-prices", "give-an-account-cash", "refund-an-account-cash", "answer-support-requests", "revoke-this-admin-agent"];
        var money = new System.Text.RegularExpressions.Regex(@"(?i)\b(bill|billed|billing|price|prices|cost|costs|pay|pays|paid)\b");
        var recipes = BestWorkflowCatalogue.Names().Keys.Where(id => !apart.Any(a => id.EndsWith("." + a, StringComparison.Ordinal)))
            .Select(id => (id, recipe: JsonSerializer.SerializeToElement(BestWorkflowCatalogue.BuildRecipe(id, "https://h")!, JsonSerializerOptions.Web))).ToList();
        var unqualified = recipes.Where(r => money.IsMatch(r.recipe.GetRawText()) && !r.recipe.GetProperty("description").GetString()!.Contains(BestWorkflowCatalogue.WhileCharged, StringComparison.Ordinal))
            .Select(r => r.id).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(recipes.Select(r => r.id), Does.Contain("io.windlet.workflows.serve-a-model"));
            Assert.That(unqualified, Is.Empty, "while market.own_nodes_only holds no order is charged, and an agent quotes no price or bill (spec#315)");
        });
    }

    [Test]
    public async Task The_public_menu_fails_closed_when_the_platform_settings_cannot_be_read()
    {
        using var anonymous = _factory.CreateClient();
        _factory.Accounting.Readable = false;
        try
        {
            var open = await Testbed.Json(await anonymous.GetAsync("/api/best/public/queries/get-menu"));
            Assert.That(open.GetProperty("offers").GetArrayLength() + open.GetProperty("sizes").GetArrayLength(), Is.Zero, "settings that may hold market.own_nodes_only were not read");
        }
        finally
        {
            _factory.Accounting.Readable = true;
        }
    }

    [Test]
    public void No_menu_offer_or_filter_may_be_named_as_an_own_card_is_taken()
    {
        var menu = new Menu { Offers = [new Offer(Placement.OwnOffer, "Own", null, ["NVIDIA H100 80GB HBM3"], 80 * GiB, new Compute("cuda", "12"), null, null, 0.001)] };
        Assert.That(menu.Problems(), Has.Some.Contains("'own' is the name an order by an account's own card is taken with"));
    }
}
