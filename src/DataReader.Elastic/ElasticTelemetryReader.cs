using System.Globalization;
using System.Text.Json.Nodes;
using Elastic.Clients.Elasticsearch;
using Elastic.Transport;
using Microsoft.Extensions.Logging;
using Windlet.Contracts;
using Windlet.Contracts.Model;

namespace Windlet.DataReader.Elastic;

/// <summary>
/// The jobs' logs and the devices' readings over time, in Windlet.Telemetry's data streams on the telemetry store (its README,
/// "What it keeps"): a chunk under <c>order:seq</c> with <c>tenantId order seq stream text droppedBytes last @timestamp</c>, a
/// device's sample with <c>nodeId device utilisationPct memoryUsedBytes memoryTotalBytes powerW temperatureC energyJ
/// @timestamp</c>. Logs are read by the account that ordered the job and the order together, never the order alone. A stream
/// not made yet (a 404) is an honest empty answer.
/// </summary>
public sealed class ElasticTelemetryReader(AppSettings settings, ILogger<ElasticTelemetryReader> logger) : ITelemetryReader
{
    /// <summary>The shortest interval of a series: a node reads its devices every 5 seconds.</summary>
    public const int ShortestInterval = 5;

    private ElasticsearchClient? _client;
    private ElasticsearchClient Client => _client ??= ElasticAccountStore.CreateTelemetry(settings);

    /// <summary>Over a client the caller made: the tests' over a fake Elasticsearch.</summary>
    internal ElasticTelemetryReader(AppSettings settings, ILogger<ElasticTelemetryReader> logger, ElasticsearchClient client) : this(settings, logger) => _client = client;

    /// <summary>
    /// The search for a page of an order's logs: its hits narrowed by <c>post_filter</c>, so the figures are the whole run's, and
    /// collapsed on <c>seq</c>, since a chunk sent again across the stream's daily rollover is kept in both indices.
    /// </summary>
    internal static JsonObject LogsSearch(string tenantId, string order, long after, bool fromEnd, int limit)
    {
        var search = new JsonObject
        {
            ["size"] = limit,
            ["track_total_hits"] = false,
            ["sort"] = new JsonArray(new JsonObject { ["seq"] = fromEnd ? "desc" : "asc" }),
            ["collapse"] = new JsonObject { ["field"] = "seq" },
            ["query"] = new JsonObject
            {
                ["bool"] = new JsonObject
                {
                    ["filter"] = new JsonArray(new JsonObject { ["term"] = new JsonObject { ["tenantId"] = tenantId } }, new JsonObject { ["term"] = new JsonObject { ["order"] = order } })
                }
            },
            ["aggs"] = new JsonObject
            {
                ["dropped"] = new JsonObject { ["max"] = new JsonObject { ["field"] = "droppedBytes" } },
                ["last"] = new JsonObject { ["filter"] = new JsonObject { ["term"] = new JsonObject { ["last"] = true } } }
            }
        };
        if (!fromEnd) search["post_filter"] = new JsonObject { ["range"] = new JsonObject { ["seq"] = new JsonObject { ["gt"] = after } } };
        return search;
    }

    public Task<(bool Success, LogsPage Page)> TryGetLogsAsync(string tenantId, string order, long after, bool fromEnd, int limit) =>
        PageAsync(settings.LogsStream, "logs", tenantId, order, after, fromEnd, limit);

    public Task<(bool Success, LogsPage Page)> TryGetTrainingAsync(string tenantId, string order, long after, int limit) =>
        PageAsync(settings.TrainingStream, "training", tenantId, order, after, false, limit);

    private async Task<(bool Success, LogsPage Page)> PageAsync(string stream, string what, string tenantId, string order, long after, bool fromEnd, int limit)
    {
        var empty = new LogsPage([], false, 0);
        var (read, answer) = await SearchAsync(stream, LogsSearch(tenantId, order, after, fromEnd, limit), what);
        if (!read) return (false, empty);
        if (answer is null) return (true, empty);
        var lines = new List<LogChunk>();
        foreach (var hit in answer["hits"]?["hits"]?.AsArray() ?? [])
        {
            if (hit?["_source"] is not JsonObject source) continue;
            lines.Add(new LogChunk(
                source["seq"]?.GetValue<long>() ?? 0,
                source["stream"]?.GetValue<string>() ?? "out",
                DateTime.Parse(source["@timestamp"]?.GetValue<string>() ?? "1970-01-01T00:00:00Z", CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal),
                source["text"]?.GetValue<string>() ?? string.Empty,
                source["droppedBytes"]?.GetValue<long>() ?? 0,
                source["last"]?.GetValue<bool>() ?? false));
        }
        if (fromEnd) lines.Reverse();
        var dropped = Number(answer["aggregations"]?["dropped"]?["value"]) is { } d ? (long)d : 0;
        var last = answer["aggregations"]?["last"]?["doc_count"]?.GetValue<long>() > 0;
        return (true, new LogsPage(lines, last, dropped));
    }

    /// <summary>The interval of a window's series: its length over the points, never under <see cref="ShortestInterval"/>.</summary>
    public static int Interval(DateTime from, DateTime to, int points) =>
        Math.Max(ShortestInterval, (int)Math.Ceiling(Math.Max(0, (to - from).TotalSeconds) / Math.Max(1, points)));

    /// <summary>
    /// The search of a device's window: the series' buckets start at <paramref name="from"/> (the histogram's offset) and end
    /// before <paramref name="points"/> intervals from it (its hard bounds), so a window is never cut into more than its points,
    /// while the summary reads every reading of the window.
    /// </summary>
    internal static JsonObject ReadingsSearch(string nodeId, string device, DateTime from, DateTime to, int interval, int points) => new()
    {
        ["size"] = 0,
        ["track_total_hits"] = true,
        ["query"] = new JsonObject
        {
            ["bool"] = new JsonObject
            {
                ["filter"] = new JsonArray(
                    new JsonObject { ["term"] = new JsonObject { ["nodeId"] = nodeId } },
                    new JsonObject { ["term"] = new JsonObject { ["device"] = device } },
                    new JsonObject { ["range"] = new JsonObject { ["@timestamp"] = new JsonObject { ["gte"] = from.ToUniversalTime().ToString("O"), ["lte"] = to.ToUniversalTime().ToString("O") } } })
            }
        },
        ["aggs"] = new JsonObject
        {
            ["utilisation"] = new JsonObject { ["stats"] = new JsonObject { ["field"] = "utilisationPct" } },
            ["memory"] = new JsonObject { ["stats"] = new JsonObject { ["field"] = "memoryUsedBytes" } },
            ["total"] = new JsonObject { ["max"] = new JsonObject { ["field"] = "memoryTotalBytes" } },
            ["power"] = new JsonObject { ["stats"] = new JsonObject { ["field"] = "powerW" } },
            ["temperature"] = new JsonObject { ["max"] = new JsonObject { ["field"] = "temperatureC" } },
            ["energy"] = new JsonObject { ["stats"] = new JsonObject { ["field"] = "energyJ" } },
            ["series"] = new JsonObject
            {
                ["date_histogram"] = new JsonObject { ["field"] = "@timestamp", ["fixed_interval"] = $"{interval}s", ["offset"] = $"{new DateTimeOffset(from.ToUniversalTime()).ToUnixTimeMilliseconds() % (interval * 1000L)}ms", ["min_doc_count"] = 1,
                    ["hard_bounds"] = new JsonObject { ["min"] = from.ToUniversalTime().ToString("O"), ["max"] = from.ToUniversalTime().AddSeconds((double)interval * Math.Max(1, points)).AddMilliseconds(-1).ToString("O") } },
                ["aggs"] = new JsonObject
                {
                    ["utilisation"] = new JsonObject { ["avg"] = new JsonObject { ["field"] = "utilisationPct" } },
                    ["memory"] = new JsonObject { ["avg"] = new JsonObject { ["field"] = "memoryUsedBytes" } },
                    ["power"] = new JsonObject { ["avg"] = new JsonObject { ["field"] = "powerW" } },
                    ["temperature"] = new JsonObject { ["max"] = new JsonObject { ["field"] = "temperatureC" } }
                }
            }
        }
    };

    public async Task<(bool Success, DeviceReadings? Readings)> TryGetDeviceReadingsAsync(string nodeId, string device, DateTime from, DateTime to, int points)
    {
        var interval = Interval(from, to, points);
        var (read, answer) = await SearchAsync(settings.ReadingsHistoryStream, ReadingsSearch(nodeId, device, from, to, interval, points), "readings history");
        if (!read) return (false, null);
        var none = new Spread(null, null);
        if (answer is null) return (true, new DeviceReadings(0, none, none, null, none, null, null, interval, []));
        var aggs = answer["aggregations"];
        Spread SpreadOf(string name) => new(Number(aggs?[name]?["avg"]), Number(aggs?[name]?["max"]));
        var energy = aggs?["energy"];
        double? used = energy?["count"]?.GetValue<long>() >= 2 && Number(energy["max"]) is { } max && Number(energy["min"]) is { } min ? max - min : null;
        var series = new List<DevicePoint>();
        foreach (var bucket in aggs?["series"]?["buckets"]?.AsArray() ?? [])
        {
            if (bucket is null) continue;
            series.Add(new DevicePoint(DateTimeOffset.FromUnixTimeMilliseconds(bucket["key"]!.GetValue<long>()).UtcDateTime,
                Number(bucket["utilisation"]?["value"]), Number(bucket["memory"]?["value"]), Number(bucket["power"]?["value"]), Number(bucket["temperature"]?["value"])));
        }
        return (true, new DeviceReadings(answer["hits"]?["total"]?["value"]?.GetValue<long>() ?? 0, SpreadOf("utilisation"), SpreadOf("memory"),
            Number(aggs?["total"]?["value"]), SpreadOf("power"), Number(aggs?["temperature"]?["value"]), used, interval, series));
    }

    /// <summary>The newest use of each of the account's keys.</summary>
    internal static JsonObject KeyUsesSearch(string tenantId, IReadOnlyCollection<string> keyIds) => new()
    {
        ["size"] = 0,
        ["query"] = new JsonObject
        {
            ["bool"] = new JsonObject
            {
                ["filter"] = new JsonArray(
                    new JsonObject { ["term"] = new JsonObject { ["tenantId"] = tenantId } },
                    new JsonObject { ["terms"] = new JsonObject { ["keyId"] = new JsonArray(keyIds.Select(id => (JsonNode)JsonValue.Create(id)).ToArray()) } })
            }
        },
        ["aggs"] = new JsonObject
        {
            ["keys"] = new JsonObject
            {
                ["terms"] = new JsonObject { ["field"] = "keyId", ["size"] = keyIds.Count },
                ["aggs"] = new JsonObject { ["last"] = new JsonObject { ["max"] = new JsonObject { ["field"] = "@timestamp" } } }
            }
        }
    };

    public async Task<(bool Success, IReadOnlyDictionary<string, DateTime> Uses)> TryGetKeyUsesAsync(string tenantId, IReadOnlyCollection<string> keyIds, CancellationToken cancellationToken)
    {
        var uses = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        if (keyIds.Count == 0) return (true, uses);
        var (read, answer) = await SearchAsync(settings.KeyUsesStream, KeyUsesSearch(tenantId, keyIds), "agent keys' uses", cancellationToken);
        if (!read) return (false, uses);
        foreach (var bucket in answer?["aggregations"]?["keys"]?["buckets"]?.AsArray() ?? [])
            if (bucket?["key"]?.GetValue<string>() is { } key && Number(bucket["last"]?["value"]) is { } last)
                uses[key] = DateTimeOffset.FromUnixTimeMilliseconds((long)last).UtcDateTime;
        return (true, uses);
    }

    private static double? Number(JsonNode? node) => node is JsonValue v && v.TryGetValue<double>(out var d) ? d : null;

    /// <summary>One search of a stream: its answer, null when the stream is not made yet; false when the store did not answer.</summary>
    private async Task<(bool Success, JsonObject? Answer)> SearchAsync(string stream, JsonObject search, string what, CancellationToken cancellationToken = default)
    {
        try
        {
            var response = await Client.Transport.RequestAsync<StringResponse>(global::Elastic.Transport.HttpMethod.POST, $"/{stream}/_search",
                PostData.String(search.ToJsonString()), cancellationToken: cancellationToken);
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
