using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using CloudEventData;
using Contracts;
using Contracts.Model.Composing;

namespace Services;

/// <summary>
/// The revision the edge expects a production to reach once every composition command IT forwarded has landed.
/// The production is read a moment behind the commands: a render sent right after a change
/// would be cut from before it. The settle in <see cref="CompositionEnricher"/> catches that only while the production still
/// reads as its newest render was cut; once it has moved past every render, a change still in flight was missed. So each
/// forwarded composition command raises the expectation here, and render-production waits until the production reads it.
///
/// Memory is enough: each edge host runs one replica and covers what it forwarded itself, and a restart loses only the
/// seconds in flight. An expectation that never lands (a repeated choice raises nothing) costs one bounded wait, then is
/// forgotten; one nobody renders after dies with <see cref="Life"/>.
/// </summary>
public sealed class CompositionExpectations
{
    /// <summary>The schemas whose one event the projector folds into the production's revision (every one raises one, or none on a repeat).</summary>
    public static readonly IReadOnlySet<string> OneEvent = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "choose-footage", "change-music", "drop-music", "choose-preset", "choose-voice", "choose-script", "choose-narration",
        "drop-narration", "choose-intro", "drop-intro", "place-card", "remove-card", "set-overlays", "attach-asset",
        "detach-asset", "record-brief", "note-decision", "rename-production", "choose-clips", "set-transitions", "set-motion"
    };
    public const string ReviseSchema = "revise-scene";
    public const string StartProjectSchema = "start-project";
    private static readonly TimeSpan Life = TimeSpan.FromMinutes(10);

    private sealed record Expectation(int Revision, DateTime RaisedAt);
    private readonly ConcurrentDictionary<string, Expectation> _byProduction = new(StringComparer.OrdinalIgnoreCase);
    private static string Key(string tenantId, string productionId) => $"{tenantId}/{productionId}";

    /// <summary>The revision expected of this production, or null when nothing forwarded is outstanding.</summary>
    public int? Expected(string tenantId, string productionId)
    {
        if (!_byProduction.TryGetValue(Key(tenantId, productionId), out var e)) return null;
        if (DateTime.UtcNow - e.RaisedAt < Life) return e.Revision;
        _byProduction.TryRemove(Key(tenantId, productionId), out _);
        return null;
    }

    /// <summary>Raises the expectation by <paramref name="events"/> above what is expected already or what the production reads now, whichever is higher. One atomic update, so two commands sent together both count.</summary>
    public int Raise(string tenantId, string productionId, int? readsAs, int events)
    {
        var now = DateTime.UtcNow;
        var floor = Math.Max(readsAs ?? 0, 0);
        return _byProduction.AddOrUpdate(Key(tenantId, productionId),
            _ => new Expectation(floor + events, now),
            (_, e) => new Expectation(Math.Max(now - e.RaisedAt < Life ? e.Revision : 0, floor) + events, now)).Revision;
    }

    /// <summary>The production reads this revision now: an expectation at or below it is met.</summary>
    public void Reached(string tenantId, string productionId, int? revision)
    {
        if (_byProduction.TryGetValue(Key(tenantId, productionId), out var e) && e.Revision <= (revision ?? 0))
            _byProduction.TryRemove(new KeyValuePair<string, Expectation>(Key(tenantId, productionId), e));
    }

    /// <summary>
    /// The board this edge forwarded last for a production (2026-10-09): a design, or a change of panels, which the next change of panels
    /// must follow, so two changes sent back to back build on each other instead of the second following the board before the first.
    /// </summary>
    private readonly ConcurrentDictionary<string, (string Board, DateTime At)> _boards = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan BoardLife = TimeSpan.FromMinutes(10);

    /// <summary>The board forwarded for this production in the last ten minutes (a drawn one takes minutes), or null.</summary>
    public string? BoardExpected(string tenantId, string productionId)
    {
        if (!_boards.TryGetValue(Key(tenantId, productionId), out var b)) return null;
        if (DateTime.UtcNow - b.At < BoardLife) return b.Board;
        _boards.TryRemove(new KeyValuePair<string, (string Board, DateTime At)>(Key(tenantId, productionId), b));
        return null;
    }

    /// <summary>The board that never appeared (refused on its way after it was counted): no change waits for it again.</summary>
    public void ForgetBoard(string tenantId, string productionId, string board)
    {
        if (_boards.TryGetValue(Key(tenantId, productionId), out var b) && string.Equals(b.Board, board, StringComparison.OrdinalIgnoreCase))
            _boards.TryRemove(new KeyValuePair<string, (string Board, DateTime At)>(Key(tenantId, productionId), b));
    }

    /// <summary>
    /// The day's boards this edge accepted (2026-10-23, Sudio.Docs#47): a design that draws, a version that draws, a board of keyframes.
    /// The account's boardsPerDay is read as the store's count of every OTHER board plus these, in one read, so a board is counted once
    /// whether the store shows it yet or not; and a check and its hold are one step per account (<see cref="BoardDayAsync"/>), so designs
    /// sent together cannot all pass one count. A hold is kept for <see cref="BoardLife"/>, long after the store shows its board.
    /// </summary>
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, DateTime>> _held = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _days = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>One board-making command's checks at a time for the account, until it is accepted or refused: dispose it after.</summary>
    public async Task<IDisposable> BoardDayAsync(string tenantId)
    {
        var gate = _days.GetOrAdd(tenantId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync();
        return new Released(gate);
    }

    private sealed class Released(SemaphoreSlim gate) : IDisposable
    {
        private int _done;
        public void Dispose() { if (Interlocked.Exchange(ref _done, 1) == 0) gate.Release(); }
    }

    /// <summary>This edge accepted a board that draws: it counts toward the account's day from now on.</summary>
    public void HoldBoard(string tenantId, string boardId) =>
        _held.GetOrAdd(tenantId, _ => new(StringComparer.OrdinalIgnoreCase))[boardId.Trim().ToLowerInvariant()] = DateTime.UtcNow;

    /// <summary>The command was refused after the edge accepted it (its schema, the bus): the board it would have made is not held.</summary>
    public void Refused(string tenantId, CloudEventRequest ce)
    {
        if (Contracts.Security.CloudEventTenant.ExtractString((object?)ce.Data, "CorrelationId", "correlationId") is { Length: > 0 } board && _held.TryGetValue(tenantId, out var held))
            held.TryRemove(board.Trim().ToLowerInvariant(), out _);
    }

    /// <summary>The boards held for the account, the older than <see cref="BoardLife"/> let go (the store counts them by then).</summary>
    public IReadOnlyCollection<string> HeldBoards(string tenantId)
    {
        if (!_held.TryGetValue(tenantId, out var held)) return [];
        foreach (var (board, at) in held)
            if (DateTime.UtcNow - at >= BoardLife) held.TryRemove(new KeyValuePair<string, DateTime>(board, at));
        return [.. held.Keys];
    }

    /// <summary>
    /// The projects this edge forwarded start-project for (2026-10-15, Sudio.Docs#113): a command on one may follow before the project
    /// reads, and is waited for once rather than refused as no project. Keyed by the id AS SENT (ordinal), as the Composer and the
    /// projector key the project. Kept for <see cref="Life"/>; older ones are swept as new ones start.
    /// </summary>
    private readonly ConcurrentDictionary<string, DateTime> _projects = new(StringComparer.Ordinal);

    /// <summary>This edge forwarded the start of this project in the last ten minutes and has not seen it settle yet.</summary>
    public bool ProjectExpected(string tenantId, string projectId) =>
        _projects.TryGetValue(Key(tenantId, projectId), out var at) && DateTime.UtcNow - at < Life;

    /// <summary>The project reads now, or was waited for and never came (its start refused on the way): nothing waits for it again.</summary>
    public void ProjectSettled(string tenantId, string projectId) => _projects.TryRemove(Key(tenantId, projectId), out _);

    private void ProjectStarted(string tenantId, string projectId)
    {
        var now = DateTime.UtcNow;
        foreach (var (key, at) in _projects)
            if (now - at >= Life) _projects.TryRemove(new KeyValuePair<string, DateTime>(key, at));
        _projects[Key(tenantId, projectId)] = now;
    }

    /// <summary>Waited long enough: whatever is still outstanding is not held against the next render.</summary>
    public void Forget(string tenantId, string productionId) => _byProduction.TryRemove(Key(tenantId, productionId), out _);

    /// <summary>
    /// Called right before a command goes on the bus, so the production is read before its event can land and the count is
    /// what is still to come (read after, the fold may already be in, and the render waits a whole budget for one event too
    /// many). A command the bus then refuses leaves an expectation that never lands: one bounded wait. Counts exactly: one for each command in
    /// <see cref="OneEvent"/> (its CorrelationId is the production); for start-production with BasedOn, the events a variant
    /// re-raises from its source's read model; for revise-scene, one on every open production that chose the script.
    /// Never refuses: a read that fails raises nothing, and the render falls back on the settle.
    /// </summary>
    public async Task ForwardingAsync(string? schemaName, CloudEventRequest ce, string tenantId, IDataReader reader)
    {
        if (schemaName is null || CompositionEnricher.Payload(ce) is not { } data) return;
        if (string.Equals(schemaName, StartProjectSchema, StringComparison.OrdinalIgnoreCase))
        {
            if (data["CorrelationId"] is JsonValue sent && sent.TryGetValue<string>(out var project) && project.Trim() is { Length: > 0 } id) ProjectStarted(tenantId, id);
            return;
        }
        var correlationId = Id(data["CorrelationId"]);
        if (correlationId is null) return;
        // A design, or a change of panels (each a new version of the board).
        if (string.Equals(schemaName, CompositionEnricher.StoryboardSchema, StringComparison.OrdinalIgnoreCase) || CompositionEnricher.PanelSchemas.Contains(schemaName))
        {
            if (Id(data["ProductionId"]) is { } production) _boards[Key(tenantId, production)] = (correlationId, DateTime.UtcNow);
            return;
        }
        if (OneEvent.Contains(schemaName))
        {
            var (ok, production) = await reader.TryGetProductionAsync(tenantId, correlationId);
            if (ok && production is not null) Raise(tenantId, correlationId, production.Revision, 1);
            return;
        }
        if (string.Equals(schemaName, CompositionEnricher.StartSchema, StringComparison.OrdinalIgnoreCase))
        {
            var basedOn = Id(data["BasedOn"]);
            if (basedOn is null) return;
            var (ok, source) = await reader.TryGetProductionAsync(tenantId, basedOn);
            if (!ok || source is null) return;
            var events = VariantEvents(source);
            if (events > 0) Raise(tenantId, correlationId, 0, events);
            return;
        }
        if (string.Equals(schemaName, ReviseSchema, StringComparison.OrdinalIgnoreCase))
        {
            var (ok, script) = await reader.TryGetScriptAsync(tenantId, correlationId);
            if (!ok || script is null) return;
            foreach (var id in script.ChosenBy)
            {
                var (okProduction, production) = await reader.TryGetProductionAsync(tenantId, id);
                if (!okProduction || production is null) continue;
                if (!string.Equals(production.ScriptId, script.Id, StringComparison.OrdinalIgnoreCase)) continue;
                if (string.Equals(production.Status, "archived", StringComparison.OrdinalIgnoreCase)) continue;
                Raise(tenantId, id, production.Revision, 1);
            }
        }
    }

    /// <summary>What a variant start re-raises from its source (Producing.Start in the Composer), read off the source's read model: the same conditions, in the same order.</summary>
    public static int VariantEvents(ProductionDto source)
    {
        var n = 0;
        if (!string.IsNullOrWhiteSpace(source.FootageAssetId)) n++;
        if (!string.IsNullOrWhiteSpace(source.Preset) && !string.Equals(source.Preset, "clean", StringComparison.OrdinalIgnoreCase)) n++;
        if (source.VoiceProfile is not null || source.Voice is not null) n++;
        if (!string.IsNullOrWhiteSpace(source.MusicAssetId)) n++;
        if (!string.IsNullOrWhiteSpace(source.ScriptId)) n++;
        if (!string.IsNullOrWhiteSpace(source.IntroAssetId) && source.Placements.All(c => !string.Equals(c.At, "start", StringComparison.OrdinalIgnoreCase))) n++;
        if (source.Placements.Count > 0) n++;
        if (source.Captions || source.Emphasis) n++;
        // How scenes are joined and pictures move (2026-10-16): re-raised whenever the source ever set them; every TransitionsSetV1 sets a length.
        if (source.TransitionMs is not null || source.Transition is not null || source.SceneTransitions.Count > 0) n++;
        if (source.Motion is not null || source.SceneMotions.Count > 0) n++;
        n += source.Attachments.Count;
        return n;
    }

    private static string? Id(JsonNode? node)
    {
        var text = node is JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim().ToLowerInvariant() : null;
        return text is not null && Guid.TryParse(text, out _) ? text : null;
    }
}
