using System.Text.Json.Nodes;
using Windlet.Contracts;
using Windlet.DataReader.Elastic;
using NUnit.Framework;

namespace Windlet.Tests;

[TestFixture]
public class ElasticLogStoreReaderTests
{
    private static readonly DateTime To = new(2026, 11, 1, 12, 0, 0, DateTimeKind.Utc);

    private static LogFilter Filter(TimeSpan? window = null, string[]? services = null, string[]? excluded = null, string? level = null, string? text = null, string? correlationId = null) =>
        new(To - (window ?? TimeSpan.FromHours(24)), To, services ?? [], excluded ?? [], level, text, correlationId);

    [TestCase(1, "1m")]
    [TestCase(2, "30m")]
    [TestCase(24, "30m")]
    public void The_timeline_is_per_minute_under_two_hours(int hours, string bucket)
    {
        var search = ElasticLogStoreReader.SummarySearch(Filter(TimeSpan.FromHours(hours)));
        Assert.That(search["aggs"]!["narrowed"]!["aggs"]!["timeline"]!["date_histogram"]!["fixed_interval"]!.GetValue<string>(), Is.EqualTo(bucket));
    }

    [Test]
    public void The_services_panel_stays_whole_while_the_rest_obeys_the_service_narrowing()
    {
        var search = ElasticLogStoreReader.SummarySearch(Filter(services: ["pricing"], excluded: ["baas-api"]));
        Assert.That(search["query"]!.ToJsonString(), Does.Not.Contain("pricing"));
        Assert.That(search["aggs"]!["services"]!.ToJsonString(), Does.Not.Contain("pricing"));
        var narrowed = search["aggs"]!["narrowed"]!["filter"]!.ToJsonString();
        Assert.That(narrowed, Does.Contain("pricing"));
        Assert.That(narrowed, Does.Contain("must_not"));
        Assert.That(narrowed, Does.Contain("baas-api"));
    }

    [Test]
    public void The_lines_obey_every_filter_newest_first()
    {
        var search = ElasticLogStoreReader.LinesSearch(Filter(services: ["pricing"], excluded: ["baas-api"], level: "Error", text: "boom", correlationId: "a1b2c3d4-order"), 25, null);
        var query = search["query"]!.ToJsonString();
        foreach (var part in new[] { "@timestamp", "pricing", "baas-api", "log.level", "Error", "simple_query_string", "boom", "windlet.correlationId", "a1b2c3d4-order" })
            Assert.That(query, Does.Contain(part));
        Assert.That(search["size"]!.GetValue<int>(), Is.EqualTo(25));
        Assert.That(search["sort"]![0]!["@timestamp"]!.GetValue<string>(), Is.EqualTo("desc"));
        Assert.That(search["search_after"], Is.Null);
    }

    [Test]
    public void The_next_page_continues_after_the_last_line()
    {
        var search = ElasticLogStoreReader.LinesSearch(Filter(), 25, "1761998400000_42");
        Assert.That(search["search_after"]![0]!.GetValue<long>(), Is.EqualTo(1761998400000));
        Assert.That(search["search_after"]![1]!.GetValue<long>(), Is.EqualTo(42));
    }

    [TestCase(true, "asc")]
    [TestCase(false, "desc")]
    public void Time_orders_both_ways_with_its_tie_break_alongside(bool ascending, string direction)
    {
        var sort = ElasticLogStoreReader.LinesSearch(Filter(), 25, null, new LogOrder(LogOrder.Time, ascending))["sort"]!;
        Assert.That(sort[0]!["@timestamp"]!.GetValue<string>(), Is.EqualTo(direction));
        Assert.That(sort[1]!["_seq_no"]!.GetValue<string>(), Is.EqualTo(direction));
    }

    [TestCase("service", "service.name")]
    [TestCase("level", "log.level")]
    [TestCase("correlationId", "windlet.correlationId")]
    [TestCase("errorType", "error.type")]
    [TestCase("logger", "log.logger")]
    public void A_column_orders_by_its_field_with_no_value_last_and_the_newest_first_within_one(string column, string field)
    {
        var sort = ElasticLogStoreReader.LinesSearch(Filter(), 25, null, new LogOrder(column, true))["sort"]!;
        Assert.That(sort[0]![field]!["order"]!.GetValue<string>(), Is.EqualTo("asc"));
        Assert.That(sort[0]![field]!["missing"]!.GetValue<string>(), Is.EqualTo("_last"));
        Assert.That(sort[1]!["@timestamp"]!.GetValue<string>(), Is.EqualTo("desc"));
        Assert.That(sort[2]!["_seq_no"]!.GetValue<string>(), Is.EqualTo("desc"));
    }

    [TestCase("""["ab_c/é",1761998400000,42]""", "ab_c/é")]
    [TestCase("""["",1761998400000,42]""", "")]
    [TestCase("""[null,1761998400000,42]""", null)]
    public void A_page_on_a_column_continues_from_what_the_last_line_held(string sortValues, string? held)
    {
        var page = ElasticLogStoreReader.ParseLines(Answer("""{"hits":{"hits":[{"_source":{"message":"m"},"sort":SORT}]}}""".Replace("SORT", sortValues)), 1, new LogOrder("logger", false));
        Assert.That(page.After, Does.StartWith("1761998400000_42_logger-d_"));
        var search = ElasticLogStoreReader.LinesSearch(Filter(), 1, page.After, new LogOrder("logger", false));
        var after = search["search_after"]!.AsArray();
        Assert.That(after[0]?.GetValue<string>(), Is.EqualTo(held));
        Assert.That(after[1]!.GetValue<long>(), Is.EqualTo(1761998400000));
        Assert.That(after[2]!.GetValue<long>(), Is.EqualTo(42));
    }

    [Test]
    public void A_page_oldest_first_names_its_order_and_continues_from_the_time()
    {
        var page = ElasticLogStoreReader.ParseLines(Answer("""{"hits":{"hits":[{"_source":{"message":"m"},"sort":[1761998400000,42]}]}}"""), 1, new LogOrder(LogOrder.Time, true));
        Assert.That(page.After, Is.EqualTo("1761998400000_42_at-a"));
        var after = ElasticLogStoreReader.LinesSearch(Filter(), 1, page.After, new LogOrder(LogOrder.Time, true))["search_after"]!.AsArray();
        Assert.That(after.Select(v => v!.GetValue<long>()), Is.EqualTo(new[] { 1761998400000, 42 }));
    }

    private static JsonObject Answer(string json) => JsonNode.Parse(json)!.AsObject();

    [Test]
    public void A_critical_line_is_an_error_to_every_count_and_to_the_level_filter()
    {
        var summary = ElasticLogStoreReader.ParseSummary(Answer("""
            {"aggregations":{"services":{"buckets":[]},"narrowed":{"doc_count":3,
              "levels":{"buckets":[{"key":"Error","doc_count":2},{"key":"Critical","doc_count":1}]},"timeline":{"buckets":[]}}}}
            """), Filter());
        Assert.That(summary.Lines, Is.EqualTo(3));
        Assert.That(summary.Errors, Is.EqualTo(3));
        Assert.That(ElasticLogStoreReader.SummarySearch(Filter()).ToJsonString(), Does.Contain("Critical"), "the timeline's errors");
        Assert.That(ElasticLogStoreReader.LinesSearch(Filter(level: "Error"), 50, null).ToJsonString(), Does.Contain("Critical"));
        Assert.That(ElasticLogStoreReader.LinesSearch(Filter(level: "Warning"), 50, null).ToJsonString(), Does.Not.Contain("Critical"));
    }

    [Test]
    public void Lines_of_one_millisecond_page_by_what_a_merge_never_renumbers()
    {
        Assert.That(ElasticLogStoreReader.LinesSearch(Filter(), 50, null)["sort"]![1]!["_seq_no"]!.GetValue<string>(), Is.EqualTo("desc"));
    }

    [Test]
    public void An_image_tag_the_store_holds_as_a_list_still_names_the_build()
    {
        var line = ElasticLogStoreReader.ParseLines(Answer("""
            {"hits":{"hits":[{"_source":{"@timestamp":"2026-11-01T12:00:00Z","message":"m","container":{"image":{"name":"ghcr.io/a/b","tag":["abc123"]}}},"sort":[1,2]}]}}
            """), 50).Lines.Single();
        Assert.That(line.Image, Is.EqualTo("ghcr.io/a/b:abc123"));
    }

    [Test]
    public void A_summary_counts_lines_and_errors_from_the_narrowed_levels()
    {
        var summary = ElasticLogStoreReader.ParseSummary(Answer("""
            {"aggregations":{
              "services":{"buckets":[{"key":"pricing","doc_count":9},{"key":"baas-api","doc_count":4}]},
              "narrowed":{"doc_count":9,
                "levels":{"buckets":[{"key":"Information","doc_count":7},{"key":"Error","doc_count":2}]},
                "timeline":{"buckets":[{"key":1761998400000,"doc_count":9,"errors":{"doc_count":2}}]}}}}
            """), Filter());
        Assert.That(summary.Lines, Is.EqualTo(9));
        Assert.That(summary.Errors, Is.EqualTo(2));
        Assert.That(summary.Services.Select(s => s.Name), Is.EqualTo(new[] { "pricing", "baas-api" }));
        Assert.That(summary.Bucket, Is.EqualTo("30m"));
        Assert.That(summary.Timeline.Single().At, Is.EqualTo(DateTimeOffset.FromUnixTimeMilliseconds(1761998400000).UtcDateTime));
        Assert.That(summary.Timeline.Single().Errors, Is.EqualTo(2));
    }

    [Test]
    public void A_stream_not_made_yet_is_an_empty_answer()
    {
        var summary = ElasticLogStoreReader.ParseSummary(null, Filter());
        Assert.That(summary.Lines, Is.Zero);
        Assert.That(summary.Timeline, Is.Empty);
        Assert.That(ElasticLogStoreReader.ParseLines(null, 50).Lines, Is.Empty);
    }

    private const string FullLine = """
        {"_source":{"@timestamp":"2026-11-01T12:04:56.806670900Z","message":"it failed",
          "service":{"name":"pricing","namespace":"windlet"},"log":{"level":"Error","logger":"Adapter.Worker"},
          "windlet":{"correlationId":"a1b2c3d4-order","commandType":"FetchPriceHistory"},
          "error":{"type":"System.Exception","message":"boom","stack_trace":"at X"},
          "kubernetes":{"pod":{"name":"pricing-1"},"node":{"name":"node-1"}},
          "container":{"image":{"name":"ghcr.io/x/pricing","tag":"abc"}}},
         "sort":[1761998400000,42]}
        """;

    [Test]
    public void A_line_reads_its_ecs_fields()
    {
        var line = ElasticLogStoreReader.ParseLines(Answer("""{"hits":{"hits":[""" + FullLine + """]}}"""), 50).Lines.Single();
        Assert.That(line.At.Kind, Is.EqualTo(DateTimeKind.Utc));
        Assert.That(line.At.Hour, Is.EqualTo(12));
        Assert.That(line.Service, Is.EqualTo("pricing"));
        Assert.That(line.Level, Is.EqualTo("Error"));
        Assert.That(line.Logger, Is.EqualTo("Adapter.Worker"));
        Assert.That(line.CorrelationId, Is.EqualTo("a1b2c3d4-order"));
        Assert.That(line.CommandType, Is.EqualTo("FetchPriceHistory"));
        Assert.That(line.ErrorType, Is.EqualTo("System.Exception"));
        Assert.That(line.ErrorMessage, Is.EqualTo("boom"));
        Assert.That(line.StackTrace, Is.EqualTo("at X"));
        Assert.That(line.Pod, Is.EqualTo("pricing-1"));
        Assert.That(line.Node, Is.EqualTo("node-1"));
        Assert.That(line.Image, Is.EqualTo("ghcr.io/x/pricing:abc"));
    }

    [Test]
    public void A_line_without_the_optional_fields_reads_as_nulls()
    {
        var line = ElasticLogStoreReader.ParseLines(Answer("""{"hits":{"hits":[{"_source":{"@timestamp":"2026-11-01T12:00:00Z","message":"m"},"sort":[1,2]}]}}"""), 50).Lines.Single();
        Assert.That(line.Service, Is.EqualTo("unknown"));
        Assert.That(line.CorrelationId, Is.Null);
        Assert.That(line.StackTrace, Is.Null);
        Assert.That(line.Image, Is.Null);
    }

    [Test]
    public void A_full_page_offers_the_next_and_a_short_one_does_not()
    {
        var answer = """{"hits":{"hits":[""" + FullLine + """]}}""";
        Assert.That(ElasticLogStoreReader.ParseLines(Answer(answer), 1).After, Is.EqualTo("1761998400000_42"));
        Assert.That(ElasticLogStoreReader.ParseLines(Answer(answer), 2).After, Is.Null);
    }
}
