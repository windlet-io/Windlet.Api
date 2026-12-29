using System.Text.Json;
using System.Text.RegularExpressions;
using Windlet.Contracts;
using Windlet.Contracts.Model;
using Windlet.Contracts.Model.Platform;
using Windlet.Services.Platform;
using Windlet.Services.Storage;

namespace Windlet.Services.Queries;

/// <summary>
/// Training runs read side by side (Windlet.Ui#212): each run of a template that prints training lines, with every argument of its
/// template as it ran, its name, its training series as its lines said it and its lowest val_loss, so a person or an agent sees which
/// setting did better. The series is telemetry the job printed, read back from Windlet.Telemetry as get-job-training reads it: this
/// reads the orders and their lines and records nothing.
/// </summary>
public static class TrainingRunQueries
{
    public const int OrdersMax = 6;

    public const int LimitMax = 20;

    public const int NamesMax = 12;

    public const string BestBy = "val_loss";

    private const int OrdersRead = 500;

    public const int PointsMax = 300;

    public const int PagesRead = 5;

    public static int PieceLimit { get; set; } = 2000;

    private static readonly Regex MeasureName = new(@"^[a-z][a-z0-9_]{0,31}\z", RegexOptions.CultureInvariant);

    private static QueryResult Unreadable(string what) => QueryResult.Unavailable("UNAVAILABLE", $"The {what} could not be read; try again in a moment.");

    public static void RegisterWith(QueryEndpoint endpoint, IMarketStore market, ITelemetryReader telemetry, StackCatalogue catalogue, IDataReader reader, AppSettings settings)
    {
        endpoint.Register(new QueryRegistration(
            Schema: "get-training-runs",
            Version: "1.0",
            Description: $"Training runs side by side, to see which setting did better: each run with every argument of its template as it ran (a value it did not set is the template's own), its name (the input file it read, then each argument set otherwise than the template's own, by its title, as get-storage names its files, without the folder it adds for each model), and its training series, each point a step and the measures its {TemplateContract.LinePrefix}line printed at it (get-templates' measures explain a template's), with best, its lowest {BestBy} and the step of it, null when it printed none. Name what differs between two runs by the arguments whose values differ, and compare their series measure by measure: runs of one template on one input file compare; runs of another template or file measure another thing. Parameters: orders, the ids of the runs to read, comma-separated, at most {OrdersMax}, any phase (a running one reads as far as it got), an order of another account, or none, answering ORDER_NOT_FOUND; without orders, the account's last runs that finished or were stopped, of templates with measures, newest first, from its last {OrdersRead} orders: template, only those of that template (the name of one with measures in get-templates); limit, at most {LimitMax} (default 10); orders goes with neither. A run's series reads at most {PagesRead} pages of {PieceLimit} pieces of its lines, cut true when there were more, so its later steps, and a lower {BestBy} among them, are not read; at most {NamesMax} measure names; and at most {PointsMax} points, a longer series thinned evenly with its last step kept, while best is the lowest of every point read; its lines are kept the platform setting jobs.training_days after it was placed (get-job-training says until when as kept_until), and a run whose lines are let go reads no points. Produces nothing and costs nothing to read.",
            ParametersSchema: $$"""
                {
                  "description": "Training runs with their arguments and training series, side by side.",
                  "parameters": {
                    "type": "object",
                    "properties": {
                      "orders": { "type": "string", "maxLength": {{OrdersMax * 65}}, "description": "Run ids, comma-separated, at most {{OrdersMax}}" },
                      "template": { "type": "string", "maxLength": 64 },
                      "limit": { "type": "integer", "minimum": 1, "maximum": {{LimitMax}} }
                    },
                    "additionalProperties": false
                  },
                  "response": {
                    "type": "object",
                    "required": ["runs"],
                    "properties": {
                      "runs": {
                        "type": "array",
                        "items": {
                          "type": "object",
                          "required": ["order", "template", "name", "arguments", "phase", "outcome", "queued_at", "ended_at", "points", "best", "cut"],
                          "properties": {
                            "order": { "type": "string" },
                            "template": { "type": ["string", "null"], "description": "Its template's name in get-templates; null for an order of no template" },
                            "name": { "type": "string" },
                            "arguments": { "type": "array", "items": { "type": "object", "required": ["flag", "title", "value"], "properties": { "flag": { "type": "string" }, "title": { "type": "string" }, "value": { "type": ["string", "null"] } } } },
                            "phase": { "type": "string" },
                            "outcome": { "type": ["string", "null"] },
                            "queued_at": { "type": "string", "format": "date-time" },
                            "ended_at": { "type": ["string", "null"], "format": "date-time" },
                            "points": { "type": "array", "items": { "type": "object", "required": ["step", "values"], "properties": { "step": { "type": "integer" }, "values": { "type": "object", "additionalProperties": { "type": "number" } } } } },
                            "best": { "type": ["object", "null"], "required": ["step", "value"], "properties": { "step": { "type": "integer" }, "value": { "type": "number" } } },
                            "cut": { "type": "boolean" }
                          }
                        }
                      }
                    }
                  }
                }
                """,
            Execute: async (tenant, p) =>
            {
                var (ownRead, saved) = await reader.TryGetTemplatesAsync(tenant);
                if (!ownRead) return Unreadable("templates");
                var own = SavedTemplates.Of(saved, catalogue);
                List<Order> runs;
                if (p.ContainsKey("orders"))
                {
                    if (QueryParameters.Get(p, "template") is not null || QueryParameters.Get(p, "limit") is not null)
                        return QueryResult.Error("INVALID_PARAMETER", "orders names the runs to read; template and limit list the last runs instead: send one or the other.");
                    var ids = (QueryParameters.Get(p, "orders") ?? "").Split(',').Select(i => i.Trim()).ToList();
                    if (ids.Count > OrdersMax || ids.Any(i => i.Length is 0 or > 64) || ids.Distinct(StringComparer.Ordinal).Count() != ids.Count)
                        return QueryResult.Error("INVALID_PARAMETER", $"orders: 1 to {OrdersMax} distinct order ids, comma-separated (get-orders lists them).");
                    var read = await Task.WhenAll(ids.Select(market.TryGetOrderAsync));
                    if (read.Any(r => !r.Success)) return Unreadable("orders");
                    var missing = ids.Where((id, i) => read[i].Order is not { } o || !string.Equals(o.AccountId, tenant, StringComparison.Ordinal)).FirstOrDefault();
                    if (missing is not null) return QueryResult.Missing("ORDER_NOT_FOUND", $"No order {missing} on this account. get-orders lists them.");
                    runs = read.Select(r => r.Order!).ToList();
                }
                else
                {
                    var template = QueryParameters.Get(p, "template");
                    if (template is not null && !catalogue.Templates.Concat(own).Any(t => t.Name == template && t.Measures is { Length: > 0 }))
                        return QueryResult.Error("INVALID_PARAMETER", $"template: no template {template} has measures; get-templates lists the templates and their measures.");
                    var limit = Math.Clamp(QueryParameters.GetInt(p, "limit", 10), 1, LimitMax);
                    var (read, orders) = await market.TryGetOrdersAsync(tenant, null, liveOnly: false, OrdersRead);
                    if (!read) return Unreadable("orders");
                    runs = orders
                        .Where(o => o.Outcome is OrderOutcomes.Finished or OrderOutcomes.Stopped && (ModelNames.TemplateOf(catalogue, o.Image) ?? SavedTemplates.Ran(own, o.Image, tenant, settings)) is { Measures.Length: > 0 } t && (template is null || t.Name == template))
                        .Take(limit)
                        .ToList();
                }
                var series = await Task.WhenAll(runs.Select(o => SeriesOf(telemetry, tenant, o.Id)));
                if (series.Any(s => s is null)) return Unreadable("training");
                return QueryResult.Ok(new
                {
                    runs = runs.Select((o, i) =>
                    {
                        var template = ModelNames.TemplateOf(catalogue, o.Image) ?? SavedTemplates.Ran(own, o.Image, tenant, settings);
                        var (points, cut) = series[i]!.Value;
                        return new
                        {
                            order = o.Id,
                            template = template?.Name,
                            name = ModelNames.MadeOf(o.Id, o.Image, o.Args, o.Inputs, catalogue, ran: template),
                            arguments = (template?.Arguments ?? []).Select(a => new { flag = a.Flag, title = a.Title, value = ModelNames.ValueOf(o.Args, a.Flag) ?? template!.DefaultOf(a) }).ToArray(),
                            phase = o.Phase,
                            outcome = o.Outcome,
                            queued_at = o.QueuedAt,
                            ended_at = o.EndedAt,
                            points = Thinned(points).Select(x => new { step = x.Step, values = x.Values }).ToArray(),
                            best = BestOf(points) is { } best ? new { step = best.Step, value = best.Value } : null,
                            cut
                        };
                    }).ToArray()
                });
            }));
    }

    internal sealed record Point(long Step, Dictionary<string, double> Values);

    private static async Task<(List<Point> Points, bool Cut)?> SeriesOf(ITelemetryReader telemetry, string tenant, string order)
    {
        var texts = new List<string>();
        var after = -1L;
        for (var page = 0; page < PagesRead; page++)
        {
            var (read, lines) = await telemetry.TryGetTrainingAsync(tenant, order, after, PieceLimit);
            if (!read) return null;
            texts.AddRange(lines.Lines.Select(l => l.Text));
            if (lines.Lines.Count < PieceLimit) return (PointsOf(texts), false);
            after = lines.Lines[^1].Seq;
        }
        var (more, past) = await telemetry.TryGetTrainingAsync(tenant, order, after, 1);
        if (!more) return null;
        return (PointsOf(texts), past.Lines.Count > 0);
    }

    /// <summary>The steps of the training lines, in step order, each with its finite measures of a measure's shape; a step printed twice keeps both lines' measures, the later winning.</summary>
    internal static List<Point> PointsOf(IEnumerable<string> pieces)
    {
        var names = new List<string>();
        var steps = new SortedDictionary<long, Dictionary<string, double>>();
        foreach (var line in pieces.SelectMany(c => c.Split('\n')).Select(l => l.TrimEnd('\r')).Where(l => l.StartsWith(TemplateContract.LinePrefix, StringComparison.Ordinal) && l.Length <= TemplateContract.LineMaxChars))
        {
            try
            {
                using var json = JsonDocument.Parse(line[TemplateContract.LinePrefix.Length..]);
                var root = json.RootElement;
                if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("step", out var at) || at.ValueKind != JsonValueKind.Number || !at.TryGetInt64(out var step) || step < 0) continue;
                var values = new Dictionary<string, double>(StringComparer.Ordinal);
                foreach (var m in root.EnumerateObject())
                {
                    if (m.Name == "step" || !MeasureName.IsMatch(m.Name) || m.Value.ValueKind != JsonValueKind.Number || !m.Value.TryGetDouble(out var value) || !double.IsFinite(value)) continue;
                    if (!names.Contains(m.Name))
                    {
                        if (names.Count >= NamesMax) continue;
                        names.Add(m.Name);
                    }
                    values[m.Name] = value;
                }
                if (values.Count == 0) continue;
                if (steps.TryGetValue(step, out var held)) foreach (var (name, value) in values) held[name] = value;
                else steps[step] = values;
            }
            catch (JsonException)
            {
            }
        }
        return steps.Select(s => new Point(s.Key, s.Value)).ToList();
    }

    /// <summary>At most <see cref="PointsMax"/> points: a longer series kept at an even stride from its first, and its last.</summary>
    internal static List<Point> Thinned(List<Point> points)
    {
        if (points.Count <= PointsMax) return points;
        var stride = (points.Count + PointsMax - 2) / (PointsMax - 1);
        return points.Where((_, i) => i % stride == 0 || i == points.Count - 1).ToList();
    }

    internal static (long Step, double Value)? BestOf(IEnumerable<Point> points)
    {
        (long Step, double Value)? best = null;
        foreach (var point in points)
            if (point.Values.TryGetValue(BestBy, out var value) && (best is null || value < best.Value.Value)) best = (point.Step, value);
        return best;
    }
}
