using Windlet.Contracts;
using Windlet.Contracts.Model;
using Windlet.Contracts.Model.Platform;
using Windlet.Services.Platform;
using Windlet.Services.Storage;

namespace Windlet.Services.Queries;

/// <summary>
/// One job of the account, beyond its facts: what it wrote and what it did with its device, read from Windlet.Telemetry's
/// streams. Both answer ORDER_NOT_FOUND for an order of another account, as for one that does not exist, and neither names the
/// node or the device that ran it (the job's own output may: it is the account's own).
/// </summary>
public static class JobQueries
{
    /// <summary>How often a follow looks again for lines while it waits.</summary>
    public static TimeSpan FollowEvery { get; set; } = TimeSpan.FromSeconds(1);

    private const string LineSchema = """
        { "type": "object", "required": ["seq", "stream", "at", "text"], "properties": {
          "seq": { "type": "integer" }, "stream": { "type": "string", "enum": ["out", "err"] }, "at": { "type": "string", "format": "date-time" }, "text": { "type": "string" } } }
        """;

    private const string SpreadSchema = """{ "type": "object", "properties": { "avg": { "type": ["number", "null"] }, "max": { "type": ["number", "null"] } } }""";

    private static QueryResult Unreadable(string what) => QueryResult.Unavailable("UNAVAILABLE", $"The {what} could not be read; try again in a moment.");

    private static QueryResult NotFound(string order) => QueryResult.Missing("ORDER_NOT_FOUND", $"No order {order} on this account. get-orders lists them.");

    public static void RegisterWith(QueryEndpoint endpoint, IMarketStore market, ITelemetryReader telemetry, IDataReader reader, AppSettings settings)
    {
        endpoint.Register(new QueryRegistration(
            Schema: "get-job-logs",
            Version: "1.0",
            Description: $"What an order's job wrote to its standard output and error, each piece kept {settings.LogsDays} days at least from when it was written, its windlet-training/1 lines kept longer by get-job-training, in pieces numbered from 0 (seq). A job writes nothing before it starts: while the order waits for a node, and while its node gets the image and the inputs ready, which can take many minutes, the answer is empty; get-orders' started_at is null until it starts. Parameters: order (its id); after, the seq of the last line read, for the lines after it (next in the answer is the one to send); from=end for the last lines instead (a tail); limit, at most 2000 (default 500); wait_seconds, up to 25, to follow: the answer is held until lines after `after` land or the logs are complete. complete is true once the job's last line has landed, or the order ended past the time its node may still send, and this page reaches the end: a tail, or a page short of its limit (a full page may have more after it); dropped_bytes is what the node dropped past the run's bound; kept_until is when the first lines may be let go (the rest follow, each its days after it was written), null before the order is placed; let_go is true once an order that started ended more than {settings.LogsDays} days ago (one that never started wrote nothing, and stays false), so every line it wrote is past its days: an empty answer then means its lines were let go, not that it wrote none (Windlet.Ui#273), and get-job-training may still hold its training lines. As its node sends them, the account's event stream tells each report's new lines as OrderLogs telemetry (no id, data.order this order, its lines as here, each seq once; and on a stream filtered to the order's correlationId), so a page follows them with no wait_seconds and reads here only what it missed while its stream was away, or what an OrderLogs with missed_through (the highest seq it missed, told a stream too far behind instead of the lines) or a seq past the last held says it missed.",
            ParametersSchema: $$"""
                {
                  "description": "An order's job's logs, a page at a time.",
                  "parameters": {
                    "type": "object",
                    "required": ["order"],
                    "properties": {
                      "order": { "type": "string", "maxLength": 64 },
                      "after": { "type": "integer", "minimum": -1, "description": "The seq of the last line read; -1 (the default) for the first" },
                      "from": { "type": "string", "enum": ["start", "end"] },
                      "limit": { "type": "integer", "minimum": 1, "maximum": 2000 },
                      "wait_seconds": { "type": "integer", "minimum": 0, "maximum": 25 }
                    },
                    "additionalProperties": false
                  },
                  "response": {
                    "type": "object",
                    "required": ["order", "lines", "next", "complete", "dropped_bytes"],
                    "properties": {
                      "order": { "type": "string" },
                      "lines": { "type": "array", "items": {{LineSchema}} },
                      "next": { "type": "integer", "description": "Send as after for the lines that follow" },
                      "complete": { "type": "boolean" },
                      "dropped_bytes": { "type": "integer" },
                      "kept_until": { "type": ["string", "null"], "format": "date-time" },
                      "let_go": { "type": "boolean", "description": "Every line it wrote is past its days: an empty answer means they were let go" }
                    }
                  }
                }
                """,
            Execute: async (tenant, p) =>
            {
                var id = QueryParameters.Get(p, "order");
                if (id is null) return QueryResult.Error("INVALID_PARAMETER", "order is required: the order's id (get-orders lists them).");
                var after = QueryParameters.GetLong(p, "after", -1);
                var fromEnd = QueryParameters.Get(p, "from") == "end";
                var limit = QueryParameters.GetInt(p, "limit", 500);
                var until = DateTime.UtcNow.AddSeconds(QueryParameters.GetInt(p, "wait_seconds", 0));
                while (true)
                {
                    var (read, order) = await market.TryGetOrderAsync(id);
                    if (!read) return Unreadable("order");
                    if (order is null || !string.Equals(order.AccountId, tenant, StringComparison.Ordinal)) return NotFound(id);
                    var (logsRead, page) = await telemetry.TryGetLogsAsync(tenant, order.Id, after, fromEnd, limit);
                    if (!logsRead) return Unreadable("logs");
                    var now = DateTime.UtcNow;
                    var complete = (page.LastLanded || order.EndedAt is { } ended && now - ended > MarketCommands.LogsAfterEnd) && (fromEnd || page.Lines.Count < limit);
                    if (page.Lines.Count > 0 || complete || fromEnd || now >= until)
                        return QueryResult.Ok(new
                        {
                            order = order.Id,
                            lines = page.Lines.Select(l => new { seq = l.Seq, stream = l.Stream, at = l.At, text = l.Text }).ToArray(),
                            next = page.Lines.Count > 0 ? page.Lines[^1].Seq : after,
                            complete,
                            dropped_bytes = page.DroppedBytes,
                            kept_until = order.PlacedAt?.AddDays(settings.LogsDays),
                            let_go = order.StartedAt is not null && order.EndedAt is { } over && now > over + MarketCommands.LogsAfterEnd + TimeSpan.FromDays(settings.LogsDays)
                        });
                    var wait = until - now;
                    await Task.Delay(wait < FollowEvery ? wait : FollowEvery);
                }
            }));

        endpoint.Register(new QueryRegistration(
            Schema: "get-job-training",
            Version: "1.0",
            Description: $"An order's training as its job printed it, kept for days the platform sets (kept_until says until when), long after get-job-logs lets its logs go ({settings.LogsDays} days): the pieces of its standard output that held {TemplateContract.LinePrefix}lines (get-contract's training line), each with only those whole lines, at most {TemplateContract.LineMaxChars} characters each, under the seq get-job-logs reads it by, in order. Read it to chart or compare a run's loss and val_loss once it ended; follow a running one with get-job-logs. A line its node cut across two pieces is not kept, so an image prints each training line in one write, its newline included. Lines that landed before the platform kept them apart (2026-12-02) are not here: a run that ended before reads none, and one running then reads only its later lines, its earlier ones in get-job-logs while those last. Parameters: order (its id); after, the seq of the last piece read, for the pieces after it (next in the answer is the one to send); limit, at most 2000 (default 2000). complete is true once the job's last piece has landed, or the order ended past the time its node may still send, and this page is short of its limit; dropped_bytes is what the node dropped past the run's bound, training lines among them. kept_until is when its first lines may be let go, as the platform's setting jobs.training_days stands at this read (the store takes a moved value from the next training line or end of run any job sends, and a longer one brings back nothing already let go), null before the order is placed. An order of another account, or none, answers ORDER_NOT_FOUND.",
            ParametersSchema: $$"""
                {
                  "description": "An order's job's training lines, kept past its logs, a page at a time.",
                  "parameters": {
                    "type": "object",
                    "required": ["order"],
                    "properties": {
                      "order": { "type": "string", "maxLength": 64 },
                      "after": { "type": "integer", "minimum": -1, "description": "The seq of the last piece read; -1 (the default) for the first" },
                      "limit": { "type": "integer", "minimum": 1, "maximum": 2000 }
                    },
                    "additionalProperties": false
                  },
                  "response": {
                    "type": "object",
                    "required": ["order", "lines", "next", "complete", "dropped_bytes"],
                    "properties": {
                      "order": { "type": "string" },
                      "lines": { "type": "array", "items": {{LineSchema}} },
                      "next": { "type": "integer", "description": "Send as after for the pieces that follow" },
                      "complete": { "type": "boolean" },
                      "dropped_bytes": { "type": "integer" },
                      "kept_until": { "type": ["string", "null"], "format": "date-time" }
                    }
                  }
                }
                """,
            Execute: async (tenant, p) =>
            {
                var id = QueryParameters.Get(p, "order");
                if (id is null) return QueryResult.Error("INVALID_PARAMETER", "order is required: the order's id (get-orders lists them).");
                var after = QueryParameters.GetLong(p, "after", -1);
                var limit = QueryParameters.GetInt(p, "limit", 2000);
                var (read, order) = await market.TryGetOrderAsync(id);
                if (!read) return Unreadable("order");
                if (order is null || !string.Equals(order.AccountId, tenant, StringComparison.Ordinal)) return NotFound(id);
                var (trainingRead, page) = await telemetry.TryGetTrainingAsync(tenant, order.Id, after, limit);
                if (!trainingRead) return Unreadable("training");
                var (settingsRead, set) = await reader.TryGetPlatformSettingsAsync();
                if (!settingsRead) return Unreadable("platform's settings");
                var complete = (page.LastLanded || order.EndedAt is { } ended && DateTime.UtcNow - ended > MarketCommands.LogsAfterEnd) && page.Lines.Count < limit;
                return QueryResult.Ok(new
                {
                    order = order.Id,
                    lines = page.Lines.Select(l => new { seq = l.Seq, stream = l.Stream, at = l.At, text = l.Text }).ToArray(),
                    next = page.Lines.Count > 0 ? page.Lines[^1].Seq : after,
                    complete,
                    dropped_bytes = page.DroppedBytes,
                    kept_until = order.PlacedAt?.AddDays(PlatformSettings.Value(set, PlatformSettings.JobsTrainingDays))
                });
            }));

        endpoint.Register(new QueryRegistration(
            Schema: "get-job-stats",
            Version: "1.0",
            Description: "What an order's job did with its device (its cost 0 when placed on a node of the account's own, however it was ordered (Windlet.Ui#173)), from its start to its end (a running one up to now): the order, the seconds it ran, the seconds billed and their cost at the receipt's price (once it ended, the platform's metering of its end: a job its node ended after its start is billed nothing), how many readings were kept (the node reads its device every 5 seconds; they are kept 14 days), a summary (utilisation, memory used against the total, power, temperature, the energy used) and a series of at most `points` points (default 120, at most 300), each the mean of its interval. A figure the device does not read is null: some devices read their memory only. Before the job starts, while the order waits for a node and while its node gets the image and the inputs ready, which can take many minutes, there are no readings and nothing is billed. While it runs, the account's event stream tells each new reading as OrderReadings telemetry (no id, data.order this order, at most once a second; and on a stream filtered to the order's correlationId), so a chart follows it without reading this again. Parameter: order (its id).",
            ParametersSchema: $$"""
                {
                  "description": "An order's job's use of its device.",
                  "parameters": {
                    "type": "object",
                    "required": ["order"],
                    "properties": {
                      "order": { "type": "string", "maxLength": 64 },
                      "points": { "type": "integer", "minimum": 1, "maximum": 300 }
                    },
                    "additionalProperties": false
                  },
                  "response": {
                    "type": "object",
                    "required": ["order", "run_seconds", "billed_seconds", "cost", "currency", "readings_kept", "summary", "series"],
                    "properties": {
                      "order": {{AccountQueries.OrderSchema}},
                      "run_seconds": { "type": "number" },
                      "billed_seconds": { "type": "number" },
                      "cost": { "type": "number" },
                      "currency": { "type": "string" },
                      "readings_kept": { "type": "integer" },
                      "interval_seconds": { "type": ["integer", "null"] },
                      "summary": { "type": "object", "properties": {
                        "utilisation_pct": {{SpreadSchema}}, "memory_used_bytes": {{SpreadSchema}}, "memory_total_bytes": { "type": ["number", "null"] },
                        "power_w": {{SpreadSchema}}, "temperature_c": { "type": "object", "properties": { "max": { "type": ["number", "null"] } } }, "energy_j": { "type": ["number", "null"] } } },
                      "series": { "type": "array", "items": { "type": "object", "properties": {
                        "at": { "type": "string", "format": "date-time" }, "utilisation_pct": { "type": ["number", "null"] }, "memory_used_bytes": { "type": ["number", "null"] },
                        "power_w": { "type": ["number", "null"] }, "temperature_c": { "type": ["number", "null"] } } } }
                    }
                  }
                }
                """,
            Execute: async (tenant, p) =>
            {
                var id = QueryParameters.Get(p, "order");
                if (id is null) return QueryResult.Error("INVALID_PARAMETER", "order is required: the order's id (get-orders lists them).");
                var points = QueryParameters.GetInt(p, "points", 120);
                var (read, order) = await market.TryGetOrderAsync(id);
                if (!read) return Unreadable("order");
                if (order is null || !string.Equals(order.AccountId, tenant, StringComparison.Ordinal)) return NotFound(id);
                var now = DateTime.UtcNow;
                var (seconds, cost) = Views.Billed(order, now);
                DeviceReadings? readings = null;
                if (order.StartedAt is { } started && order.NodeId is { } node && order.Device is { } device)
                {
                    (var readingsRead, readings) = await telemetry.TryGetDeviceReadingsAsync(node, device, started, order.EndedAt ?? now, points);
                    if (!readingsRead) return Unreadable("readings");
                }
                var keep = await StorageExpiry.ReadAsync(reader.TryGetPlatformSettingsAsync, () => reader.TryGetTenantSettingsAsync(tenant));
                if (keep is null) return Unreadable("settings");
                return QueryResult.Ok(new
                {
                    order = Views.Order(order, null, StorageExpiry.OfOutput(order, keep).At),
                    run_seconds = order.MeteredSeconds is { } ran ? ran : seconds,
                    billed_seconds = seconds,
                    cost,
                    currency = order.Currency,
                    readings_kept = readings?.Kept ?? 0,
                    interval_seconds = readings?.IntervalSeconds,
                    summary = new
                    {
                        utilisation_pct = Spread(readings?.UtilisationPct),
                        memory_used_bytes = Spread(readings?.MemoryUsedBytes),
                        memory_total_bytes = readings?.MemoryTotalBytes,
                        power_w = Spread(readings?.PowerW),
                        temperature_c = new { max = readings?.TemperatureMax },
                        energy_j = readings?.EnergyJ
                    },
                    series = (readings?.Series ?? []).Select(s => new
                    {
                        at = s.At, utilisation_pct = s.UtilisationPct, memory_used_bytes = s.MemoryUsedBytes, power_w = s.PowerW, temperature_c = s.TemperatureC
                    }).ToArray()
                });
            }));
    }

    private static object Spread(Spread? spread) => new { avg = spread?.Avg, max = spread?.Max };
}
