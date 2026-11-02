using System.Buffers.Text;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Windlet.Contracts;
using Windlet.Contracts.Model;
using Elastic.Clients.Elasticsearch;
using Elastic.Transport;
using Microsoft.Extensions.Logging;

namespace Windlet.DataReader.Elastic;

/// <summary>
/// This platform's data stream on the telemetry store, read with a user that can read nothing else. The collector writes it
/// (DotQuant.Iac, upcloud/telemetry/base/logs); the fields are ECS. The store presents a private CA, which the IaC mounts at
/// <see cref="AppSettings.LogStoreCaPath"/>: see <see cref="LogStoreTrust"/>. A plain http link, the testbed's, has no TLS to judge.
/// </summary>
public sealed class ElasticLogStoreReader(AppSettings settings, ILogger<ElasticLogStoreReader> logger) : ILogStoreReader
{
    private const string CorrelationField = "windlet.correlationId";
    private const string ErrorLevel = "Error";
    private const string NoValue = "n";
    private static readonly string[] ErrorLevels = [ErrorLevel, "Critical"];
    private static readonly Dictionary<string, string> SortFields = new()
    {
        ["service"] = "service.name",
        ["level"] = "log.level",
        ["correlationId"] = CorrelationField,
        ["errorType"] = "error.type",
        ["logger"] = "log.logger"
    };
    private static readonly TimeSpan MinuteBucketsUnder = TimeSpan.FromHours(2);

    private ElasticsearchClient? _client;
    private ElasticsearchClient Client => _client ??= CreateClient();

    private ElasticsearchClient CreateClient()
    {
        var trust = new LogStoreTrust(settings.LogStoreCaPath, logger, TimeProvider.System);
        var config = new ElasticsearchClientSettings(new Uri(settings.LogStore_Link))
            .ServerCertificateValidationCallback((_, certificate, _, errors) => trust.Accepts(certificate, errors));
        if (!string.IsNullOrEmpty(settings.LogStoreUsername))
            config = config.Authentication(new BasicAuthentication(settings.LogStoreUsername, settings.LogStorePassword));
        return new ElasticsearchClient(config);
    }

    /// <summary>Lines per minute under two hours, per thirty minutes above.</summary>
    internal static string BucketOf(DateTime from, DateTime to) => to - from < MinuteBucketsUnder ? "1m" : "30m";

    /// <summary>What every read shares: the window, level, text and correlation id. The services narrow separately.</summary>
    private static JsonArray SharedFilters(LogFilter filter)
    {
        var filters = new JsonArray(new JsonObject
        {
            ["range"] = new JsonObject
            {
                ["@timestamp"] = new JsonObject { ["gte"] = filter.From.ToString("O", CultureInfo.InvariantCulture), ["lte"] = filter.To.ToString("O", CultureInfo.InvariantCulture) }
            }
        });
        if (!string.IsNullOrEmpty(filter.Level))
            filters.Add(filter.Level == ErrorLevel
                ? new JsonObject { ["terms"] = new JsonObject { ["log.level"] = Strings(ErrorLevels) } }
                : new JsonObject { ["term"] = new JsonObject { ["log.level"] = filter.Level } });
        if (!string.IsNullOrEmpty(filter.CorrelationId))
            filters.Add(new JsonObject { ["term"] = new JsonObject { [CorrelationField] = filter.CorrelationId } });
        if (!string.IsNullOrEmpty(filter.Text))
            filters.Add(new JsonObject
            {
                // Refuses nothing: whatever a person types is searched, never parsed into an error.
                ["simple_query_string"] = new JsonObject
                {
                    ["query"] = filter.Text,
                    ["fields"] = new JsonArray("message", "error.message", "error.type", "log.logger"),
                    ["default_operator"] = "and"
                }
            });
        return filters;
    }

    private static JsonObject ServicesFilter(LogFilter filter)
    {
        var services = new JsonObject();
        if (filter.Services.Count > 0)
            services["filter"] = new JsonArray(new JsonObject { ["terms"] = new JsonObject { ["service.name"] = Strings(filter.Services) } });
        if (filter.ExcludedServices.Count > 0)
            services["must_not"] = new JsonArray(new JsonObject { ["terms"] = new JsonObject { ["service.name"] = Strings(filter.ExcludedServices) } });
        return new JsonObject { ["bool"] = services };
    }

    private static JsonArray Strings(IEnumerable<string> values)
    {
        var array = new JsonArray();
        foreach (var value in values) array.Add(value);
        return array;
    }

    /// <summary>The counts of a window. The services' panel stays whole while the rest obeys the service narrowing.</summary>
    internal static JsonObject SummarySearch(LogFilter filter) => new()
    {
        ["size"] = 0,
        ["track_total_hits"] = false,
        ["query"] = new JsonObject { ["bool"] = new JsonObject { ["filter"] = SharedFilters(filter) } },
        ["aggs"] = new JsonObject
        {
            ["services"] = new JsonObject { ["terms"] = new JsonObject { ["field"] = "service.name", ["size"] = 100 } },
            ["narrowed"] = new JsonObject
            {
                ["filter"] = ServicesFilter(filter),
                ["aggs"] = new JsonObject
                {
                    ["levels"] = new JsonObject { ["terms"] = new JsonObject { ["field"] = "log.level", ["size"] = 10 } },
                    ["timeline"] = new JsonObject
                    {
                        ["date_histogram"] = new JsonObject
                        {
                            ["field"] = "@timestamp",
                            ["fixed_interval"] = BucketOf(filter.From, filter.To),
                            ["min_doc_count"] = 0,
                            ["extended_bounds"] = new JsonObject
                            {
                                ["min"] = filter.From.ToString("O", CultureInfo.InvariantCulture),
                                ["max"] = filter.To.ToString("O", CultureInfo.InvariantCulture)
                            }
                        },
                        ["aggs"] = new JsonObject
                        {
                            ["errors"] = new JsonObject { ["filter"] = new JsonObject { ["terms"] = new JsonObject { ["log.level"] = Strings(ErrorLevels) } } }
                        }
                    }
                }
            }
        }
    };

    /// <summary>
    /// A page of lines, newest first unless an order says otherwise. The page after this one continues from the last line's sort
    /// values; lines of one millisecond go by their sequence number, which a merge never renumbers as it does `_doc`.
    /// </summary>
    internal static JsonObject LinesSearch(LogFilter filter, int limit, string? after, LogOrder? order = null)
    {
        var filters = SharedFilters(filter);
        filters.Add(ServicesFilter(filter));
        var search = new JsonObject
        {
            ["size"] = limit,
            ["track_total_hits"] = false,
            ["query"] = new JsonObject { ["bool"] = new JsonObject { ["filter"] = filters } },
            ["sort"] = SortOf(order ?? LogOrder.NewestFirst)
        };
        if (after is not null)
            search["search_after"] = SearchAfter(after);
        return search;
    }

    private static JsonArray SortOf(LogOrder order)
    {
        var direction = order.Ascending ? "asc" : "desc";
        if (order.Column == LogOrder.Time)
            return new JsonArray(new JsonObject { ["@timestamp"] = direction }, new JsonObject { ["_seq_no"] = direction });
        // A line with no value comes last in both directions, and within one value the newest comes first.
        return new JsonArray(
            new JsonObject { [SortFields[order.Column]] = new JsonObject { ["order"] = direction, ["missing"] = "_last" } },
            new JsonObject { ["@timestamp"] = "desc" },
            new JsonObject { ["_seq_no"] = "desc" });
    }

    /// <summary>`at_seq` newest first, `at_seq_tag` oldest first, `at_seq_tag_nothing` or `at_seq_tag_value` on a column: see <see cref="CursorOf"/>.</summary>
    private static JsonArray SearchAfter(string after)
    {
        var parts = after.Split('_', 4);
        var at = long.Parse(parts[0], CultureInfo.InvariantCulture);
        var seq = long.Parse(parts[1], CultureInfo.InvariantCulture);
        if (parts.Length < 4) return new JsonArray(at, seq);
        JsonNode? value = parts[3] == NoValue ? null : Encoding.UTF8.GetString(Base64Url.DecodeFromChars(parts[3].AsSpan(1)));
        return new JsonArray(value, at, seq);
    }

    /// <summary>A column's value may hold anything, so it travels encoded; a line with no value says so, and "" is still a value.</summary>
    private static string? CursorOf(JsonArray? sort, LogOrder order) => sort switch
    {
        [{ } at, { } seq] => order == LogOrder.NewestFirst ? $"{Number(at)}_{Number(seq)}" : $"{Number(at)}_{Number(seq)}_{order.CursorTag}",
        [var value, { } at, { } seq] => $"{Number(at)}_{Number(seq)}_{order.CursorTag}_{(value is null ? NoValue : "v" + Base64Url.EncodeToString(Encoding.UTF8.GetBytes(value.GetValue<string>())))}",
        _ => null
    };

    private static string Number(JsonNode node) => node.GetValue<long>().ToString(CultureInfo.InvariantCulture);

    internal static LogSummary ParseSummary(JsonObject? answer, LogFilter filter)
    {
        var bucket = BucketOf(filter.From, filter.To);
        var aggregations = answer?["aggregations"];
        var narrowed = aggregations?["narrowed"];
        var services = Counts(aggregations?["services"]);
        var levels = Counts(narrowed?["levels"]);
        var timeline = new List<LogBucket>();
        foreach (var point in narrowed?["timeline"]?["buckets"]?.AsArray() ?? [])
        {
            if (point is null) continue;
            timeline.Add(new LogBucket(
                DateTimeOffset.FromUnixTimeMilliseconds(point["key"]?.GetValue<long>() ?? 0).UtcDateTime,
                point["doc_count"]?.GetValue<long>() ?? 0,
                point["errors"]?["doc_count"]?.GetValue<long>() ?? 0));
        }
        return new LogSummary(levels.Sum(l => l.Count), levels.Where(l => ErrorLevels.Contains(l.Name)).Sum(l => l.Count), services, levels, bucket, timeline);
    }

    private static List<LogCount> Counts(JsonNode? aggregation)
    {
        var counts = new List<LogCount>();
        foreach (var bucket in aggregation?["buckets"]?.AsArray() ?? [])
            if (bucket?["key"]?.GetValue<string>() is { } name)
                counts.Add(new LogCount(name, bucket["doc_count"]?.GetValue<long>() ?? 0));
        return counts;
    }

    internal static LogLinesPage ParseLines(JsonObject? answer, int limit, LogOrder? order = null)
    {
        var lines = new List<LogLine>();
        JsonArray? lastSort = null;
        foreach (var hit in answer?["hits"]?["hits"]?.AsArray() ?? [])
        {
            if (hit?["_source"] is not JsonObject source) continue;
            lastSort = hit["sort"] as JsonArray;
            var image = Text(source, "container", "image", "name");
            var tag = Text(source, "container", "image", "tag");
            lines.Add(new LogLine(
                DateTime.Parse(Text(source, "@timestamp") ?? "1970-01-01T00:00:00Z", CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal),
                Text(source, "service", "name") ?? "unknown",
                Text(source, "log", "level") ?? "unknown",
                Text(source, "windlet", "correlationId"),
                Text(source, "windlet", "commandType"),
                Text(source, "message") ?? string.Empty,
                Text(source, "error", "type"),
                Text(source, "error", "message"),
                Text(source, "error", "stack_trace"),
                Text(source, "log", "logger"),
                Text(source, "kubernetes", "pod", "name"),
                Text(source, "kubernetes", "node", "name"),
                image is null ? null : tag is null ? image : $"{image}:{tag}"));
        }
        // A full page says there may be more; the next read answers with an empty page when there was not.
        return new LogLinesPage(lines, lines.Count == limit ? CursorOf(lastSort, order ?? LogOrder.NewestFirst) : null);
    }

    private static string? Text(JsonObject source, params string[] path)
    {
        JsonNode? node = source;
        foreach (var part in path) node = (node as JsonObject)?[part];
        if (node is JsonArray { Count: > 0 } many) node = many[0];
        return node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
    }

    public async Task<(bool Success, LogSummary Summary)> TryGetSummaryAsync(LogFilter filter)
    {
        var (read, answer) = await SearchAsync(SummarySearch(filter), "log summary");
        return (read, ParseSummary(read ? answer : null, filter));
    }

    public async Task<(bool Success, LogLinesPage Page)> TryListLinesAsync(LogFilter filter, LogOrder order, int limit, string? after)
    {
        var (read, answer) = await SearchAsync(LinesSearch(filter, limit, after, order), "log lines");
        return (read, ParseLines(read ? answer : null, limit, order));
    }

    private async Task<(bool Success, JsonObject? Answer)> SearchAsync(JsonObject search, string what)
    {
        try
        {
            var response = await Client.Transport.RequestAsync<StringResponse>(global::Elastic.Transport.HttpMethod.POST, $"/{settings.LogStream}/_search",
                PostData.String(search.ToJsonString()));
            var status = response.ApiCallDetails.HttpStatusCode;
            if (status == 404) return (true, null);
            if (status != 200)
            {
                logger.LogError("The {What} search failed: {Status}", what, status);
                return (false, null);
            }
            return (true, JsonNode.Parse(response.Body) as JsonObject);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The {What} search failed", what);
            return (false, null);
        }
    }
}
