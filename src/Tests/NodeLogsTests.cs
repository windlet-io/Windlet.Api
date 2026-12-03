using System.Net;
using System.Text.Json.Nodes;
using NUnit.Framework;
using Windlet.Contracts;
using Windlet.Services.Platform;

namespace Windlet.Tests;

/// <summary>A node's own log lines: its own command at the edge, the log store behind it, never the market's queue.</summary>
[TestFixture]
public class NodeLogsTests
{
    private WindletServerFactory _factory = null!;
    private HttpClient _node = null!;
    private string _operator = null!;
    private string _nodeName = null!;

    [SetUp]
    public async Task SetUp()
    {
        _factory = new WindletServerFactory();
        _operator = Guid.NewGuid().ToString();
        var (key, node, _) = await Testbed.NodeKeyFor(_factory, _operator, "lab-a");
        _nodeName = node;
        _node = _factory.WithKey(key);
    }

    [TearDown]
    public void TearDown()
    {
        _node.Dispose();
        _factory.Dispose();
    }

    private static readonly DateTime At = new(DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond * TimeSpan.TicksPerMillisecond, DateTimeKind.Utc);

    private static object Line(string message = "the node started", string level = "Information", string? at = null, string? target = "windlet_node::node") =>
        new { At = at ?? At.ToString("O"), Level = level, Target = target, Message = message };

    private Task<HttpResponseMessage> Report(params object[] lines) => _node.PostAsync($"/api/best/tenants/{_operator}/commands",
        Testbed.Envelope("report-node-logs", "ReportNodeLogs", new { TenantId = _operator, Node = _nodeName, Lines = lines }));

    [Test]
    public async Task What_a_node_logged_is_kept_under_its_name_and_never_reaches_the_markets_queue()
    {
        var sent = await Report(Line(), Line("it failed", "Error"));
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), await sent.Content.ReadAsStringAsync());
        Assert.That(_factory.Market.SentOf("report-node-logs"), Is.Empty, "logs are telemetry: never the market's queue");
        var (node, lines) = _factory.Telemetry.NodeLines.Single();
        Assert.That(node, Is.EqualTo($"{_operator}:{_nodeName}"), "a name is unique only on its account");
        Assert.That(lines.Select(l => l.Level), Is.EqualTo(new[] { "Information", "Error" }));
        Assert.That(lines[0].At, Is.EqualTo(At));
        Assert.That(lines[0].Target, Is.EqualTo("windlet_node::node"));
    }

    [TestCase("0001-01-01T00:00:00Z")]
    [TestCase("2020-01-01T00:00:00Z")]
    [TestCase("9999-12-31T00:00:00Z")]
    public async Task A_line_of_no_time_the_store_keeps_is_refused_and_never_reaches_it(string at)
    {
        var sent = await Report(Line(at: at));
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), await sent.Content.ReadAsStringAsync());
        Assert.That(await sent.Content.ReadAsStringAsync(), Does.Contain("clock"));
        Assert.That(_factory.Telemetry.NodeLines, Is.Empty);
    }

    [Test]
    public async Task A_line_from_before_an_outage_the_store_still_keeps_is_taken_and_one_older_than_it_keeps_is_refused()
    {
        // The store keeps 90 days: a node back after a month away still reports what it logged while it was cut off.
        var kept = await Report(Line(at: At.AddDays(-30).ToString("O")));
        Assert.That(kept.StatusCode, Is.EqualTo(HttpStatusCode.Created), await kept.Content.ReadAsStringAsync());
        var gone = await Report(Line(at: At.AddDays(-92).ToString("O")));
        Assert.That(gone.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), await gone.Content.ReadAsStringAsync());
        Assert.That(await gone.Content.ReadAsStringAsync(), Does.Contain("more than 91 days old"));
    }

    [Test]
    public async Task A_line_is_as_long_as_it_is_once_normalised()
    {
        var sent = await Report(Line(new string('\u0344', 8192)));
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), await sent.Content.ReadAsStringAsync());
        Assert.That(await sent.Content.ReadAsStringAsync(), Does.Contain("once normalised"));
        Assert.That(_factory.Telemetry.NodeLines, Is.Empty);
    }

    [Test]
    public async Task Control_characters_never_reach_the_store_and_the_text_is_normalised_first()
    {
        var sent = await Report(Line("café\u0007\u009b\tok\nnext"));
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), await sent.Content.ReadAsStringAsync());
        Assert.That(_factory.Telemetry.NodeLines.Single().Lines[0].Message, Is.EqualTo("café\tok\nnext"));
    }

    [Test]
    public async Task A_line_with_nothing_left_after_cleaning_is_refused_by_name()
    {
        var sent = await Report(Line("\u0007\u0007"));
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await sent.Content.ReadAsStringAsync(), Does.Contain("Lines"));
        Assert.That(_factory.Telemetry.NodeLines, Is.Empty);
    }

    [Test]
    public async Task More_text_than_one_report_carries_is_refused_and_says_how_much()
    {
        var big = new string('x', 8192);
        var sent = await Report(Enumerable.Range(0, 40).Select(_ => Line(big)).ToArray());
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await sent.Content.ReadAsStringAsync(), Does.Contain("at most"));
    }

    [TestCase("Debug")]
    [TestCase("information")]
    public async Task A_level_the_platform_does_not_keep_is_refused_at_the_edge(string level)
    {
        var sent = await Report(Line(level: level));
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
    }

    [Test]
    public async Task The_store_not_answering_is_a_try_again_never_a_lost_line()
    {
        _factory.Telemetry.NodeLinesTaken = false;
        var sent = await Report(Line());
        Assert.That((int)sent.StatusCode, Is.GreaterThanOrEqualTo(500), "the node sends again what a 5xx did not take");
    }

    [Test]
    public async Task Another_nodes_name_is_refused_for_this_key()
    {
        var sent = await _node.PostAsync($"/api/best/tenants/{_operator}/commands",
            Testbed.Envelope("report-node-logs", "ReportNodeLogs", new { TenantId = _operator, Node = "someone-elses", Lines = new[] { Line() } }));
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
    }

    [Test]
    public void The_shipped_shape_routes_to_this_platform_and_is_followed_by_the_nodes_name()
    {
        var body = OtlpNodeLogs.Body("lab-a",
        [
            new NodeLogLine(new DateTime(2026, 11, 1, 9, 0, 0, 250, DateTimeKind.Utc), "Error", "windlet_node::node", "it failed"),
            new NodeLogLine(new DateTime(2026, 11, 1, 9, 0, 1, DateTimeKind.Utc), "Information", null, "started")
        ]);
        var resource = body["resourceLogs"]![0]!;
        var attributes = resource["resource"]!["attributes"]!.AsArray().ToDictionary(a => a!["key"]!.GetValue<string>(), a => a!["value"]!["stringValue"]!.GetValue<string>());
        Assert.That(attributes["service.namespace"], Is.EqualTo("windlet"));
        Assert.That(attributes["service.name"], Is.EqualTo("windlet-node"));
        var scopes = resource["scopeLogs"]!.AsArray();
        Assert.That(scopes.Select(s => s!["scope"]!["name"]!.GetValue<string>()), Is.EqualTo(new[] { "windlet_node::node", "windlet-node" }));
        var record = scopes[0]!["logRecords"]![0]!;
        Assert.That(record["severityText"]!.GetValue<string>(), Is.EqualTo("Error"));
        Assert.That(record["severityNumber"]!.GetValue<int>(), Is.EqualTo(17));
        Assert.That(record["timeUnixNano"]!.GetValue<string>(), Is.EqualTo("1793523600250000000"));
        Assert.That(record["body"]!["stringValue"]!.GetValue<string>(), Is.EqualTo("it failed"));
        var warning = OtlpNodeLogs.Body("lab-a", [new NodeLogLine(new DateTime(2026, 11, 1, 9, 0, 0, DateTimeKind.Utc), "Warning", null, "slow")]);
        Assert.That(warning["resourceLogs"]![0]!["scopeLogs"]![0]!["logRecords"]![0]!["severityNumber"]!.GetValue<int>(), Is.EqualTo(13));
        Assert.That(record["attributes"]![0]!["key"]!.GetValue<string>(), Is.EqualTo("windlet.correlationId"));
        Assert.That(record["attributes"]![0]!["value"]!["stringValue"]!.GetValue<string>(), Is.EqualTo("lab-a"));
    }
}
