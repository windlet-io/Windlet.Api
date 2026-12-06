using System.Text.Json;
using Windlet.Contracts;
using Windlet.Contracts.Model.Platform;
using Windlet.Services.Platform;
using Windlet.Services.Storage;

namespace Windlet.Services.Queries;

/// <summary>
/// The account's model scores (spec#395): each order of a scorer, the file it scored, the evaluation file it scored it on and
/// the measures of the one training line it printed, read back from Windlet.Telemetry as get-job-training does. A score is
/// telemetry the scorer printed, never an event: this reads the orders and their lines and records nothing.
/// </summary>
public static class ScoreQueries
{
    public const int LimitMax = 200;

    public const string HeldOutFlag = "--held-out";

    private const int OrdersRead = 2000;

    private const int LinesRead = 50;

    private static QueryResult Unreadable(string what) => QueryResult.Unavailable("UNAVAILABLE", $"The {what} could not be read; try again in a moment.");

    public static void RegisterWith(QueryEndpoint endpoint, IMarketStore market, ITelemetryReader telemetry, StackCatalogue catalogue)
    {
        endpoint.Register(new QueryRegistration(
            Schema: "get-model-scores",
            Version: "1.0",
            Description: $"The account's model scores, newest first: each order of a scorer (get-templates' scorers) with the model it scored, the evaluation file it scored it on, the share of that file it read, and the measures of the one training line it printed, by name, as the scorer's measures explain them. A model is the file of an earlier order's output (model_order and model_path, as get-storage lists it) or a key of the account's storage (model_key). Compare models only on scores of the same eval_key and held_out: a score on another file, or another share of it, is on another scale. measures is empty while the order runs, and stays empty for one that failed (outcome says so; get-job-logs says why), such as a file the scorer cannot read. Parameters: eval_key, only the scores on that evaluation file; limit, at most {LimitMax} (default 50). It reads the account's last {OrdersRead} orders. Produces nothing and costs nothing to read.",
            ParametersSchema: $$"""
                {
                  "description": "The account's model scores, newest first.",
                  "parameters": {
                    "type": "object",
                    "properties": {
                      "eval_key": { "type": "string", "maxLength": 1024 },
                      "limit": { "type": "integer", "minimum": 1, "maximum": {{LimitMax}} }
                    },
                    "additionalProperties": false
                  },
                  "response": {
                    "type": "object",
                    "required": ["scores"],
                    "properties": {
                      "scores": {
                        "type": "array",
                        "items": {
                          "type": "object",
                          "required": ["order", "scorer", "model_order", "model_path", "model_key", "eval_key", "held_out", "phase", "outcome", "queued_at", "ended_at", "measures"],
                          "properties": {
                            "order": { "type": "string", "description": "The scoring order's id" },
                            "scorer": { "type": ["string", "null"], "description": "The scorer's name in get-templates; null for an image no scorer lists now" },
                            "model_order": { "type": ["string", "null"], "description": "The order whose output holds the scored file" },
                            "model_path": { "type": ["string", "null"], "description": "The scored file's path in that output" },
                            "model_key": { "type": ["string", "null"], "description": "The scored file's key in the account's storage, for a file not of an output" },
                            "eval_key": { "type": ["string", "null"], "description": "The evaluation file's key in the account's storage" },
                            "held_out": { "type": ["number", "null"], "description": "The share of the evaluation file it read, from its end" },
                            "phase": { "type": "string" },
                            "outcome": { "type": ["string", "null"] },
                            "queued_at": { "type": "string", "format": "date-time" },
                            "ended_at": { "type": ["string", "null"], "format": "date-time" },
                            "measures": { "type": "object", "additionalProperties": { "type": "number" }, "description": "Its training line's measures that the scorer explains, by name" }
                          }
                        }
                      }
                    }
                  }
                }
                """,
            Execute: async (tenant, p) =>
            {
                var evalKey = QueryParameters.Get(p, "eval_key");
                var limit = Math.Clamp(QueryParameters.GetInt(p, "limit", 50), 1, LimitMax);
                var (read, orders) = await market.TryGetOrdersAsync(tenant, null, liveOnly: false, OrdersRead);
                if (!read) return Unreadable("orders");
                var scored = orders
                    .Select(o => (Order: o, Scorer: ScorerOf(catalogue, o.Image)))
                    .Where(s => s.Scorer is not null)
                    .Select(s => (s.Order, s.Scorer, Score: Of(s.Order, s.Scorer!)))
                    .Where(s => evalKey is null || s.Score.EvalKey == evalKey)
                    .Take(limit)
                    .ToList();
                var lines = await Task.WhenAll(scored.Select(s => telemetry.TryGetTrainingAsync(tenant, s.Order.Id, -1, LinesRead)));
                if (lines.Any(l => !l.Success)) return Unreadable("training");
                return QueryResult.Ok(new
                {
                    scores = scored.Select((s, i) => new
                    {
                        order = s.Order.Id,
                        scorer = catalogue.Scorers.Contains(s.Scorer!) ? s.Scorer!.Name : null,
                        model_order = s.Score.ModelOrder,
                        model_path = s.Score.ModelPath,
                        model_key = s.Score.ModelKey,
                        eval_key = s.Score.EvalKey,
                        held_out = s.Score.HeldOut,
                        phase = s.Order.Phase,
                        outcome = s.Order.Outcome,
                        queued_at = s.Order.QueuedAt,
                        ended_at = s.Order.EndedAt,
                        measures = MeasuresOf(lines[i].Page.Lines.Select(l => l.Text), s.Scorer!)
                    }).ToArray()
                });
            }));
    }

    internal sealed record Scored(string? ModelOrder, string? ModelPath, string? ModelKey, string? EvalKey, double? HeldOut);

    /// <summary>The scorer an order ran: the one of its exact image, else one of the same playground repository, so a score made before a release still reads.</summary>
    internal static ScorerTemplate? ScorerOf(StackCatalogue catalogue, string image) =>
        catalogue.Scorers.FirstOrDefault(s => s.Image == image) ?? catalogue.Scorers.FirstOrDefault(s => ModelNames.SameRepository(s.Image, image));

    internal static Scored Of(Order order, ScorerTemplate scorer)
    {
        var file = scorer.ValueIn(order.Args, ServerTemplate.FilePlaceholder);
        var eval = scorer.ValueIn(order.Args, ScorerTemplate.EvalPlaceholder);
        string? modelOrder = null, modelPath = null, modelKey = null;
        if (InputKey(file) is { } key)
        {
            var parts = key.Split('/', 3);
            if (parts.Length == 3 && parts[0] == "orders" && parts[1].Length > 0 && parts[2].Length > 0) (modelOrder, modelPath) = (parts[1], parts[2]);
            else modelKey = key;
        }
        var at = order.Args.ToList().IndexOf(HeldOutFlag);
        double? heldOut = at >= 0 && at + 1 < order.Args.Count && double.TryParse(order.Args[at + 1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var share) && double.IsFinite(share) ? share : null;
        if (heldOut is null && at < 0) heldOut = DefaultHeldOut(scorer);
        return new Scored(modelOrder, modelPath, modelKey, InputKey(eval), heldOut);
    }

    private static double? DefaultHeldOut(ScorerTemplate scorer)
    {
        var at = Array.IndexOf(scorer.Args, HeldOutFlag);
        return at >= 0 && at + 1 < scorer.Args.Length && double.TryParse(scorer.Args[at + 1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var share) ? share : null;
    }

    private static string? InputKey(string? path) =>
        path is not null && path.StartsWith("/input/", StringComparison.Ordinal) && path.Length > "/input/".Length ? path["/input/".Length..] : null;

    /// <summary>The measures of the last training line, those the scorer explains and that are finite numbers.</summary>
    internal static Dictionary<string, double> MeasuresOf(IEnumerable<string> chunks, ScorerTemplate scorer)
    {
        var last = chunks.SelectMany(c => c.Split('\n')).Select(l => l.TrimEnd('\r')).LastOrDefault(l => l.StartsWith(TemplateContract.LinePrefix, StringComparison.Ordinal));
        var measures = new Dictionary<string, double>(StringComparer.Ordinal);
        if (last is null) return measures;
        try
        {
            using var line = JsonDocument.Parse(last[TemplateContract.LinePrefix.Length..]);
            if (line.RootElement.ValueKind != JsonValueKind.Object) return measures;
            foreach (var m in scorer.Measures)
                if (line.RootElement.TryGetProperty(m.Name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) && double.IsFinite(number))
                    measures[m.Name] = number;
        }
        catch (JsonException)
        {
        }
        return measures;
    }
}
