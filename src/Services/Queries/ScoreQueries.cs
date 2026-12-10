using System.Text.Json;
using Windlet.Contracts;
using Windlet.Contracts.Model.Platform;
using Windlet.Services.Platform;
using Windlet.Services.Storage;

namespace Windlet.Services.Queries;

/// <summary>
/// The account's model scores (Windlet.Ui#253): each order of a scorer, the file it scored, the evaluation file it scored it on and
/// the measures of the one training line it printed, read back from Windlet.Telemetry as get-job-training does. A score is
/// telemetry the scorer printed, never an event: this reads the orders and their lines and records nothing.
/// </summary>
public static class ScoreQueries
{
    public const int LimitMax = 200;

    public const string HeldOutFlag = "--held-out";

    private const int OrdersRead = 2000;

    private const int LinesRead = 50;

    private const int OwnRunsRead = 200;

    private static QueryResult Unreadable(string what) => QueryResult.Unavailable("UNAVAILABLE", $"The {what} could not be read; try again in a moment.");

    public static void RegisterWith(QueryEndpoint endpoint, IMarketStore market, ITelemetryReader telemetry, StackCatalogue catalogue)
    {
        endpoint.Register(new QueryRegistration(
            Schema: "get-model-scores",
            Version: "1.0",
            Description: $"The account's model scores, newest first: each order of a scorer (get-templates' scorers) with the model it scored, the evaluation file it scored it on, the share of that file it read, and the measures of the one training line it printed, by name, as the scorer's measures explain them. A model is the file of an earlier order's output (model_order and model_path, as get-storage lists it) or a key of the account's storage (model_key). A team's own image scores too (Windlet.Ui#262): a finished order of an image the catalogue does not list (no template's, server's or scorer's), that read one earlier order's output (orders/<order>/ in its inputs) and printed one training line, at step 0 or with no step, is a score of that order's model (model_order, model_path null: the whole output); one that read no order's output but an input of the account's storage is a score of its image's own base model, the baseline a fine-tune of it is to beat (model_order null, Windlet.Ui#274) on the input it read beside it (eval_key, as get-storage keys it, a folder ending in /), its scorer null and its image named, its measures every number of that line but step and lr; a run that printed more lines, or its one line past step 0, trained instead and is no score; the newest {OwnRunsRead} such runs are read. Compare models only on scores of the same eval_key and held_out: a score on another file, or another share of it, is on another scale. measures is empty while the order runs, and stays empty for one that failed (outcome says so; get-job-logs says why), such as a file the scorer cannot read, and once its training lines are let go, the platform setting jobs.training_days after it was placed (get-job-training says until when as kept_until). Parameters: eval_key, only the scores on that evaluation file; limit, at most {LimitMax} (default 50). It reads the account's last {OrdersRead} orders. Produces nothing and costs nothing to read.",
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
                            "scorer": { "type": ["string", "null"], "description": "The scorer's name in get-templates; null for a team's own image that measured a model" },
                            "image": { "type": "string", "description": "The image the scoring order ran" },
                            "model_order": { "type": ["string", "null"], "description": "The order whose output holds the scored file; null for a model_key, and for a team's own image's score of its base model" },
                            "model_path": { "type": ["string", "null"], "description": "The scored file's path in that output" },
                            "model_key": { "type": ["string", "null"], "description": "The scored file's key in the account's storage, for a file not of an output" },
                            "eval_key": { "type": ["string", "null"], "description": "The evaluation file's key in the account's storage" },
                            "held_out": { "type": ["number", "null"], "description": "The share of the evaluation file it read, from its end, as its --held-out said; null when its args set none, which the scorer's image reads as its own default" },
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
                var fromScorers = scored.Select((s, i) => new Listed(s.Order, s.Scorer!.Name, s.Score, MeasuresOf(lines[i].Page.Lines.Select(l => l.Text), s.Scorer!)));
                var fromOwn = new List<Listed>();
                foreach (var chunk in orders
                    .Where(o => !Catalogued(catalogue, o.Image) && o.Outcome == OrderOutcomes.Finished && OrdersReadBy(o).Count is var read && (read == 1 || read == 0 && EvalReadBy(o) is not null))
                    .Where(o => evalKey is null || EvalReadBy(o) == evalKey)
                    .Take(OwnRunsRead)
                    .Chunk(limit))
                {
                    if (fromOwn.Count >= limit) break;
                    var training = await Task.WhenAll(chunk.Select(o => telemetry.TryGetTrainingAsync(tenant, o.Id, -1, LinesRead)));
                    if (training.Any(l => !l.Success)) return Unreadable("training");
                    fromOwn.AddRange(chunk
                        .Select((o, i) => (Order: o, Lines: TrainingLinesOf(training[i].Page.Lines.Select(l => l.Text))))
                        .Where(x => x.Lines.Count == 1 && AtStepZero(x.Lines[0]))
                        .Select(x => new Listed(x.Order, null, new Scored(ModelReadBy(x.Order), null, null, EvalReadBy(x.Order), HeldOutOf(x.Order.Args)), OwnMeasuresOf(x.Lines[0]))));
                }
                return QueryResult.Ok(new
                {
                    scores = fromScorers.Concat(fromOwn).OrderByDescending(s => s.Order.QueuedAt).Take(limit).Select(s => new
                    {
                        order = s.Order.Id,
                        scorer = s.Scorer,
                        image = s.Order.Image,
                        model_order = s.Score.ModelOrder,
                        model_path = s.Score.ModelPath,
                        model_key = s.Score.ModelKey,
                        eval_key = s.Score.EvalKey,
                        held_out = s.Score.HeldOut,
                        phase = s.Order.Phase,
                        outcome = s.Order.Outcome,
                        queued_at = s.Order.QueuedAt,
                        ended_at = s.Order.EndedAt,
                        measures = s.Measures
                    }).ToArray()
                });
            }));
    }

    internal sealed record Scored(string? ModelOrder, string? ModelPath, string? ModelKey, string? EvalKey, double? HeldOut);

    private sealed record Listed(Order Order, string? Scorer, Scored Score, Dictionary<string, double> Measures);

    /// <summary>The earlier orders whose output a run read (orders/&lt;id&gt;/ in its Inputs), Windlet.Ui#262.</summary>
    internal static List<string> OrdersReadBy(Order order) =>
        order.Inputs.Select(i => i.Split('/')).Where(p => p.Length >= 3 && p[0] == "orders" && p[1].Length > 0).Select(p => p[1]).Distinct(StringComparer.Ordinal).ToList();

    /// <summary>The one earlier order whose output a run read, null when it read none (a score of its image's base model, Windlet.Ui#274) or several.</summary>
    internal static string? ModelReadBy(Order order) => OrdersReadBy(order) is [var only] ? only : null;

    /// <summary>Whether an image is of the catalogue: a template's, a server's or a scorer's, whose runs are no team's own score.</summary>
    private static bool Catalogued(StackCatalogue catalogue, string image) =>
        catalogue.Templates.Select(t => t.Image).Concat(catalogue.Servers.Select(s => s.Image)).Concat(catalogue.Scorers.Select(s => s.Image)).Any(i => i == image || ModelNames.SameRepository(i, image));

    private static string? EvalReadBy(Order order) => order.Inputs.FirstOrDefault(i => !i.StartsWith("orders/", StringComparison.Ordinal));

    private static double? HeldOutOf(IReadOnlyList<string> args)
    {
        var at = args.ToList().IndexOf(HeldOutFlag);
        return at >= 0 && at + 1 < args.Count && double.TryParse(args[at + 1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var share) && double.IsFinite(share) ? share : null;
    }

    private static List<string> TrainingLinesOf(IEnumerable<string> chunks) =>
        chunks.SelectMany(c => c.Split('\n')).Select(l => l.TrimEnd('\r')).Where(l => l.StartsWith(TemplateContract.LinePrefix, StringComparison.Ordinal)).ToList();

    /// <summary>Whether a training line is at step 0 or names none: a run that measured, never one that trained (Windlet.Ui#274).</summary>
    private static bool AtStepZero(string line)
    {
        try
        {
            using var parsed = JsonDocument.Parse(line[TemplateContract.LinePrefix.Length..]);
            return parsed.RootElement.ValueKind == JsonValueKind.Object && (!parsed.RootElement.TryGetProperty("step", out var step) || step.ValueKind == JsonValueKind.Number && step.TryGetDouble(out var at) && at == 0);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Every finite number of a team's own scoring line but its step and learning rate, which are no measures (Windlet.Ui#262).</summary>
    internal static Dictionary<string, double> OwnMeasuresOf(string line)
    {
        var measures = new Dictionary<string, double>(StringComparer.Ordinal);
        try
        {
            using var parsed = JsonDocument.Parse(line[TemplateContract.LinePrefix.Length..]);
            if (parsed.RootElement.ValueKind != JsonValueKind.Object) return measures;
            foreach (var p in parsed.RootElement.EnumerateObject())
                if (p.Name is not ("step" or "lr") && p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetDouble(out var number) && double.IsFinite(number))
                    measures[p.Name] = number;
        }
        catch (JsonException)
        {
        }
        return measures;
    }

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
        return new Scored(modelOrder, modelPath, modelKey, InputKey(eval), HeldOutOf(order.Args));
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
