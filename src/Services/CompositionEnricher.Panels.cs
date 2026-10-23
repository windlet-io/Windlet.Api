using System.Text.Json.Nodes;
using CloudEventData;
using Contracts;
using Contracts.Model;
using Contracts.Model.Composing;

namespace Services;

/// <summary>
/// A storyboard's panels changed one concern at a time (2026-10-09, the owner: "we should have all the necessary granular commands to
/// manipulate the panels, like for real film storyboarding"): write-panels (their words), draw-panels (their pictures), move-panel,
/// remove-panel and add-panel. Each is a NEW version of the board that follows it, every panel it does not draw kept with its picture.
/// The command goes on to the Generator as itself, with what the person sent, and this edge stamps the version it makes as Design: built
/// from the board the read model holds and passed through every check a design passes. The Generator makes it as any design and records
/// what the person changed beside its start (StoryboardPanelsChangedV1), as derive-keyframes is stamped here and made there.
/// </summary>
public static partial class CompositionEnricher
{
    public const string WritePanelsSchema = "write-panels", DrawPanelsSchema = "draw-panels", MovePanelSchema = "move-panel", RemovePanelSchema = "remove-panel", AddPanelSchema = "add-panel";
    /// <summary>The bus type of a design, whichever command it was sent as.</summary>
    public const string DesignStoryboardType = "DesignStoryboard";
    public static readonly IReadOnlySet<string> PanelSchemas = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { WritePanelsSchema, DrawPanelsSchema, MovePanelSchema, RemovePanelSchema, AddPanelSchema };
    public const string ApprovePanelsSchema = "approve-panels", ApproveStoryboardSchema = "approve-storyboard", CommentPanelSchema = "comment-panel";
    /// <summary>The person's facts about a board (2026-10-21, Sudio.Docs#127): approvals and comments, on the board's own stream.</summary>
    public static readonly IReadOnlySet<string> BoardFactSchemas = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ApprovePanelsSchema, ApproveStoryboardSchema, CommentPanelSchema };

    /// <summary>
    /// approve-panels, approve-storyboard and comment-panel (Sudio.Docs#127): the board named, or the production's newest ready one, as a
    /// panel command finds it; its panel numbers checked against the board; the board's id stamped as CorrelationId, its stream.
    /// </summary>
    private static async Task<string?> EnrichBoardFactAsync(string schema, CloudEventRequest ce, string tenantId, IDataReader reader, CompositionExpectations? expectations)
    {
        var data = Payload(ce);
        if (data is null) return "The payload is not a JSON object.";
        if (NotText(data, ["ProductionId", "StoryboardId", "Text"]) is { } notText) return notText;
        var productionId = Str(data, "ProductionId")?.ToLowerInvariant();
        if (productionId is null || !Guid.TryParse(productionId, out _)) return "ProductionId must be the production's uuid: the production whose storyboard it is (the page the person is on, or list-productions).";
        var (okProduction, production) = await reader.TryGetProductionAsync(tenantId, productionId);
        if (!okProduction) return "The production store could not be read; try again.";
        if (production is null) return $"No production '{productionId}' for this tenant: list-productions shows the project's videos and storyboards.";
        var named = Str(data, "StoryboardId") is { Length: > 0 } given ? Storyboards.IdOf(given) ?? given.ToLowerInvariant() : null;
        if (named is not null && !Guid.TryParse(named, out _)) return "StoryboardId must be the uuid of a ready storyboard of this production, or left out for its newest one.";
        var (board, unusable) = await BoardToChangeAsync(tenantId, production, named, reader, expectations);
        if (unusable is not null) return unusable;
        var count = board!.Storyboard!.Panels.Count;
        var range = count == 1 ? "it has panel 1 only" : $"its panels are 1 to {count}";
        IEnumerable<int?> numbers = string.Equals(schema, ApprovePanelsSchema, StringComparison.OrdinalIgnoreCase)
            ? (data["Panels"] as JsonArray ?? []).Select(Whole)
            : string.Equals(schema, CommentPanelSchema, StringComparison.OrdinalIgnoreCase) ? [Whole(data["Panel"])] : [];
        foreach (var n in numbers)
            if (n is not { } number || number < 1 || number > count)
                return $"NO_SUCH_PANEL: {(string.Equals(schema, CommentPanelSchema, StringComparison.OrdinalIgnoreCase) ? "Panel" : "Panels")} names {(n?.ToString() ?? "a panel that is not a whole number")}, and the board {range}, numbered as the page shows them (1 = the first).";
        if (string.Equals(schema, CommentPanelSchema, StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(Str(data, "Text")))
            return "Text cannot be empty: what the person said about the panel, in their words.";
        // What changes is said from what the person sees (the review): the approvals on the board as read, carried ones included.
        var approve = data["Approved"] is not JsonValue flag || !flag.TryGetValue(out bool approves) || approves;
        var order = board.Storyboard.Panels.OrderBy(p => p.Index).ToList();
        if (string.Equals(schema, ApprovePanelsSchema, StringComparison.OrdinalIgnoreCase))
        {
            var asked = numbers.Select(n => n!.Value).Distinct().Order().ToList();
            if (asked.FirstOrDefault(n => !order[n - 1].IsReady) is var notDrawn && notDrawn > 0)
                return $"PANEL_NOT_DRAWN: panel {notDrawn} has no picture ({order[notDrawn - 1].Status}): only a drawn panel is approved. Draw it again (draw-panels), or approve the others.";
            var changing = asked.Where(n => approve != order[n - 1].ApprovedAt.HasValue).ToList();
            if (changing.Count == 0)
                return $"NOTHING_CHANGED: {(asked.Count == 1 ? $"panel {asked[0]} is" : $"panels {string.Join(", ", asked)} are")} {(approve ? "approved already" : "not approved")}.";
            data["Panels"] = new JsonArray(changing.Select(n => (JsonNode)n).ToArray());
        }
        if (string.Equals(schema, ApproveStoryboardSchema, StringComparison.OrdinalIgnoreCase) && approve == board.Storyboard.ApprovedAt.HasValue)
            return $"NOTHING_CHANGED: the board is {(approve ? "approved already" : "not approved")}.";
        data["CorrelationId"] = board.CorrelationId;
        data["ProductionId"] = productionId;
        ce.Data = data;
        return null;
    }

    /// <summary>How long a change waits for the board this edge forwarded just before it, and how often it reads (tests shorten the wait).</summary>
    internal static TimeSpan BoardWait = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan BoardPoll = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// A panel's parts as the page shows them and people name them (2026-10-09, the owner: "change the description of panel 3" set the line
    /// in quotes when the fields were the design's Shows and Words), and the design's field each one is.
    /// </summary>
    private static readonly (string Field, string Design)[] Parts = [("Description", "Shows"), ("Dialogue", "Words"), ("Camera", "Camera"), ("Timing", "Timing"), ("Continuity", "Continuity"), ("Role", "Role"), ("Module", "Module")];
    private static readonly string[] WordFields = [.. Parts.Select(p => p.Field)];

    private static async Task<string?> EnrichPanelsAsync(string schema, CloudEventRequest ce, string tenantId, IDataReader reader, AppSettings? settings, CompositionExpectations? expectations)
    {
        var data = Payload(ce);
        if (data is null) return "The payload is not a JSON object.";
        if (NotText(data, ["CorrelationId", "ProductionId", "StoryboardId", "Request", .. WordFields, "FrameAssetId"]) is { } notText) return notText;
        // What the person asked, in their words (2026-10-09): the change is noted on the production's brief with it.
        var request = Str(data, "Request");
        if (string.IsNullOrWhiteSpace(request))
            return "REQUEST_REQUIRED: send Request, what the person asked for in their own words: it is noted on the production's brief as a steering decision.";
        var id = Str(data, "CorrelationId")?.ToLowerInvariant();
        if (id is null || !Guid.TryParse(id, out _)) return $"CorrelationId must be a fresh UUID you mint: the id of the board's new version, {Storyboards.AssetPrefix}{{CorrelationId}} (get-asset).";
        var productionId = Str(data, "ProductionId")?.ToLowerInvariant();
        if (productionId is null || !Guid.TryParse(productionId, out _)) return "ProductionId must be the production's uuid: the production whose storyboard is changed (the page the person is on, or list-productions).";
        var (okProduction, production) = await reader.TryGetProductionAsync(tenantId, productionId);
        if (!okProduction) return "The production store could not be read; try again.";
        if (production is null) return $"No production '{productionId}' for this tenant: list-productions shows the project's videos and storyboards.";
        if (string.Equals(production.Status, "archived", StringComparison.OrdinalIgnoreCase)) return $"Production '{productionId}' is archived: it takes no more work.";

        var named = Str(data, "StoryboardId") is { Length: > 0 } given ? Storyboards.IdOf(given) ?? given.ToLowerInvariant() : null;
        if (named is not null && !Guid.TryParse(named, out _)) return "StoryboardId must be the uuid of a READY storyboard of this production, or left out for its newest one.";
        var (board, unusable) = await BoardToChangeAsync(tenantId, production, named, reader, expectations);
        if (unusable is not null) return unusable;
        var earlier = board!.Storyboard!;
        var source = earlier.Panels.OrderBy(p => p.Index).ToList();
        // Panels are named by their number as the page shows it and the person says it (2026-10-09: "panel 2" sent as an index changed the third).
        var range = source.Count == 1 ? "it has panel 1 only" : $"its panels are 1 to {source.Count}";
        string? Panel(JsonNode? node, string field, int count)
        {
            var number = Whole(node);
            return number is null || number < 1 || number > count
                ? $"NO_SUCH_PANEL: {field} is {node?.ToJsonString() ?? "missing"}, and the board {range}, numbered as the page shows them (1 = the first)."
                : null;
        }
        static int IndexOf(JsonNode? number) => Whole(number)!.Value - 1;
        // A module's panels by their index on the earlier board (Sudio.Docs#128), its key matched as the person wrote it, case aside.
        HashSet<int> ModuleOf(string key) => [.. source.Where(p => string.Equals(p.Module?.Trim(), key.Trim(), StringComparison.OrdinalIgnoreCase)).Select(p => p.Index)];
        string NoSuchModule(string key)
        {
            var known = source.Select(p => p.Module).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).Take(12).ToList();
            return $"NO_SUCH_MODULE: no panel of the board is in module '{key}'" + (known.Count > 0 ? $"; its modules are {string.Join(", ", known.Select(k => $"'{k}'"))}." : ": none of its panels names one; move or remove a Panel instead.");
        }

        // The new version's panels in order: the earlier panel each one is (null = a new panel), what is sent for it, and whether it is drawn.
        var panels = new List<(int? From, JsonObject Sent, bool Drawn)>();
        switch (schema.ToLowerInvariant())
        {
            case WritePanelsSchema or DrawPanelsSchema:
            {
                var drawing = string.Equals(schema, DrawPanelsSchema, StringComparison.OrdinalIgnoreCase);
                if (data["Panels"] is not JsonArray entries || entries.Count == 0)
                    return "Panels is required: one entry per panel changed, each with Panel (its number as the page shows it, 1 = the first) and the parts that change (Description, Dialogue, Camera, Timing, Continuity).";
                var changes = new Dictionary<int, JsonObject>();
                for (var i = 0; i < entries.Count; i++)
                {
                    if (entries[i] is not JsonObject entry) return $"Panels[{i}] must be an object: Panel (its number as the page shows it, 1 = the first) and the parts that change.";
                    if (Panel(entry["Panel"], $"Panels[{i}].Panel", source.Count) is { } missing) return missing;
                    if (NotText(entry, WordFields, $"Panels[{i}].") is { } bad) return bad;
                    if (Sent(entry, "Description") && string.IsNullOrWhiteSpace(Str(entry, "Description"))) return $"Panels[{i}].Description cannot be empty: a panel always shows something. Leave it out to keep the panel's description.";
                    var index = IndexOf(entry["Panel"]);
                    if (!changes.TryAdd(index, WordsOf(entry))) return $"Panels[{i}] names panel {index + 1} again: one entry per panel, with every field that changes.";
                    // The length it already says, sent back in other words or the same: not a change (Sudio.Docs#127), and never asked about.
                    if (changes[index]["Timing"] is { } sentTiming && Storyboards.SameLength(Text(sentTiming), source[index].Timing)) changes[index].Remove("Timing");
                    if (!drawing && !Changes(changes[index], source[index])) return $"NOTHING_CHANGED: Panels[{i}] says what panel {index + 1} already says. Send only what changes; to draw its picture again, draw-panels.";
                }
                panels.AddRange(source.Select(p => ((int?)p.Index, changes.GetValueOrDefault(p.Index) ?? [], drawing && changes.ContainsKey(p.Index))));
                break;
            }
            case MovePanelSchema when Str(data, "Module") is { Length: > 0 } key:
            {
                // A whole module (Sudio.Docs#128): its panels, in their order, the first of them taking the number To.
                if (Sent(data, "Panel")) return "Send Module or Panel, not both: Module moves every panel of that module, Panel moves one.";
                var module = ModuleOf(key);
                if (module.Count == 0) return NoSuchModule(key);
                var rest = source.Where(p => !module.Contains(p.Index)).Select(p => p.Index).ToList();
                if (Whole(data["To"]) is not { } to || to < 1 || to > rest.Count + 1) return $"To is {data["To"]?.ToJsonString() ?? "missing"}: the number the module's first panel takes, from 1 to {rest.Count + 1}.";
                var moved = source.Where(p => module.Contains(p.Index)).Select(p => p.Index).ToList();
                rest.InsertRange(to - 1, moved);
                if (rest.SequenceEqual(source.Select(p => p.Index))) return $"NOTHING_CHANGED: module '{key}' starts at number {to} already.";
                panels.AddRange(rest.Select(i => ((int?)i, new JsonObject(), false)));
                break;
            }
            case RemovePanelSchema when Str(data, "Module") is { Length: > 0 } key:
            {
                if (Sent(data, "Panel")) return "Send Module or Panel, not both: Module removes every panel of that module, Panel removes one.";
                var module = ModuleOf(key);
                if (module.Count == 0) return NoSuchModule(key);
                if (module.Count == source.Count) return $"LAST_PANEL: module '{key}' is every panel of the board: a storyboard has at least one. Remove single panels, or design a new board instead.";
                panels.AddRange(source.Where(p => !module.Contains(p.Index)).Select(p => ((int?)p.Index, new JsonObject(), false)));
                break;
            }
            case MovePanelSchema:
            {
                if (Panel(data["Panel"], "Panel", source.Count) is { } missing) return missing;
                if (Panel(data["To"], "To", source.Count) is { } nowhere) return nowhere;
                var (from, to) = (IndexOf(data["Panel"]), IndexOf(data["To"]));
                if (from == to) return $"NOTHING_CHANGED: panel {from + 1} is number {to + 1} already.";
                var order = source.Select(p => p.Index).ToList();
                order.RemoveAt(from);
                order.Insert(to, source[from].Index);
                panels.AddRange(order.Select(i => ((int?)i, new JsonObject(), false)));
                break;
            }
            case RemovePanelSchema:
            {
                if (Panel(data["Panel"], "Panel", source.Count) is { } missing) return missing;
                if (source.Count == 1) return "LAST_PANEL: this is the board's only panel: a storyboard has at least one. Draw it again (draw-panels) or design a new board instead.";
                var gone = source[IndexOf(data["Panel"])].Index;
                panels.AddRange(source.Where(p => p.Index != gone).Select(p => ((int?)p.Index, new JsonObject(), false)));
                break;
            }
            case AddPanelSchema:
            {
                var at = Sent(data, "At") ? Whole(data["At"]) - 1 : source.Count;
                if (at is null || at < 0 || at > source.Count) return $"At is {data["At"]?.ToJsonString()}: the number the new panel takes, from 1 (first) to {source.Count + 1} (last). Leave it out to add it last.";
                if (string.IsNullOrWhiteSpace(Str(data, "Description"))) return "Description is required: what the new panel shows, concrete and visual (who, where, doing what).";
                var added = WordsOf(data);
                // Inserted between two panels of one module (Sudio.Docs#128), it joins that module unless it names its own: an insert never splits one.
                if (!Sent(data, "Module") && at > 0 && at < source.Count && source[at.Value - 1].Module?.Trim() is { Length: > 0 } before
                    && string.Equals(before, source[at.Value].Module?.Trim(), StringComparison.OrdinalIgnoreCase))
                    added["Module"] = before;
                // A board of a site draws a new panel from a page still: a panel's already on it, or a rehearsed step's; an idea from its words alone.
                if (Sent(data, "FrameOfPanel"))
                {
                    if (Panel(data["FrameOfPanel"], "FrameOfPanel", source.Count) is { } nowhere) return nowhere;
                    if (earlier.Imagined) return "IMAGINED_WITH_FRAMES: this board is Imagined, drawn from words alone: leave FrameOfPanel out.";
                    var of = source[IndexOf(data["FrameOfPanel"])];
                    if (of.FrameAssetId is null) return $"FRAME_REQUIRED: panel {of.Index + 1} names no page still to share; name another panel (FrameOfPanel) or a rehearsed step's still (FrameAssetId).";
                    added["FrameAssetId"] = of.FrameAssetId;
                }
                else if (Sent(data, "FrameAssetId")) added["FrameAssetId"] = Str(data, "FrameAssetId");
                if (!earlier.Imagined && !added.ContainsKey("FrameAssetId"))
                    return "FRAME_REQUIRED: this board is drawn from a website's pages, so the new panel is drawn from a page still too: FrameOfPanel = a panel already on the board whose page it shows (the same page again), or FrameAssetId = a rehearsed step's still for a page the board does not show yet (rehearse-walkthrough first). It cannot be added as an Imagined panel: the board is of a site.";
                panels.AddRange(source.Select(p => ((int?)p.Index, new JsonObject(), false)));
                panels.Insert(at.Value, (null, added, true));
                break;
            }
            default:
                return $"'{schema}' is not a change of panels.";
        }

        // Every panel says how long it holds (2026-10-21, Sudio.Docs#127): a new panel must, and a Timing sent must be seconds, kept as "4 s".
        // A panel the command leaves alone keeps what it says, the free words of a board from before included.
        foreach (var (from, sent, _) in panels)
        {
            if (from is not null && !sent.ContainsKey("Timing")) continue;
            if (Storyboards.SecondsOf(Text(sent["Timing"])) is not { } seconds)
                return Storyboards.TimingRequired(from is null ? "Timing" : $"the Timing of panel {from + 1}", Text(sent["Timing"]));
            sent["Timing"] = Storyboards.TimingOf(seconds);
        }

        // The board's style, kept on the version: a style taken from samples names images this board does not keep the ids of.
        var style = earlier.Style switch
        {
            { Preset.Length: > 0 } s => new JsonObject { ["Preset"] = s.Preset },
            { Directions.Length: > 0 } s => new JsonObject { ["Directions"] = s.Directions },
            _ => null
        };
        // Refused for every change, drawn or not: a version without the samples would read as the default style, and be redrawn in it later.
        if (style is null && earlier.Style is { Samples: > 0 })
            return $"STYLE_FROM_SAMPLES: this board's style was taken from the person's sample images, which a change does not carry: send design-storyboard with BasedOnStoryboardId {board.CorrelationId}, every unchanged panel as KeepFromPanel, the panels to draw written out, and the same Style.SampleAssetIds.";

        var design = new JsonObject
        {
            ["CorrelationId"] = id, ["TenantId"] = data["TenantId"]?.DeepClone(), ["ProductionId"] = productionId, ["Title"] = earlier.Title,
            ["BasedOnStoryboardId"] = board.CorrelationId, ["Imagined"] = earlier.Imagined,
            ["Panels"] = new JsonArray(panels.Select(p => (JsonNode)PanelOf(p.From, p.Sent, p.Drawn)).ToArray())
        };
        if (style is not null) design["Style"] = style;
        design["Request"] = request;
        // A change keeps its board's people as they are: the picture the board follows, or the words, never another picture.
        if (earlier.CastSheet is { HasPicture: true, AssetId.Length: > 0 } sheet) design["CastSheetAssetId"] = sheet.AssetId;
        else design["DrawCast"] = true;
        // The version is checked and stamped as any design is; the command keeps its own name, its own words and its own schema.
        var version = new CloudEventRequest { Id = ce.Id, Type = DesignStoryboardType, Source = ce.Source, DataContentType = ce.DataContentType, DataSchema = new Uri($"{StoryboardSchema}/1.0", UriKind.Relative), Data = design };
        // The panels this change writes the words of, as the new version numbers them: a written or drawn entry sent with words, or the panel added.
        var writes = panels.Select((p, at) => (p, at)).Where(x => x.p.From is null || x.p.Sent.ContainsKey("Shows") || x.p.Sent.ContainsKey("Words")).Select(x => x.at).ToHashSet();
        if (await EnrichStoryboardAsync(version, tenantId, reader, settings, expectations, writes) is { } refused) return refused;
        data["CorrelationId"] = id;
        data["ProductionId"] = productionId;
        data["Design"] = Payload(version);
        ce.Data = data;
        return null;

        // A kept panel names the earlier panel it keeps, and the design fills in its words where none are sent; a panel drawn again carries
        // its words (and, on a board of a site, its frame) with what is sent in their place; a new panel is what is sent.
        JsonObject PanelOf(int? from, JsonObject sent, bool drawn)
        {
            var panel = (JsonObject)sent.DeepClone();
            if (from is not { } index) return panel;
            if (!drawn) { panel["KeepFromPanel"] = index; return panel; }
            var was = source.First(p => p.Index == index);
            if (!Sent(panel, "Shows")) panel["Shows"] = was.Shows;
            foreach (var (field, value) in new[] { ("Words", was.Words), ("Camera", was.Camera), ("Timing", was.Timing), ("Continuity", was.Continuity), ("Role", was.Role), ("Module", was.Module) })
                if (!panel.ContainsKey(field) && value is not null) panel[field] = value;
            if (!earlier.Imagined && was.FrameAssetId is not null) panel["FrameAssetId"] = was.FrameAssetId;
            return panel;
        }
    }

    /// <summary>The parts an entry sends for a panel, as the design's fields (null = left as it is; an empty string clears Dialogue, Camera or Timing).</summary>
    private static JsonObject WordsOf(JsonObject entry)
    {
        var words = new JsonObject();
        foreach (var (field, design) in Parts)
            if (Sent(entry, field)) words[design] = Text(entry[field])!.Trim();
        return words;
    }

    /// <summary>Whether what is sent for a panel differs from what it says.</summary>
    private static bool Changes(JsonObject sent, StoryboardPanelDto was) =>
        sent.Any(f => !string.Equals(Text(f.Value) ?? "", (f.Key switch { "Shows" => was.Shows, "Words" => was.Words, "Camera" => was.Camera, "Timing" => was.Timing, "Continuity" => was.Continuity, "Role" => was.Role, "Module" => was.Module, _ => null }) ?? "", StringComparison.Ordinal));

    /// <summary>
    /// The board a change follows: the one named, or the production's newest storyboard (never its keyframes). A board this edge forwarded
    /// a moment ago (the change sent just before this one) is waited for, so two changes in a row build on each other; one still being
    /// drawn that this edge did not just send is refused in words.
    /// </summary>
    private static async Task<(AssetDto? Board, string? Refusal)> BoardToChangeAsync(string tenantId, ProductionDto production, string? named, IDataReader reader, CompositionExpectations? expectations)
    {
        var expected = named is null ? expectations?.BoardExpected(tenantId, production.Id) : null;
        for (var waited = TimeSpan.Zero; ; waited += BoardPoll)
        {
            var (ok, boards) = await Storyboards.BoardsAsync(reader, tenantId, production.ProjectId, production.Id, seen => named is not null
                ? seen.Any(b => string.Equals(b.CorrelationId, named, StringComparison.OrdinalIgnoreCase))
                : seen.Any(b => !Storyboards.IsKeyframes(b) && b.Status == "ready") && (expected is null || seen.Any(b => string.Equals(b.CorrelationId, expected, StringComparison.OrdinalIgnoreCase))));
            if (!ok) return (null, "The asset store could not be read; try again.");
            if (named is not null)
            {
                var board = boards.FirstOrDefault(b => string.Equals(b.CorrelationId, named, StringComparison.OrdinalIgnoreCase));
                if (board is null || Storyboards.IsKeyframes(board) || board.PurgedAt is not null || board.Storyboard is null)
                    return (null, $"BOARD_NOT_USABLE: '{named}' is not a storyboard of this production{(board is not null && Storyboards.IsKeyframes(board) ? " (it is its film keyframes, made from the board: change the board, then make the keyframes again)" : "")}. Leave StoryboardId out to change its newest storyboard.");
                if (!string.Equals(board.Status, "ready", StringComparison.OrdinalIgnoreCase))
                    return (null, $"BOARD_NOT_USABLE: storyboard '{named}' is {board.Status}, not ready: a board is changed once its drawing has finished (get-asset on {board.Id}).");
                return (board, null);
            }
            var plans = boards.Where(b => !Storyboards.IsKeyframes(b) && b.PurgedAt is null).ToList();
            // The listing is a search, a moment behind the store's own read (a board drawn a second ago still reads pending there): a board
            // it reads as pending, and the board this edge sent, are read by their ids.
            for (var i = 0; i < plans.Count; i++)
            {
                if (plans[i].Status != "pending") continue;
                var (okOne, fresh) = await reader.TryGetAssetAsync(tenantId, plans[i].Id);
                if (!okOne) return (null, "The asset store could not be read; try again.");
                if (fresh is not null) plans[i] = fresh;
            }
            if (expected is not null && plans.All(b => !string.Equals(b.CorrelationId, expected, StringComparison.OrdinalIgnoreCase)))
            {
                var (okOne, fresh) = await reader.TryGetAssetAsync(tenantId, Storyboards.AssetIdOf(expected));
                if (!okOne) return (null, "The asset store could not be read; try again.");
                if (fresh is not null && !Storyboards.IsKeyframes(fresh) && fresh.PurgedAt is null) plans.Insert(0, fresh);
            }
            var sent = expected is null ? null : plans.FirstOrDefault(b => string.Equals(b.CorrelationId, expected, StringComparison.OrdinalIgnoreCase));
            var outstanding = expected is not null && sent is not { Status: "ready" or "failed" };
            if (outstanding && waited < BoardWait) { await Task.Delay(BoardPoll); continue; }
            // A board this edge sent that never appeared was refused on its way (its payload failed the schema after this edge counted it):
            // forgotten, and the change follows the newest ready board.
            if (outstanding && sent is null)
            {
                expectations!.ForgetBoard(tenantId, production.Id, expected!);
                (expected, outstanding) = (null, false);
            }
            var newest = plans.FirstOrDefault();
            if (outstanding || newest is { Status: "pending" })
                return (null, $"BOARD_BEING_DRAWN: this production's newest storyboard ({(newest?.Status == "pending" ? newest.Id : Storyboards.AssetIdOf(expected!))}) is still being made: wait until get-asset says it is ready, then send this change again, so it follows that board.");
            var ready = plans.FirstOrDefault(b => b.Status == "ready" && b.Storyboard is not null);
            if (ready is null) return (null, "NO_READY_BOARD: this production has no ready storyboard to change: design one with design-storyboard (get-production storyboard says where it stands).");
            return (ready, null);
        }
    }
}
