using System.Text.Json.Nodes;
using Elastic.Clients.Elasticsearch;
using Elastic.Transport;
using Microsoft.Extensions.Logging.Abstractions;
using Windlet.Contracts;
using Windlet.Contracts.Model;
using Windlet.DataReader.Elastic;

namespace Windlet.Tests;

/// <summary>
/// The adapter over Windlet.Telemetry's streams on the telemetry store, against a fake Elasticsearch: an order's logs searched by
/// its account and the order together, a page narrowed after its cursor while the run's figures stay whole, a tail read newest
/// first and answered in order; a device's readings searched by node, device and window, summarised and bucketed; a stream not
/// made yet an empty answer, a store that does not answer never read as "none".
/// </summary>
[TestFixture]
public class ElasticTelemetryReaderTests
{
    private ElasticAccountStoreTests.FakeElastic _elastic = null!;
    private ElasticTelemetryReader _reader = null!;

    [SetUp]
    public void SetUp()
    {
        _elastic = new ElasticAccountStoreTests.FakeElastic();
        var settings = new AppSettings { KeyUsesStream = "windlet-key-uses-test", LogsStream = "windlet-logs-test", TrainingStream = "windlet-training-test", ReadingsHistoryStream = "windlet-readings-history-test" };
        var client = new ElasticsearchClient(new ElasticsearchClientSettings(new SingleNodePool(new Uri("http://es.test:9200")),
            new HttpRequestInvoker((_, _) => _elastic)).EnableHttpCompression(false));
        _reader = new ElasticTelemetryReader(settings, NullLogger<ElasticTelemetryReader>.Instance, client);
    }

    [TearDown]
    public void TearDown() => _elastic.Dispose();

    [Test]
    public async Task A_keys_last_use_is_read_by_account_and_a_stream_not_made_yet_reads_as_none()
    {
        _elastic.AnswerIn["windlet-key-uses-test"] = new JsonObject
        {
            ["hits"] = new JsonObject { ["total"] = new JsonObject { ["value"] = 3 }, ["hits"] = new JsonArray() },
            ["aggregations"] = new JsonObject
            {
                ["keys"] = new JsonObject
                {
                    ["buckets"] = new JsonArray(new JsonObject { ["key"] = "k-1", ["last"] = new JsonObject { ["value"] = 1793754000000d } })
                }
            }
        };
        var (read, uses) = await _reader.TryGetKeyUsesAsync("t-1", ["k-1", "k-2"], CancellationToken.None);
        Assert.That(read, Is.True);
        Assert.That(uses["k-1"], Is.EqualTo(DateTimeOffset.FromUnixTimeMilliseconds(1793754000000).UtcDateTime));
        Assert.That(_elastic.Bodies[^1], Does.Contain("t-1").And.Contain("\"k-1\"").And.Contain("\"k-2\"").And.Contain("\"size\":2"), "the account's keys of now alone, however many it revoked");

        _elastic.MissingIndex = "windlet-key-uses-test";
        (read, uses) = await _reader.TryGetKeyUsesAsync("t-1", ["k-1"], CancellationToken.None);
        Assert.That(read, Is.True);
        Assert.That(uses, Is.Empty);

        var asked = _elastic.Bodies.Count;
        (read, uses) = await _reader.TryGetKeyUsesAsync("t-1", [], CancellationToken.None);
        Assert.That((read, uses.Count, _elastic.Bodies.Count), Is.EqualTo((true, 0, asked)), "an account with no agent key asks nothing");
    }

    private static JsonObject Hit(long seq, string text, bool last = false) => new()
    {
        ["_id"] = $"o-1:{seq}",
        ["_source"] = new JsonObject
        {
            ["@timestamp"] = "2026-10-25T09:00:00.5Z", ["tenantId"] = "t-1", ["order"] = "o-1", ["seq"] = seq, ["stream"] = seq % 2 == 0 ? "out" : "err",
            ["text"] = text, ["droppedBytes"] = 0, ["last"] = last
        }
    };

    private static JsonObject LogsAnswer(double? dropped, long lastCount, params JsonObject[] hits) => new()
    {
        ["took"] = 1, ["timed_out"] = false,
        ["hits"] = new JsonObject { ["hits"] = new JsonArray(hits.Select(h => (JsonNode)h).ToArray()) },
        ["aggregations"] = new JsonObject { ["dropped"] = new JsonObject { ["value"] = dropped }, ["last"] = new JsonObject { ["doc_count"] = lastCount } }
    };

    [Test]
    public async Task A_page_is_searched_by_the_account_and_the_order_after_its_cursor_with_the_runs_figures_whole()
    {
        _elastic.AnswerIn["windlet-logs-test"] = LogsAnswer(4096, 1, Hit(3, "c\n"), Hit(4, "", last: true));
        var (read, page) = await _reader.TryGetLogsAsync("t-1", "o-1", 2, fromEnd: false, 500);

        Assert.That(read, Is.True);
        Assert.That(_elastic.Requests.Single(), Is.EqualTo("POST /windlet-logs-test/_search"));
        var search = JsonNode.Parse(_elastic.Bodies.Single())!;
        var filters = search["query"]!["bool"]!["filter"]!.ToJsonString();
        Assert.Multiple(() =>
        {
            Assert.That(filters, Does.Contain("\"tenantId\":\"t-1\"").And.Contain("\"order\":\"o-1\""), "never the order alone");
            Assert.That(search["post_filter"]!["range"]!["seq"]!["gt"]!.GetValue<long>(), Is.EqualTo(2), "the cursor narrows the lines, not the figures");
            Assert.That(search["sort"]![0]!["seq"]!.GetValue<string>(), Is.EqualTo("asc"));
            Assert.That(search["size"]!.GetValue<int>(), Is.EqualTo(500));
            Assert.That(search["collapse"]!["field"]!.GetValue<string>(), Is.EqualTo("seq"), "a chunk sent again across a rollover is kept twice and read once");
            Assert.That(page.Lines.Select(l => (l.Seq, l.Stream, l.Text)), Is.EqualTo(new[] { (3L, "err", "c\n"), (4L, "out", "") }));
            Assert.That(page.Lines[0].At, Is.EqualTo(new DateTime(2026, 10, 25, 9, 0, 0, 500, DateTimeKind.Utc)));
            Assert.That(page.Lines[0].At.Kind, Is.EqualTo(DateTimeKind.Utc));
            Assert.That((page.LastLanded, page.DroppedBytes), Is.EqualTo((true, 4096L)));
        });
    }

    [Test]
    public async Task The_training_is_read_from_its_own_stream_as_a_page_of_logs_is()
    {
        _elastic.AnswerIn["windlet-training-test"] = LogsAnswer(0, 1, Hit(5, "windlet-training/1 {\"step\": 1}\n"), Hit(9, "", last: true));
        var (read, page) = await _reader.TryGetTrainingAsync("t-1", "o-1", 2, 2000);

        Assert.That(read, Is.True);
        Assert.That(_elastic.Requests.Single(), Is.EqualTo("POST /windlet-training-test/_search"));
        var search = JsonNode.Parse(_elastic.Bodies.Single())!;
        Assert.That(search["query"]!["bool"]!["filter"]!.ToJsonString(), Does.Contain("\"tenantId\":\"t-1\"").And.Contain("\"order\":\"o-1\""), "never the order alone");
        Assert.That((search["post_filter"]!["range"]!["seq"]!["gt"]!.GetValue<long>(), search["sort"]![0]!["seq"]!.GetValue<string>(), search["size"]!.GetValue<int>()), Is.EqualTo((2L, "asc", 2000)));
        Assert.That(page.Lines.Select(l => l.Seq), Is.EqualTo(new[] { 5L, 9L }));
        Assert.That(page.LastLanded, Is.True);
    }

    [Test]
    public async Task A_tail_is_read_newest_first_and_answered_in_order()
    {
        _elastic.AnswerIn["windlet-logs-test"] = LogsAnswer(null, 0, Hit(9, "i"), Hit(8, "h"));
        var (_, page) = await _reader.TryGetLogsAsync("t-1", "o-1", -1, fromEnd: true, 2);
        var search = JsonNode.Parse(_elastic.Bodies.Single())!;
        Assert.That(search["sort"]![0]!["seq"]!.GetValue<string>(), Is.EqualTo("desc"));
        Assert.That(search.AsObject().ContainsKey("post_filter"), Is.False);
        Assert.That(page.Lines.Select(l => l.Seq), Is.EqualTo(new[] { 8L, 9L }));
        Assert.That((page.LastLanded, page.DroppedBytes), Is.EqualTo((false, 0L)), "none dropped: the max of nothing is none");
    }

    [Test]
    public async Task A_stream_not_made_yet_is_empty_and_a_store_that_does_not_answer_is_unreadable()
    {
        _elastic.MissingIndex = "windlet-logs-test";
        var (logsRead, page) = await _reader.TryGetLogsAsync("t-1", "o-1", -1, false, 10);
        Assert.That((logsRead, page.Lines.Count, page.LastLanded), Is.EqualTo((true, 0, false)));
        var (read, readings) = await _reader.TryGetDeviceReadingsAsync("n-1", "gpu-0", DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow, 10);
        Assert.That((read, readings!.Kept), Is.EqualTo((true, 0L)));

        _elastic.Failing = true;
        Assert.That((await _reader.TryGetLogsAsync("t-1", "o-1", -1, false, 10)).Success, Is.False);
        Assert.That((await _reader.TryGetDeviceReadingsAsync("n-1", "gpu-0", DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow, 10)).Success, Is.False);
    }

    [Test]
    public async Task A_devices_readings_are_searched_by_node_device_and_window_and_read_as_their_summary_and_series()
    {
        var from = new DateTime(2026, 10, 25, 9, 0, 0, DateTimeKind.Utc);
        var to = from.AddMinutes(60);
        _elastic.AnswerIn["windlet-readings-history-test"] = new JsonObject
        {
            ["hits"] = new JsonObject { ["total"] = new JsonObject { ["value"] = 720 }, ["hits"] = new JsonArray() },
            ["aggregations"] = new JsonObject
            {
                ["utilisation"] = new JsonObject { ["count"] = 720, ["avg"] = 81.5, ["max"] = 99.0 },
                ["memory"] = new JsonObject { ["count"] = 720, ["avg"] = 2.0e10, ["max"] = 3.0e10 },
                ["total"] = new JsonObject { ["value"] = 4.8e10 },
                ["power"] = new JsonObject { ["count"] = 0, ["avg"] = null, ["max"] = null },
                ["temperature"] = new JsonObject { ["value"] = 71.0 },
                ["energy"] = new JsonObject { ["count"] = 720, ["min"] = 1000.0, ["max"] = 55000.0 },
                ["series"] = new JsonObject
                {
                    ["buckets"] = new JsonArray(
                        new JsonObject { ["key"] = new DateTimeOffset(from).ToUnixTimeMilliseconds(), ["utilisation"] = new JsonObject { ["value"] = 80.0 }, ["memory"] = new JsonObject { ["value"] = 2.0e10 }, ["power"] = new JsonObject { ["value"] = null }, ["temperature"] = new JsonObject { ["value"] = 70.0 } })
                }
            }
        };

        var (read, readings) = await _reader.TryGetDeviceReadingsAsync("n-1", "gpu-0", from, to, 300);

        Assert.That(read, Is.True);
        var search = JsonNode.Parse(_elastic.Bodies.Single())!;
        Assert.Multiple(() =>
        {
            var filters = search["query"]!["bool"]!["filter"]!.ToJsonString();
            Assert.That(filters, Does.Contain("\"nodeId\":\"n-1\"").And.Contain("\"device\":\"gpu-0\"").And.Contain("2026-10-25T09:00:00.0000000Z").And.Contain("2026-10-25T10:00:00.0000000Z"));
            Assert.That(search["aggs"]!["series"]!["date_histogram"]!["fixed_interval"]!.GetValue<string>(), Is.EqualTo("12s"), "an hour in 300 points");
            Assert.That(readings!.Kept, Is.EqualTo(720));
            Assert.That(readings.UtilisationPct, Is.EqualTo(new Spread(81.5, 99)));
            Assert.That((readings.MemoryUsedBytes.Max, readings.MemoryTotalBytes), Is.EqualTo((3.0e10, 4.8e10)));
            Assert.That(readings.PowerW, Is.EqualTo(new Spread(null, null)), "a MIG instance reads no power");
            Assert.That((readings.TemperatureMax, readings.EnergyJ), Is.EqualTo((71.0, 54000.0)), "the energy is its count's rise across the run");
            Assert.That(readings.Series.Single(), Is.EqualTo(new DevicePoint(from, 80, 2.0e10, null, 70)));
        });
    }

    [Test]
    public async Task A_windows_series_starts_its_buckets_at_its_start_and_ends_them_within_its_points()
    {
        var from = new DateTime(2026, 10, 25, 9, 0, 7, DateTimeKind.Utc);

        await _reader.TryGetDeviceReadingsAsync("n-1", "gpu-0", from, from.AddMinutes(60), 300);

        var search = JsonNode.Parse(_elastic.Bodies.Single())!;
        Assert.That(search["aggs"]!["series"]!["date_histogram"]!["offset"]!.GetValue<string>(), Is.EqualTo("7000ms"), "09:00:07 is 7 s past a 12 s bucket of the epoch");
        var bounds = search["aggs"]!["series"]!["date_histogram"]!["hard_bounds"]!;
        Assert.That((bounds["min"]!.GetValue<string>(), bounds["max"]!.GetValue<string>()), Is.EqualTo(("2026-10-25T09:00:07.0000000Z", "2026-10-25T10:00:06.9990000Z")), "300 buckets of 12 s from its start, never a 301st");
        Assert.That(search["query"]!["bool"]!["filter"]!.ToJsonString(), Does.Contain("\"lte\":\"2026-10-25T10:00:07.0000000Z\""), "the summary reads the reading at its end too");
    }

    [Test]
    public void A_short_window_is_never_cut_finer_than_the_nodes_own_reading_interval()
    {
        var at = DateTime.UtcNow;
        Assert.That(ElasticTelemetryReader.Interval(at, at.AddSeconds(30), 300), Is.EqualTo(5));
        Assert.That(ElasticTelemetryReader.Interval(at, at.AddHours(10), 300), Is.EqualTo(120));
    }
}
