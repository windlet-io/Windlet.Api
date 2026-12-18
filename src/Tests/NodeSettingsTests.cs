using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Windlet.Bus.RabbitMq;
using Windlet.Services;
using Windlet.Services.Platform;

namespace Windlet.Tests;

/// <summary>A node's settings set from the platform (Windlet.Ui#154): the account's agent sets one, the node is answered it with its readings and says what it runs on.</summary>
[TestFixture]
public class NodeSettingsTests
{
    private const long GiB = 1L << 30;
    private WindletServerFactory _factory = null!;
    private string _account = null!;
    private HttpClient _agent = null!;
    private HttpClient _node = null!;
    private string _nodeName = null!;

    [SetUp]
    public async Task SetUp()
    {
        _factory = new WindletServerFactory();
        _account = Guid.NewGuid().ToString();
        _agent = _factory.WithKey(await Testbed.KeyFor(_factory, _account));
        var (key, node, _) = await Testbed.NodeKeyFor(_factory, _account, "lab-a");
        _nodeName = node;
        _node = _factory.WithKey(key);
    }

    [TearDown]
    public void TearDown()
    {
        _agent.Dispose();
        _node.Dispose();
        _factory.Dispose();
    }

    private string Surface => $"/api/best/tenants/{_account}";

    private Task<HttpResponseMessage> Set(string name, long? value, string? node = null) => _agent.PostAsync($"{Surface}/commands",
        Testbed.Envelope("set-node-setting", "SetNodeSetting", new JsonObject { ["TenantId"] = _account, ["Node"] = node ?? _nodeName, ["Name"] = name, ["Value"] = value }));

    private Task<HttpResponseMessage> Readings(object? settings, int? contract = null) => _node.PostAsync($"{Surface}/commands",
        Testbed.Envelope("report-readings", "ReportReadings", settings is null
            ? new { TenantId = _account, Node = _nodeName, Contract = contract, Devices = Array.Empty<object>() }
            : new { TenantId = _account, Node = _nodeName, Contract = contract, Devices = Array.Empty<object>(), Settings = settings }));

    private static object Said(object values, string[]? pinned = null, object[]? refused = null, bool waiting = false) =>
        new { Values = values, Pinned = pinned ?? [], Refused = refused ?? [], Waiting = waiting };

    private async Task<JsonElement> Answered(object? settings, int? contract = null)
    {
        var response = await Readings(settings, contract);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Created), await response.Content.ReadAsStringAsync());
        return (await Testbed.Json(response)).GetProperty("answer");
    }

    private async Task<JsonElement> Settings() => await Testbed.Json(await _agent.GetAsync($"{Surface}/queries/get-node-settings?node={_nodeName}"));

    private static JsonElement One(JsonElement answer, string name) => answer.GetProperty("settings").EnumerateArray().Single(s => s.GetProperty("name").GetString() == name);

    [Test]
    public void The_schemas_list_is_the_catalogues_and_every_setting_has_a_group_and_the_nodes_name_for_it()
    {
        var schema = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Schemas", "set-node-setting", "1.0", "schema.json")))!;
        Assert.That(schema["properties"]!["Name"]!["enum"]!.AsArray().Select(n => n!.GetValue<string>()), Is.EqualTo(NodeSettings.All.Select(s => s.Name)));
        Assert.That(NodeSettings.All, Has.Count.EqualTo(18));
        Assert.That(NodeSettings.All.Select(s => s.Key), Is.Unique);
        Assert.That(NodeSettings.All.Select(s => s.EnvOf(2)), Is.EqualTo(NodeSettings.All.Select(s => "WINDLET_" + s.Key)), "Windlet.Node's names");
        Assert.That(NodeSettings.All.Select(s => s.EnvOf(3)), Is.EqualTo(NodeSettings.All.Select(s => "WINDLET_NODE_MEMBER_" + s.Key)), "windlet-node member's names");
        Assert.That(NodeSettings.All.Select(s => s.Group).Distinct(), Is.EquivalentTo(NodeSettings.Groups));
        Assert.That(NodeSettings.All.Select(s => s.EnvOf(2)), Has.None.AnyOf("WINDLET_URL", "WINDLET_NODE_KEY", "WINDLET_REGISTRIES", "WINDLET_CLEARTEXT", "WINDLET_RELEASES", "WINDLET_RUNTIMES", "WINDLET_DISK_HELPER", "WINDLET_DATA"), "trust and bootstrap stay on the machine");
    }

    [TestCase("job_network", 1L, "on")]
    [TestCase("job_network", 0L, "off")]
    [TestCase("image_bound_bytes", 42949672960L, "42949672960")]
    [TestCase("image_bound_bytes", 0L, "0")]
    [TestCase("pull_longest_seconds", 21600L, "21600s")]
    [TestCase("images_kept_seconds", 0L, "0")]
    [TestCase("readings_seconds", 5L, "5")]
    public void A_value_is_written_as_the_nodes_env_file_would_hold_it(string name, long value, string text) =>
        Assert.That(NodeSettings.Find(name)!.TextOf(value), Is.EqualTo(text));

    [Test]
    public async Task A_setting_is_answered_on_its_nodes_correlation_where_the_nodes_readings_tell_it_taken_or_refused()
    {
        await Answered(Said(new { WINDLET_IMAGE_BOUND = 8 * GiB }));
        var node = (await Testbed.Json(await _agent.GetAsync($"{Surface}/queries/get-node?node={_nodeName}"))).GetProperty("node");
        var correlation = node.GetProperty("correlation_id").GetString();
        var heard = Testbed.ReadStreamAsync(_agent, $"{Surface}/events/stream?correlationId={correlation}&type={LiveTelemetry.ReadingsType}", e => e.Count == 2, TimeSpan.FromSeconds(15), telemetry: true);
        var live = _factory.Services.GetRequiredService<LiveTelemetry>();
        await Testbed.Until(() => live.Listening(_account) == 1);

        var sent = await Testbed.Json(await Set("image_bound_bytes", 40 * GiB));
        Assert.That(sent.GetProperty("correlationId").GetString(), Is.EqualTo(correlation));
        await Task.Delay(LiveTelemetry.ReadingsEvery);
        await Answered(Said(new { WINDLET_IMAGE_BOUND = 8 * GiB }, refused: [new { Name = "WINDLET_IMAGE_BOUND", Why = "the disk holds 20 GiB" }]));
        await Task.Delay(LiveTelemetry.ReadingsEvery + TimeSpan.FromMilliseconds(100));
        await Answered(Said(new { WINDLET_IMAGE_BOUND = 40 * GiB }));

        var said = (await heard).Select(e => e.Data.GetProperty("data").GetProperty("settings_said")).ToList();
        Assert.That(said[0].GetProperty("refused").GetProperty("image_bound_bytes").GetString(), Is.EqualTo("the disk holds 20 GiB"));
        Assert.That(said[1].GetProperty("values").GetProperty("image_bound_bytes").GetInt64(), Is.EqualTo(40 * GiB));
    }

    [Test]
    public async Task A_node_behind_its_released_build_reads_so_on_get_node_and_in_its_readings_on_an_account_that_upgrades_by_hand()
    {
        var released = new string('b', 40);
        _factory.Releases.MemberWanted = released;
        var live = _factory.Services.GetRequiredService<LiveTelemetry>();
        var heard = Testbed.ReadStreamAsync(_agent, $"{Surface}/events/stream?type={LiveTelemetry.ReadingsType}", e => e.Count == 1, TimeSpan.FromSeconds(15), telemetry: true);
        await Testbed.Until(() => live.Listening(_account) == 1);
        await Answered(null, contract: 3);

        Assert.That((await heard)[0].Data.GetProperty("data").GetProperty("wanted_build").GetString(), Is.EqualTo(released));
        Assert.That((await Testbed.Json(await _agent.GetAsync($"{Surface}/queries/get-node?node={_nodeName}"))).GetProperty("node").GetProperty("wanted_build").GetString(), Is.EqualTo(released));
    }

    [Test]
    public async Task An_agent_sets_a_setting_and_the_node_is_answered_it_with_its_readings_and_a_null_puts_it_back()
    {
        await Answered(Said(new { WINDLET_IMAGE_BOUND = 8 * GiB }));
        Assert.That((await Answered(Said(new { WINDLET_IMAGE_BOUND = 8 * GiB }))).GetProperty("settings").EnumerateObject(), Is.Empty, "nothing set: an empty object, the machine's own hold");

        var sent = await Set("image_bound_bytes", 40 * GiB);
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), await sent.Content.ReadAsStringAsync());
        Assert.That(_factory.Market.SentOf("set-node-setting").Single()["Value"]!.GetValue<long>(), Is.EqualTo(40 * GiB));
        var told = await Answered(Said(new { WINDLET_IMAGE_BOUND = 8 * GiB }));
        Assert.That(told.GetProperty("settings").GetProperty("WINDLET_IMAGE_BOUND").GetString(), Is.EqualTo((40 * GiB).ToString()));

        var cleared = await Set("image_bound_bytes", null);
        Assert.That(cleared.StatusCode, Is.EqualTo(HttpStatusCode.Created), await cleared.Content.ReadAsStringAsync());
        Assert.That(_factory.Market.SentOf("set-node-setting").Last().ContainsKey("Value"), Is.True, "null goes on to the market, whose schema requires it");
        Assert.That((await Answered(Said(new { WINDLET_IMAGE_BOUND = 8 * GiB }))).GetProperty("settings").EnumerateObject(), Is.Empty);
    }

    [Test]
    public async Task What_the_node_says_is_read_beside_what_the_account_set()
    {
        await Set("cpus", 8);
        await Answered(Said(new { WINDLET_IMAGE_BOUND = 8 * GiB, WINDLET_CPUS = 4L }, ["WINDLET_DISK_FLOOR"], [new { Name = "WINDLET_CPUS", Why = "this host has 4 cores" }], true));
        var published = _factory.Market.Published.Last();
        var message = RabbitMqReadingsBus.Message(published);
        Assert.That(JsonNode.Parse(message.Body)!["settings"]!["Waiting"]!.GetValue<bool>(), Is.True, "on the exchange, for the telemetry");
        var delivered = Windlet.Bus.RabbitMq.RabbitMqReadingsFeed.Read(new RabbitMQ.Client.Events.BasicDeliverEventArgs("c", 1, false, "", "windlet-readings", message.Properties, message.Body));
        Assert.That(delivered!.Settings!["Waiting"]!.GetValue<bool>(), Is.True, "read back off the exchange, as the stream tells it");

        var answer = await Settings();
        Assert.That((answer.GetProperty("takes_settings").GetBoolean(), answer.GetProperty("waiting").GetBoolean()), Is.EqualTo((true, true)));
        Assert.That(answer.GetProperty("groups").EnumerateArray().Select(g => g.GetString()), Is.EqualTo(NodeSettings.Groups));
        var cpus = One(answer, "cpus");
        Assert.That((cpus.GetProperty("value").GetInt64(), cpus.GetProperty("set").GetInt64(), cpus.GetProperty("refused").GetString(), cpus.GetProperty("group").GetString()),
            Is.EqualTo((4L, 8L, "this host has 4 cores", NodeSettings.JobResources)));
        var bound = One(answer, "image_bound_bytes");
        Assert.That((bound.GetProperty("value").GetInt64(), bound.GetProperty("set").ValueKind, bound.GetProperty("unit").GetString()), Is.EqualTo((8 * GiB, JsonValueKind.Null, "bytes")));
        Assert.That(One(answer, "disk_floor_bytes").GetProperty("pinned").GetBoolean(), Is.True);
    }

    [Test]
    public async Task A_node_heard_saying_nothing_of_its_settings_takes_none_and_the_command_says_how_to_upgrade_it()
    {
        await Answered(null);
        Assert.That((await Settings()).GetProperty("takes_settings").GetBoolean(), Is.False);
        var refused = await Set("cpus", 4);
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await refused.Content.ReadAsStringAsync(), Does.Contain("takes no settings").And.Contain("install command"));
        Assert.That(_factory.Market.SentOf("set-node-setting"), Is.Empty);
    }

    [Test]
    public async Task A_node_not_heard_yet_can_be_set_for_when_it_comes_up()
    {
        var sent = await Set("job_network", 1);
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), await sent.Content.ReadAsStringAsync());
    }

    [Test]
    public async Task A_windlet_node_member_is_answered_and_read_by_its_own_names_and_is_wanted_windlet_nodes_latest_build()
    {
        _factory.Releases.Wanted = new string('a', 40);
        _factory.Releases.MemberWanted = new string('b', 40);
        await Set("cpus", 8);
        var told = await Answered(Said(new { WINDLET_NODE_MEMBER_CPUS = 4L, WINDLET_IMAGE_BOUND = 8 * GiB }, ["WINDLET_NODE_MEMBER_DISK_FLOOR"], [new { Name = "WINDLET_NODE_MEMBER_CPUS", Why = "this host has 4 cores" }]), NodeContract.Member);
        Assert.That(told.GetProperty("settings").EnumerateObject().Select(s => (s.Name, s.Value.GetString())), Is.EqualTo(new[] { ("WINDLET_NODE_MEMBER_CPUS", "8") }));
        Assert.That(told.GetProperty("wanted_build").GetString(), Is.EqualTo(new string('b', 40)), "a member is wanted windlet-node's latest release, never a Windlet.Node build");
        Assert.That(told.GetProperty("held").ValueKind, Is.EqualTo(JsonValueKind.Null), "contract 3 is served");

        var answer = await Settings();
        var cpus = One(answer, "cpus");
        Assert.That((cpus.GetProperty("value").GetInt64(), cpus.GetProperty("refused").GetString()), Is.EqualTo((4L, "this host has 4 cores")));
        Assert.That(One(answer, "image_bound_bytes").GetProperty("value").ValueKind, Is.EqualTo(JsonValueKind.Null), "a name of the other contract is not this node's");
        Assert.That(One(answer, "disk_floor_bytes").GetProperty("pinned").GetBoolean(), Is.True);

        var refused = await Set("disk_floor_bytes", GiB);
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        var why = await refused.Content.ReadAsStringAsync();
        Assert.That(why, Does.Contain("WINDLET_NODE_MEMBER_DISK_FLOOR in WINDLET_NODE_MEMBER_PINNED").And.Not.Match("WINDLET_(?!NODE_MEMBER)"));
    }

    [Test]
    public async Task Windlet_node_on_contract_2_is_answered_its_names_as_before()
    {
        await Set("cpus", 8);
        var told = await Answered(Said(new { WINDLET_CPUS = 4L }), 2);
        Assert.That(told.GetProperty("settings").EnumerateObject().Select(s => s.Name), Is.EqualTo(new[] { "WINDLET_CPUS" }));
        Assert.That(One(await Settings(), "cpus").GetProperty("value").GetInt64(), Is.EqualTo(4L));
    }

    [Test]
    public async Task A_setting_the_machines_owner_pinned_is_refused_naming_where_it_is_pinned()
    {
        await Answered(Said(new { }, ["WINDLET_JOB_NETWORK"]));
        var refused = await Set("job_network", 1);
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await refused.Content.ReadAsStringAsync(), Does.Contain("WINDLET_PINNED"));
    }

    [TestCase("cpus", 0L)]
    [TestCase("cpus", 5000L)]
    [TestCase("job_network", 2L)]
    [TestCase("images_kept_seconds", 604801L)]
    [TestCase("job_memory_bytes", 1L)]
    [TestCase("readings_seconds", 61L)]
    public async Task A_value_past_a_settings_bounds_is_refused_naming_value(string name, long value)
    {
        var refused = await Set(name, value);
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await refused.Content.ReadAsStringAsync(), Does.Contain("Value").And.Contain(name));
        Assert.That(_factory.Market.SentOf("set-node-setting"), Is.Empty);
    }

    [Test]
    public async Task A_setting_no_catalogue_lists_or_a_node_of_no_such_name_is_refused()
    {
        Assert.That((await Set("registries", 1)).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "the schema lists the settings");
        var missing = await Set("cpus", 4, "nowhere");
        Assert.That(missing.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await missing.Content.ReadAsStringAsync(), Does.Contain("get-nodes"));
    }

    [Test]
    public async Task The_nodes_own_key_cannot_change_its_settings()
    {
        var own = await _node.PostAsync($"{Surface}/commands",
            Testbed.Envelope("set-node-setting", "SetNodeSetting", new { TenantId = _account, Node = _nodeName, Name = "cpus", Value = 4 }));
        Assert.That(own.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "a node's key opens the node's commands and no other");
    }

    [Test]
    public async Task A_settings_the_edge_cannot_read_leave_the_node_told_nothing_at_all()
    {
        await Answered(Said(new { }));
        _factory.Market.Node(_account, _nodeName)!.Settings = null;
        Assert.That((await Answered(Said(new { }))).TryGetProperty("settings", out _), Is.False, "no settings key: the node changes nothing");
    }

    [Test]
    public async Task What_a_node_says_is_bounded_by_the_readings_schema()
    {
        var unbounded = await Readings(new { Values = new { windlet_cpus = 4 }, Pinned = Array.Empty<string>(), Refused = Array.Empty<object>(), Waiting = false });
        Assert.That(unbounded.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "the node's names only");
        Assert.That((await Readings(new { Values = new { WINDLET_CPUS = -1 }, Pinned = Array.Empty<string>(), Refused = Array.Empty<object>(), Waiting = false })).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That((await Readings(new { Values = new { }, Pinned = Array.Empty<string>(), Refused = new[] { new { Name = "WINDLET_CPUS", Why = new string('x', 501) } }, Waiting = false })).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
    }
}
