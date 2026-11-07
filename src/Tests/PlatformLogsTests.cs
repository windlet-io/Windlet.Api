using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Windlet.Bus.RabbitMq;
using Windlet.Contracts;
using Windlet.Services;
using Windlet.Services.Platform;

namespace Windlet.Tests;

/// <summary>The platform's own new log lines, live on the admin lane's stream (spec#281): read off the collector's copy, told to no one else.</summary>
[TestFixture]
public class PlatformLogsTests
{
    private const string Lane = "/api/best/tenants/platform-001";

    /// <summary>One export as the log collector publishes it, after its k8s_attributes and transform/ecs processors.</summary>
    private const string Export = """
        {"resourceLogs":[{
          "resource":{"attributes":[
            {"key":"service.name","value":{"stringValue":"windlet-market"}},
            {"key":"service.namespace","value":{"stringValue":"windlet"}},
            {"key":"k8s.pod.name","value":{"stringValue":"windlet-market-7d9c-abcde"}},
            {"key":"k8s.node.name","value":{"stringValue":"telemetry-1"}},
            {"key":"container.image.name","value":{"stringValue":"ghcr.io/amarcode-studios/windlet-market"}},
            {"key":"container.image.tags","value":{"arrayValue":{"values":[{"stringValue":"abc123"}]}}}]},
          "scopeLogs":[{
            "scope":{"name":"Windlet.Market.Placement","attributes":[{"key":"elastic.mapping.mode","value":{"stringValue":"ecs"}}]},
            "logRecords":[
              {"timeUnixNano":"1794830400250000000","severityNumber":17,"severityText":"Error","body":{"stringValue":"placement failed for job-1"},
               "attributes":[{"key":"windlet.correlationId","value":{"stringValue":"job-1"}},{"key":"windlet.commandType","value":{"stringValue":"PlaceJob"}},
                 {"key":"exception.type","value":{"stringValue":"System.InvalidOperationException"}},{"key":"exception.message","value":{"stringValue":"no node"}},
                 {"key":"error.stack_trace","value":{"stringValue":"at Placement.Place()"}},{"key":"log.logger","value":{"stringValue":"Windlet.Market.Placement"}}]},
              {"observedTimeUnixNano":"1794830401000000000","severityNumber":9,"body":{"stringValue":"placed job-2"}},
              {"severityText":"Information","body":{"stringValue":"no time, left out"}}]}]},
          {"resource":{"attributes":[{"key":"service.namespace","value":{"stringValue":"windlet"}}]},
           "scopeLogs":[{"logRecords":[{"timeUnixNano":"1794830400000000000","body":{"stringValue":"no service, left out"}}]}]}]}
        """;

    [Test]
    public void The_collectors_export_reads_as_the_lines_list_log_lines_answers_and_what_does_not_read_is_no_line()
    {
        var lines = RabbitMqPlatformLogsFeed.Read(Encoding.UTF8.GetBytes(Export));
        Assert.That(lines, Has.Count.EqualTo(2), "a record with no time and a resource with no service are left out");
        var failed = lines[0];
        Assert.Multiple(() =>
        {
            Assert.That(failed.At, Is.EqualTo(new DateTime(2026, 11, 16, 12, 0, 0, 250, DateTimeKind.Utc)));
            Assert.That(failed.At.Kind, Is.EqualTo(DateTimeKind.Utc));
            Assert.That(failed.Service, Is.EqualTo("windlet-market"));
            Assert.That(failed.Level, Is.EqualTo("Error"));
            Assert.That(failed.CorrelationId, Is.EqualTo("job-1"));
            Assert.That(failed.CommandType, Is.EqualTo("PlaceJob"));
            Assert.That(failed.Message, Is.EqualTo("placement failed for job-1"));
            Assert.That(failed.ErrorType, Is.EqualTo("System.InvalidOperationException"));
            Assert.That(failed.ErrorMessage, Is.EqualTo("no node"));
            Assert.That(failed.StackTrace, Is.EqualTo("at Placement.Place()"));
            Assert.That(failed.Logger, Is.EqualTo("Windlet.Market.Placement"));
            Assert.That(failed.Pod, Is.EqualTo("windlet-market-7d9c-abcde"));
            Assert.That(failed.Node, Is.EqualTo("telemetry-1"));
            Assert.That(failed.Image, Is.EqualTo("ghcr.io/amarcode-studios/windlet-market:abc123"), "the image as the store's reader names it, name:tag");
        });
        var placed = lines[1];
        Assert.That((placed.Level, placed.Logger, placed.CorrelationId, placed.At), Is.EqualTo(("Information", "Windlet.Market.Placement", (string?)null, new DateTime(2026, 11, 16, 12, 0, 1, DateTimeKind.Utc))),
            "the level from the severity's number when the host named none, the logger from the scope, the time observed when none was stamped");
        Assert.That(RabbitMqPlatformLogsFeed.Read("not json"u8), Is.Empty);
        Assert.That(RabbitMqPlatformLogsFeed.Read("[1,2]"u8), Is.Empty);
        Assert.That(RabbitMqPlatformLogsFeed.Read("""{"resourceLogs":"no"}"""u8), Is.Empty);
        Assert.That(RabbitMqPlatformLogsFeed.Read("""{"resourceLogs":[{"resource":"x"}]}"""u8), Is.Empty, "parts of the wrong kind are no line, never a throw");
        Assert.That(RabbitMqPlatformLogsFeed.Read("""{"resourceLogs":[{"resource":{"attributes":[{"key":"service.name","value":{"stringValue":"s"}}]},"scopeLogs":[{"scope":[1]}]}]}"""u8), Is.Empty);
    }

    [Test]
    public void What_a_node_sends_of_its_own_reads_back_as_the_collector_passes_it_on()
    {
        var at = new DateTime(2026, 11, 7, 18, 0, 0, 125, DateTimeKind.Utc);
        var body = OtlpNodeLogs.Body("acct:lab-a", [new NodeLogLine(at, "Warning", "windlet_node::pull", "pull slow")]);
        var line = RabbitMqPlatformLogsFeed.Read(Encoding.UTF8.GetBytes(body.ToJsonString())).Single();
        Assert.That((line.Service, line.Level, line.CorrelationId, line.Logger, line.Message, line.At), Is.EqualTo((OtlpNodeLogs.ServiceName, "Warning", "acct:lab-a", "windlet_node::pull", "pull slow", at)));
    }

    [Test]
    public void New_lines_are_told_to_the_admin_lanes_streams_alone_as_list_log_lines_answers_them_and_a_stream_behind_is_told_it_missed_some()
    {
        var live = new LiveTelemetry();
        var now = DateTime.UtcNow;
        var lines = RabbitMqPlatformLogsFeed.Read(Encoding.UTF8.GetBytes(Export)).Reverse().ToList();
        Assert.That(live.WantsPlatformLogs(), Is.False, "no admin stream listens");
        using var account = live.Listen(admin: false, account: "acct");
        using var open = live.ListenOpen();
        Assert.That(live.WantsPlatformLogs(), Is.False, "an account's stream or the public surface's is no reason to tell them");
        using var admin = live.Listen(admin: true);
        Assert.That(live.WantsPlatformLogs(), Is.True);

        live.TellPlatformLogs(lines, now);
        live.TellPlatformLogs([], now);
        Assert.That(Told(account).Concat(Told(open)), Is.Empty, "never an account's or the public surface's");
        var told = Told(admin).Single();
        Assert.That(told.ContainsKey("id"), Is.False, "telemetry, no id");
        var wire = told["data"]!["lines"]!.AsArray();
        Assert.That(wire.Select(l => l!["message"]!.GetValue<string>()), Is.EqualTo(new[] { "placement failed for job-1", "placed job-2" }), "in the order they were logged");
        Assert.That(wire[0]!.AsObject().Select(p => p.Key), Is.EquivalentTo(new[] { "at", "service", "level", "correlationId", "commandType", "message", "errorType", "errorMessage", "stackTrace", "logger", "pod", "node", "image" }),
            "the line as list-log-lines answers it");
        Assert.That(told["data"]!.AsObject().ContainsKey("missed"), Is.False);

        for (var i = 0; i < LiveTelemetry.PlatformLogsBehind + 2; i++) live.TellPlatformLogs(lines, now);
        var behind = Told(admin);
        Assert.That(behind.Take(LiveTelemetry.PlatformLogsBehind).All(e => e["data"]!["lines"]!.AsArray().Count == 2), Is.True);
        Assert.That(behind.Skip(LiveTelemetry.PlatformLogsBehind).Select(e => (e["data"]!["lines"]!.AsArray().Count, e["data"]!["missed"]?.GetValue<bool>())), Is.All.EqualTo((0, (bool?)true)),
            "a stream with 8 waiting is told it missed lines, so it reads list-log-lines again");
        live.TellPlatformLogs(lines, now);
        Assert.That(Told(admin).Single()["data"]!["lines"]!.AsArray(), Has.Count.EqualTo(2), "once it read what waited, it is told lines again");
    }

    [Test]
    public async Task The_admin_lanes_stream_hears_what_a_service_and_a_node_logged_and_an_accounts_stream_none_of_it()
    {
        await using var factory = new WindletServerFactory();
        var host = Guid.NewGuid().ToString();
        var (key, node, _) = await Testbed.NodeKeyFor(factory, host, "lab-a");
        using var nodeClient = factory.WithKey(key);
        using var admin = factory.WithAdminSession(Guid.NewGuid().ToString());
        using var hosts = factory.WithKey(await Testbed.KeyFor(factory, host));
        static bool Heard(List<Testbed.SseEvent> e, string message) => e.Any(x => x.Type() == LiveTelemetry.PlatformLogsType
            && x.Data.GetProperty("data").GetProperty("lines").EnumerateArray().Any(l => l.GetProperty("message").GetString() == message));
        var watching = Testbed.ReadStreamAsync(admin, $"{Lane}/events/stream", e => Heard(e, "placed job-2") && Heard(e, "the node pulled"), TimeSpan.FromSeconds(8), telemetry: true);
        var theirs = Testbed.ReadStreamAsync(hosts, $"/api/best/tenants/{host}/events/stream", _ => false, TimeSpan.FromSeconds(3), telemetry: true);
        var live = factory.Services.GetRequiredService<LiveTelemetry>();
        for (var waited = 0; waited < 200 && !live.WantsPlatformLogs(); waited++) await Task.Delay(25);   // the admin stream listens

        factory.Telemetry.PublishPlatformLogs(Export);
        var sent = await nodeClient.PostAsync($"/api/best/tenants/{host}/commands", Testbed.Envelope("report-node-logs", "ReportNodeLogs",
            new { TenantId = host, Node = node, Lines = new[] { new { At = DateTime.UtcNow.ToString("O"), Level = "Information", Target = "windlet_node::pull", Message = "the node pulled" } } }));
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), await sent.Content.ReadAsStringAsync());

        var heard = (await watching).Where(e => e.Type() == LiveTelemetry.PlatformLogsType).ToList();
        Assert.That(heard.All(e => e.Id is null), Is.True, "telemetry, no id");
        var nodeLine = heard.SelectMany(e => e.Data.GetProperty("data").GetProperty("lines").EnumerateArray()).Single(l => l.GetProperty("message").GetString() == "the node pulled");
        Assert.That((nodeLine.GetProperty("service").GetString(), nodeLine.GetProperty("correlationId").GetString()), Is.EqualTo((OtlpNodeLogs.ServiceName, $"{host}:{node}")));
        Assert.That((await theirs).Select(e => e.Type()), Has.None.EqualTo(LiveTelemetry.PlatformLogsType), "the host's own stream hears none of it");
        Assert.That(BestEvents.AdminTypes, Does.Contain(LiveTelemetry.PlatformLogsType));
        Assert.That(BestEvents.Types, Does.Not.Contain(LiveTelemetry.PlatformLogsType), "an account's stream cannot ask for it");
        Assert.That(BestEvents.AdminDescribed, Does.Contain(LiveTelemetry.PlatformLogsDescribed));
    }

    private static List<JsonObject> Told(ILiveListener listener)
    {
        var told = new List<JsonObject>();
        while (listener.Envelopes.TryRead(out var e)) if (e["type"]!.GetValue<string>() == LiveTelemetry.PlatformLogsType) told.Add(e);
        return told;
    }
}
