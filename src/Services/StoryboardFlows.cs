using System.Text.Json.Nodes;
using Contracts;
using Contracts.Model.Composing;

namespace Services;

/// <summary>
/// A production's storyboard drawn from a rehearsal (2026-10-22, Sudio.Docs#51): the storyboard lane of <see cref="FlowLanes"/>. A rehearsal
/// asked FOR a production's board (rehearse-walkthrough ProductionId and Board) goes on to the board by itself: once the walk is rehearsed,
/// Sudio writes every panel from the step it shows (its still, its page's title and headings, the label it clicked) with the agent's words for
/// it, and designs the storyboard. Nobody waits on the rehearsal or writes a panel by hand: the agent wrote the words once, before the walk.
/// It never waits on the person; it stops when the rehearsal fails, a step kept no still, the design is not taken, or another board was drawn
/// after the rehearsal. The board is named under an id made from the production and the rehearsal, so it is designed once.
/// </summary>
public sealed class StoryboardFlows : IFlowLane
{
    public static readonly StoryboardFlows Lane = new();

    public string Name => "storyboard";

    /// <summary>Longer than any walk takes (a recording of 60 steps is a few minutes): a rehearsal still pending past it is not coming.</summary>
    public static readonly TimeSpan RehearsalTooLong = TimeSpan.FromMinutes(20);

    /// <summary>Why, once the board of the rehearsal is drawn.</summary>
    public const string Made = "the storyboard of the rehearsal is drawn";

    /// <summary>
    /// How a production's board stands: the rehearsal asked for it, the board it carries, our board (designed under <see cref="BoardIdOf"/>,
    /// or null while none is), whether another board was drawn after the rehearsal, and when anything of it last moved.
    /// </summary>
    public sealed record Facts(ProductionDto Production, AssetDto Rehearsal, AssetBoardDto Board, AssetDto? Ours, bool OtherSince, DateTime? LastMove);

    public Task<(bool Ok, IReadOnlyList<AssetDto> Origins)> OriginsAsync(IDataReader reader, int limit) => FlowLanes.OriginsAsync(reader, "rehearsal", limit);

    public string? ProductionOf(AssetDto origin) => origin.Board is null ? null : origin.ForProductionId;

    public async Task<(bool Ok, FlowDecision? Decision, AssetDto? Origin)> DecideAsync(IDataReader reader, string tenantId, ProductionDto production, AssetDto? origin = null)
    {
        var (ok, facts) = await ReadAsync(reader, tenantId, production, origin);
        return !ok ? (false, null, null) : facts is null ? (true, null, null) : (true, Next(facts), facts.Rehearsal);
    }

    /// <summary>The production's board as it stands, or null when no rehearsal was asked for its board in the last day. Ok is false when a store could not be read.</summary>
    public static async Task<(bool Ok, Facts? Facts)> ReadAsync(IDataReader reader, string tenantId, ProductionDto production, AssetDto? rehearsal = null)
    {
        if (production.IsLegacy || string.Equals(production.Status, "archived", StringComparison.OrdinalIgnoreCase)) return (true, null);
        if (rehearsal is null)
        {
            var rehearsals = await reader.TryGetAssetsAsync(tenantId, production.ProjectId, null, "rehearsal", null, 50, null, null, null);
            if (!rehearsals.Success) return (false, null);
            // The newest asked for this production's board, in any state: one being walked is the board coming.
            rehearsal = rehearsals.Assets.Where(r => string.Equals(r.ForProductionId, production.Id, StringComparison.OrdinalIgnoreCase) && r.Board is not null && r.PurgedAt is null)
                .OrderByDescending(r => r.CreatedAt).FirstOrDefault();
        }
        if (rehearsal?.Board is not { } board || rehearsal.CreatedAt < DateTime.UtcNow - FlowLanes.Window) return (true, null);
        var (okOurs, ours) = await reader.TryGetAssetAsync(tenantId, Storyboards.AssetIdOf(BoardIdOf(production.Id, rehearsal.Id)));
        if (!okOurs) return (false, null);
        // Another board since (the person's, or the director's after ours failed): drawn or being drawn, it is what the page shows.
        var otherSince = false;
        if (ours is not { Status: "ready" or "pending" })
        {
            var boards = await reader.TryGetAssetsAsync(tenantId, production.ProjectId, production.Id, Storyboards.Kind, null, 20, null, null, null);
            if (!boards.Success) return (false, null);
            otherSince = boards.Assets.Any(b => !Storyboards.IsKeyframes(b) && b.CreatedAt > (ours?.CreatedAt ?? rehearsal.CreatedAt) && b.Status != "failed"
                                                && !string.Equals(b.Id, ours?.Id, StringComparison.OrdinalIgnoreCase));
        }
        DateTime?[] moves = [rehearsal.CreatedAt, rehearsal.ReadyAt, ours?.CreatedAt];
        return (true, new Facts(production, rehearsal, board, ours, otherSince, moves.Max()));
    }

    public static FlowDecision Next(Facts f) => FlowLanes.Stalled(Decide(f), f.LastMove);

    private static FlowDecision Decision(FlowStep? next, string why, string? busy = null) =>
        new("storyboard", next, why, next is not null ? "board" : busy ?? (why == Made ? "made" : "stopped"), null, busy is not null);

    private static FlowDecision Decide(Facts f)
    {
        var (p, rehearsal) = (f.Production, f.Rehearsal);
        if (f.OtherSince) return Decision(null, "another storyboard was drawn after the rehearsal");
        if (f.Ours is { } ours)
            return ours.Status switch
            {
                "ready" => Decision(null, Made) with { Result = ours.Id },
                "failed" => Decision(null, "the storyboard could not be drawn"),
                _ => Decision(null, "the storyboard is being drawn", "board") with { Result = ours.Id }
            };
        // A walk that never ended (the recorder lost it with no failure said): its steps are the person's again, never for a whole day.
        if (rehearsal.Status == "pending")
            return DateTime.UtcNow - rehearsal.CreatedAt > RehearsalTooLong ? Decision(null, "the rehearsal never finished") : Decision(null, "the pages are being rehearsed", "rehearsal");
        if (rehearsal.Status != "ready") return Decision(null, $"the rehearsal stopped before its end{(rehearsal.LastError is { Length: > 0 } e ? $" ({e.Split(". ")[0]})" : "")}");
        var steps = rehearsal.Steps ?? [];
        var panels = new List<Dictionary<string, object?>>();
        var closing = -1;
        foreach (var panel in f.Board.Panels.OrderBy(x => x.Step))
        {
            var at = panel.Step - 1;
            if (at < 0 || at >= steps.Count || string.IsNullOrWhiteSpace(steps[at].FrameAssetId)) return Decision(null, $"step {panel.Step} of the rehearsal kept no picture");
            // A still is of the page AFTER its step: a click's panel takes the still of the step before it, the page the click is on.
            var clicked = ClickOn(steps, at);
            panels.Add(PanelOf(steps, clicked is null ? at : at - 1, panel, clicked));
            closing = clicked is null ? -1 : at;
        }
        if (panels.Count == 0) return Decision(null, "the board has no panel");
        // A board that ends on a click ends on the page it opened, its own still: the walk's end, as design-storyboard holds a board to.
        if (closing >= 0) panels.Add(PanelOf(steps, closing, new AssetBoardPanelDto { Step = closing + 1 }, null, opened: true));
        var id = BoardIdOf(p.Id, rehearsal.Id);
        var data = new Dictionary<string, object?>
        {
            ["CorrelationId"] = id, ["TenantId"] = p.TenantId, ["ProductionId"] = p.Id, ["Title"] = f.Board.Title, ["Panels"] = panels
        };
        if (f.Board.Style is { } style)
        {
            var chosen = new Dictionary<string, object?>();
            if (!string.IsNullOrWhiteSpace(style.Preset)) chosen["Preset"] = style.Preset;
            if (!string.IsNullOrWhiteSpace(style.Directions)) chosen["Directions"] = style.Directions;
            if (style.SampleAssetIds is { Count: > 0 } samples) chosen["SampleAssetIds"] = samples;
            if (chosen.Count > 0) data["Style"] = chosen;
        }
        if (!string.IsNullOrWhiteSpace(f.Board.Cast)) data["Cast"] = f.Board.Cast;
        if (!string.IsNullOrWhiteSpace(f.Board.Request)) data["Request"] = f.Board.Request;
        return Decision(new FlowStep("design-storyboard", "generator", "DesignStoryboard", id, data), "the rehearsal is ready");
    }

    /// <summary>The label a step clicks when its panel takes the still before it (a click with words, not the walk's first step, after a step that kept a still); else null.</summary>
    private static string? ClickOn(IReadOnlyList<AssetStepDto> steps, int at) =>
        steps[at].Kind == "click" && at > 0 && !string.IsNullOrWhiteSpace(steps[at - 1].FrameAssetId) ? Label(steps[at].Text) : null;

    /// <summary>
    /// One panel, written from the still it is drawn from: what that page really says (title, headings) and the label clicked on it (<paramref name="clicked"/>),
    /// the label its own step clicked, or the one the next step clicks (as design-storyboard's edge holds a board of a site to), with the agent's
    /// words and camera, and as long as its words take. <paramref name="opened"/>: the closing panel, the page the last click opened.
    /// </summary>
    public static Dictionary<string, object?> PanelOf(IReadOnlyList<AssetStepDto> steps, int at, AssetBoardPanelDto panel, string? clicked = null, bool opened = false)
    {
        var step = steps[at];
        var page = Label(step.PageTitle) ?? Label(PathOf(step.PageUrl)) ?? "the page";
        var shows = clicked is not null ? $"On the \"{page}\" page, \"{clicked}\" is clicked"
            : step.Kind switch
            {
                "navigate" => $"The \"{page}\" page opens",
                "click" when Label(step.Text) is { } own => opened ? $"\"{own}\" opens the \"{page}\" page" : $"\"{own}\" is clicked, and the \"{page}\" page shows",
                "type" => $"\"{Label(step.Label) ?? "A field"}\" is filled in on the \"{page}\" page",
                "upload" => $"A file is chosen on the \"{page}\" page",
                _ => $"The \"{page}\" page"
            };
        // The next step's click, when it landed and this panel names no click of its own: the panel leads into it.
        var next = at + 1 < steps.Count && !string.IsNullOrWhiteSpace(steps[at + 1].FrameAssetId) && steps[at + 1].Kind == "click" ? Label(steps[at + 1].Text) : null;
        var lead = clicked is not null || step.Kind == "click" && Label(step.Text) is not null || next is null ? "" : $" Next: \"{next}\".";
        var headings = (step.Headings ?? []).Select(Label).OfType<string>().Where(h => !string.Equals(h, page, StringComparison.OrdinalIgnoreCase)).Take(3).ToList();
        var text = shows + (headings.Count > 0 ? $": {string.Join("; ", headings)}." : ".") + lead;
        if (text.Length > ShowsMax) text = shows + "." + lead;
        if (text.Length > ShowsMax) text = text[..ShowsMax];
        // An action of the walk, in the module of its step (Sudio.Docs#128): a click and the page it opens move and go together.
        var written = new Dictionary<string, object?>
        {
            ["Shows"] = text, ["FrameAssetId"] = step.FrameAssetId!.Trim().ToLowerInvariant(), ["Timing"] = Storyboards.TimingOf(SecondsFor(panel.Words)),
            ["Role"] = "act", ["Module"] = $"step-{panel.Step}"
        };
        if (!string.IsNullOrWhiteSpace(panel.Words)) written["Words"] = panel.Words;
        if (!string.IsNullOrWhiteSpace(panel.Camera)) written["Camera"] = panel.Camera;
        return written;
    }

    private const int ShowsMax = 600;

    /// <summary>How long a panel holds: its words said at a calm pace (about two and a half words a second) and a breath, 3 s with none.</summary>
    public static double SecondsFor(string? words)
    {
        var count = (words ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
        return count == 0 ? 3 : Math.Clamp(Math.Ceiling(count / 2.5) + 1, 2, 60);
    }

    /// <summary>A label as the page shows it (as design-storyboard's edge reads it): trimmed, its spaces single; none when it holds no letter.</summary>
    private static string? Label(string? text)
    {
        var label = string.Join(' ', (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return label.Length is > 1 and <= 80 && label.Any(char.IsLetter) ? label : null;
    }

    private static string? PathOf(string? url) => Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Host + u.AbsolutePath.TrimEnd('/') : null;

    /// <summary>The steps only this lane sends while it moves: the design, and another rehearsal for the production's board.</summary>
    public async Task<string?> UnderWayAsync(string schema, JsonObject data, string tenantId, IDataReader reader, ProductionDto? production)
    {
        var design = string.Equals(schema, "design-storyboard", StringComparison.OrdinalIgnoreCase);
        if (!design && !(string.Equals(schema, "rehearse-walkthrough", StringComparison.OrdinalIgnoreCase) && data["Board"] is JsonObject)) return null;
        if (production is null)
        {
            var productionId = data["ProductionId"] is JsonValue v && v.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text) ? text.Trim() : null;
            var (okProduction, read) = await FlowLanes.ProductionAsync(reader, tenantId, productionId);
            if (!okProduction) return "The production store could not be read; try again.";
            if (read is null) return null;
            production = read;
        }
        var (ok, decision, _) = await DecideAsync(reader, tenantId, production);
        if (!ok) return "The store could not be read; try again.";
        if (decision is not { Moving: true } || decision.Next is { } next && design && FlowLanes.Same(next, data)) return null;
        return $"FLOW_UNDER_WAY: Sudio is drawing this production's storyboard from the rehearsal asked for it ({decision.Why}) and designs it itself: sent now, it would be drawn twice. Tell the person it is under way and send nothing for it; get-production's flow says how it stands. Once the board is drawn, a change to it is a panel command (write-panels, draw-panels) or a new rehearsal with its board.";
    }

    /// <summary>The board drawn from a rehearsal of a production: one id, so it is designed once.</summary>
    public static string BoardIdOf(string productionId, string rehearsalId) =>
        FlowLanes.NameBased($"sudio:board-of:{productionId.Trim().ToLowerInvariant()}:{rehearsalId.Trim().ToLowerInvariant()}");
}
