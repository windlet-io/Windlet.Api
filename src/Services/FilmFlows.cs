using System.Text.Json.Nodes;
using Contracts;
using Contracts.Model.Composing;

namespace Services;

/// <summary>
/// From a prompt to a film (2026-10-22, Sudio.Docs#92): the film lane of <see cref="FlowLanes"/>. An imagined board the person wants the
/// film of (design-storyboard Film, or make-film on a ready board) goes on by itself: its keyframes are derived, the film is shot from them and
/// cut. Asking for the film is the consent (the owner's decision): it waits on nobody, and stops when a step fails, the film is stopped, or the
/// board was changed after. A board asked for in the realistic preset is the same lane ending at its keyframes (it replaced keyframes-pm). Each
/// step is named under an id made from what it is for, the keyframe board's as keyframes-pm named it, so it is asked for once.
/// </summary>
public sealed class FilmFlows : IFlowLane
{
    public static readonly FilmFlows Lane = new();

    public string Name => "film";

    /// <summary>Why, once the lane has made what was asked: the film cut, or (the realistic preset) the keyframes.</summary>
    public const string Cut = "the film is cut", KeyframesMade = "the keyframes are made";

    /// <summary>The lane's own steps: while it moves, only it sends them.</summary>
    public static readonly IReadOnlySet<string> Guarded = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "derive-keyframes", "shoot-film", "cut-film", "make-film" };

    /// <summary>
    /// How a production's film stands: the board it is of (the production's newest board designed itself), whether a newer board was designed
    /// after the one that wanted it, its keyframes, film and cut (each the newest made from the one before), and when anything last moved.
    /// </summary>
    public sealed record Facts(ProductionDto Production, AssetDto Board, bool Changed, AssetDto? Keyframes, AssetDto? Film, AssetDto? Render, DateTime? LastMove)
    {
        public bool FilmWanted => Board.Storyboard is { FilmWanted: true };
    }

    public Task<(bool Ok, IReadOnlyList<AssetDto> Origins)> OriginsAsync(IDataReader reader, int limit) =>
        reader.TryGetBoardsInFilmFlowAsync(limit, DateTime.UtcNow - FlowLanes.Window).ContinueWith(t => (t.Result.Success, (IReadOnlyList<AssetDto>)t.Result.Boards));

    public string? ProductionOf(AssetDto origin) => origin.ProductionId;

    public async Task<(bool Ok, FlowDecision? Decision, AssetDto? Origin)> DecideAsync(IDataReader reader, string tenantId, ProductionDto production, AssetDto? origin = null)
    {
        var (ok, facts) = await ReadAsync(reader, tenantId, production);
        return !ok ? (false, null, null) : facts is null ? (true, null, null) : (true, Next(facts), facts.Board);
    }

    /// <summary>When the lane starts from a board: when the film was wanted, else (the realistic preset) when the board was ready, else asked.</summary>
    public static DateTime StartOf(AssetDto board) => board.FilmWantedAt ?? board.ReadyAt ?? board.CreatedAt;

    private static bool Wants(AssetDto board) => board.Storyboard is { KeyframesWanted: true } or { FilmWanted: true };

    /// <summary>The production's film as it stands, or null when no board of it wanted keyframes or a film in the last day.</summary>
    public static async Task<(bool Ok, Facts? Facts)> ReadAsync(IDataReader reader, string tenantId, ProductionDto production)
    {
        if (production.IsLegacy || string.Equals(production.Status, "archived", StringComparison.OrdinalIgnoreCase)) return (true, null);
        // An archived project's productions take no work: nothing of its film is coming.
        var (okProject, project) = await reader.TryGetProjectAsync(tenantId, production.ProjectId);
        if (!okProject) return (false, null);
        if (project is not { IsActive: true }) return (true, null);
        var (okBoards, boards) = await Storyboards.BoardsAsync(reader, tenantId, production.ProjectId, production.Id, _ => true);
        if (!okBoards) return (false, null);
        // The lane's own keyframe board is known by its id as well: it is created a moment before it says which board it was derived from,
        // and read in that moment it would look like a newer board the person designed (seen on the testbed).
        bool Ours(AssetDto b, AssetDto of) => string.Equals(b.CorrelationId, KeyframesIdOf(of.CorrelationId!), StringComparison.OrdinalIgnoreCase);
        var plans = boards.Where(b => !Storyboards.IsKeyframes(b) && b.PurgedAt is null).OrderByDescending(b => b.CreatedAt).ToList();
        if (plans.Where(Wants).FirstOrDefault(b => !plans.Any(o => o != b && Ours(b, o))) is not { } board || StartOf(board) < DateTime.UtcNow - FlowLanes.Window) return (true, null);
        // A newer board designed after it (a change of the board): the film of the one the person wanted it of is not made.
        var changed = plans.Any(b => b.CreatedAt > board.CreatedAt && b.Status != "failed" && !Ours(b, board));
        var keyframes = boards.Where(b => Ours(b, board) || Storyboards.IsKeyframes(b) && string.Equals(b.Storyboard?.DerivedFrom ?? Storyboards.IdOf(b.SourceAssetId), board.CorrelationId, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(b => b.CreatedAt).FirstOrDefault();
        AssetDto? film = null, render = null;
        if (keyframes is { Status: "ready" } && board.Storyboard is { FilmWanted: true })
        {
            var films = await reader.TryGetAssetsAsync(tenantId, production.ProjectId, production.Id, Films.Kind, null, 20, null, null, null);
            if (!films.Success) return (false, null);
            film = films.Assets.Where(f => f.PurgedAt is null && string.Equals(f.Film?.DerivedFrom, keyframes.CorrelationId, StringComparison.OrdinalIgnoreCase)).OrderByDescending(f => f.CreatedAt).FirstOrDefault();
            if (film is { Status: "ready" })
            {
                var renders = await reader.TryGetAssetsAsync(tenantId, production.ProjectId, production.Id, "render", null, 20, null, null, null);
                if (!renders.Success) return (false, null);
                render = renders.Assets.Where(r => string.Equals(Films.IdOf(r.FootageAssetId), film.CorrelationId, StringComparison.OrdinalIgnoreCase)).OrderByDescending(r => r.CreatedAt).FirstOrDefault();
            }
        }
        DateTime?[] moves = [StartOf(board), board.ReadyAt, keyframes?.CreatedAt, keyframes?.ReadyAt, film?.CreatedAt, film?.ReadyAt, render?.CreatedAt];
        return (true, new Facts(production, board, changed, keyframes, film, render, moves.Max()));
    }

    public static FlowDecision Next(Facts f) => FlowLanes.Stalled(Decide(f), f.LastMove);

    private static FlowDecision Decide(Facts f)
    {
        // On the wire the realistic preset's lane, which ends at the keyframes, is "keyframes": the page draws its two steps, not four.
        var lane = f.FilmWanted ? "film" : "keyframes";
        FlowDecision Decision(FlowStep? next, string why, string stage, bool busy = false, string? result = null) =>
            new(lane, next, why, next is not null || busy ? stage : why is Cut or KeyframesMade ? "made" : "stopped", null, busy, result);
        var (p, board) = (f.Production, f.Board);
        if (board.Status == "pending") return Decision(null, "the storyboard is being drawn", "board", busy: true);
        if (board.Status != "ready") return Decision(null, "the storyboard could not be drawn", "board");
        if (f.Changed && f.Keyframes is null) return Decision(null, "the storyboard was changed after the film was asked for", "board");
        // 1. The keyframes: the board's panels redrawn as photographs, on the studio's GPU.
        if (f.Keyframes is not { } keyframes)
        {
            var id = KeyframesIdOf(board.CorrelationId!);
            return Decision(Command("derive-keyframes", "generator", "DeriveKeyframes", id, new() { ["CorrelationId"] = id, ["TenantId"] = p.TenantId, ["ProductionId"] = p.Id }),
                "the storyboard is drawn", "keyframes");
        }
        if (keyframes.Status == "pending") return Decision(null, "the keyframes are being made", "keyframes", busy: true, result: keyframes.Id);
        if (keyframes.Status != "ready") return Decision(null, "the keyframes could not be made", "keyframes");
        if (!f.FilmWanted) return Decision(null, KeyframesMade, "keyframes", result: keyframes.Id);
        // 2. The film: one clip per keyframe, on the account's films model.
        if (f.Film is not { } film)
        {
            var id = FilmIdOf(keyframes.CorrelationId!);
            return Decision(Command("shoot-film", "generator", "ShootFilm", id, new() { ["CorrelationId"] = id, ["TenantId"] = p.TenantId, ["ProductionId"] = p.Id }),
                "the keyframes are made", "film");
        }
        if (film.Status == "pending") return Decision(null, "the film is being shot", "film", busy: true, result: film.Id);
        // Stopped by the person (stop-film) or abandoned past its deadline: what was shot stays theirs to cut, never cut by the lane.
        if (film.Film?.Clips.Any(c => c.Reason is { } r && (r.StartsWith("FILM_STOPPED", StringComparison.Ordinal) || r.StartsWith("FILM_ABANDONED", StringComparison.Ordinal))) == true)
            return Decision(null, "the film was stopped", "film", result: film.Id);
        if (film.Status != "ready" || Films.Cuttable(film).Count == 0) return Decision(null, "the film could not be shot", "film", result: film.Id);
        // 3. The cut: the clips one after the other, in panel order.
        if (f.Render is not { } render)
        {
            var id = CutIdOf(film.CorrelationId!);
            return Decision(Command("cut-film", "renderer", "CutFilm", id, new() { ["CorrelationId"] = id, ["TenantId"] = p.TenantId, ["ProductionId"] = p.Id }),
                "the film is shot", "cut");
        }
        if (render.Status == "pending") return Decision(null, "the film is being cut", "cut", busy: true, result: render.Id);
        if (render.Status != "ready") return Decision(null, "the cut failed", "cut", result: render.Id);
        return Decision(null, Cut, "cut", result: render.Id);
    }

    private static FlowStep Command(string schema, string source, string type, string correlationId, Dictionary<string, object?> data) => new(schema, source, type, correlationId, data);

    /// <summary>One of the lane's steps sent by anyone but the lane while it moves: refused, so no GPU minute is spent twice.</summary>
    public async Task<string?> UnderWayAsync(string schema, JsonObject data, string tenantId, IDataReader reader, ProductionDto? production)
    {
        if (!Guarded.Contains(schema)) return null;
        if (production is null)
        {
            var productionId = data["ProductionId"] is JsonValue v && v.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text) ? text.Trim() : null;
            var (okProduction, read) = await FlowLanes.ProductionAsync(reader, tenantId, productionId);
            if (!okProduction) return "The production store could not be read; try again.";
            if (read is null) return null;
            production = read;
        }
        var (ok, facts) = await ReadAsync(reader, tenantId, production);
        if (!ok) return "The store could not be read; try again.";
        if (facts is null) return null;
        var decision = Next(facts);
        if (!decision.Moving || decision.Next is { } next && string.Equals(next.Schema, schema, StringComparison.OrdinalIgnoreCase) && FlowLanes.Same(next, data)) return null;
        return decision.Lane == "keyframes"
            ? $"FLOW_UNDER_WAY: Sudio is making the keyframes of this production's storyboard, as the realistic preset asked ({decision.Why}), and sends {schema} itself: sent now they would be made twice on the studio's GPU. Tell the person the keyframes are under way and send nothing for them; get-production's flow says how they stand. Once they are made, make-film makes the film of the board."
            : $"FLOW_UNDER_WAY: Sudio is making this production's film from its storyboard ({decision.Why}) and sends {schema} itself: sent now it would be made twice on the studio's GPU. Tell the person it is under way and send nothing for it; get-production's flow says how it stands. stop-film stops the film being shot.";
    }

    /// <summary>The keyframe board made from a board: keyframes-pm's id, so a board it asked for before is never derived twice.</summary>
    public static string KeyframesIdOf(string boardId) => FlowLanes.NameBased($"synion:keyframes-of:{boardId.Trim().ToLowerInvariant()}");

    public static string FilmIdOf(string keyframesId) => FlowLanes.NameBased($"sudio:film-of:{keyframesId.Trim().ToLowerInvariant()}");

    public static string CutIdOf(string filmId) => FlowLanes.NameBased($"sudio:cut-of:{filmId.Trim().ToLowerInvariant()}");
}
