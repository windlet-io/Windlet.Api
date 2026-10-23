using System.Text.Json.Nodes;
using Contracts;
using Contracts.Model.Composing;
using Contracts.Model.Writing;

namespace Services;

/// <summary>
/// A production carried on from a recording (2026-10-22, Sudio.Docs#140). A recording asked FOR a production (record-walkthrough ProductionId)
/// goes on to a video by itself: it becomes the footage, a script is written for it from the brief and chosen, the production's voice speaks it,
/// the take is chosen and the video is rendered. It waits for the person only when no voice is chosen (on the production or the account), and
/// never undoes their choices: footage chosen after the recording ends it. ONE decision, read in three places: list-productions-in-flow (the
/// production process manager sends <see cref="Decision.Next"/>), get-production (its flow, and no render offered while the video is being made)
/// and render-production's edge (a render that would cut the footage before its script and voice is refused). Each step is named under an id
/// made from what it is for, so the same step is asked for once, whoever reads it. The video lane of <see cref="FlowLanes"/>.
/// </summary>
public sealed class ProductionFlows : IFlowLane
{
    public static readonly ProductionFlows Lane = new();

    public string Name => "video";

    /// <summary>The Intent draft-script takes: a brief outside it is the director's to write from.</summary>
    public const int MinIntent = 40, MaxIntent = 1000;

    /// <summary>
    /// How a production carried on from a recording stands: the recording, the account's voice, the scripts written for the recording, its
    /// renders since (one made or being made, or only failed ones), and when anything of it last moved.
    /// </summary>
    public sealed record Facts(ProductionDto Production, AssetDto Capture, bool VoiceChosen, ScriptDto? Chosen, IReadOnlyList<ScriptDto> Scripts, bool Finished,
        bool RenderFailed = false, DateTime? LastMove = null, bool Cutting = false);

    /// <summary>
    /// What happens next, and where the video stands as one word the page writes its lines from (2026-10-22, slice C): footage | script |
    /// voice | render (that part is coming, or under way: <paramref name="busy"/>), made, waiting (on the person: a voice), stopped (why says why).
    /// </summary>
    private static FlowDecision Decision(FlowStep? next, string why, string? waitingFor = null, string? busy = null) =>
        new("video", next, why, waitingFor is not null ? "waiting"
            : next?.Schema switch
            {
                "choose-footage" => "footage",
                "draft-script" or "choose-script" => "script",
                "narrate-script" or "choose-narration" => "voice",
                "render-production" => "render",
                _ => busy ?? (why == Made ? "made" : "stopped")
            }, waitingFor, busy is not null);

    /// <summary>Why, once the video of the recording is made: its render is ready.</summary>
    public const string Made = "the video of the recording is made";

    /// <summary>The commands that are the flow's own steps: while it is <see cref="FlowDecision.Moving"/>, only the flow sends them.</summary>
    public static readonly IReadOnlySet<string> Guarded = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "choose-footage", "draft-script", "choose-script", "narrate-script", "choose-narration", "render-production" };

    /// <summary>
    /// The production's flow as it stands, or null when no recording was asked for it in the last day (<paramref name="capture"/>: the one
    /// already read, newest first). Ok is false when a store could not be read.
    /// </summary>
    public static async Task<(bool Ok, Facts? Facts)> ReadAsync(IDataReader reader, string tenantId, ProductionDto production, AssetDto? capture = null)
    {
        if (production.IsLegacy || string.Equals(production.Status, "archived", StringComparison.OrdinalIgnoreCase)) return (true, null);
        if (capture is null)
        {
            var captures = await reader.TryGetAssetsAsync(tenantId, production.ProjectId, null, "capture", "ready", 50, null, null, null);
            if (!captures.Success) return (false, null);
            // The newest READY, as list-productions-in-flow reads it: both follow the same recording.
            capture = captures.Assets.Where(c => string.Equals(c.ForProductionId, production.Id, StringComparison.OrdinalIgnoreCase) && c.PurgedAt is null)
                .OrderByDescending(c => c.ReadyAt).FirstOrDefault();
        }
        if (capture?.ReadyAt is not { } ready || ready < DateTime.UtcNow - FlowLanes.Window) return (true, null);
        var (okProfile, profile) = await reader.TryGetUserProfileAsync(tenantId);
        if (!okProfile) return (false, null);
        var (okScripts, scripts) = await reader.TryGetScriptsAsync(tenantId, production.ProjectId, 200);
        if (!okScripts) return (false, null);
        var ofCapture = scripts.Where(s => Bare(s.CaptureId) == Bare(capture.Id)).OrderByDescending(s => s.CreatedAt).ToList();
        var chosen = production.ScriptId is { Length: > 0 } sid ? scripts.FirstOrDefault(s => string.Equals(s.Id, sid, StringComparison.OrdinalIgnoreCase)) : null;
        if (chosen is null && production.ScriptId is { Length: > 0 } chosenId)
        {
            var (okChosen, read) = await reader.TryGetScriptAsync(tenantId, chosenId);
            if (!okChosen) return (false, null);
            chosen = read;
        }
        // Finished: a render since the recording, cut from a script written for it, made or being made. A render of the footage alone (a
        // director that did not wait) does not end it: the script and the voice still follow, and the next render cuts them.
        var renders = await reader.TryGetAssetsAsync(tenantId, production.ProjectId, production.Id, "render", null, 20, null, null, null);
        if (!renders.Success) return (false, null);
        var cuts = renders.Assets.Where(r => r.CreatedAt >= ready && r.ScriptId is { Length: > 0 } cut && ofCapture.Any(s => string.Equals(s.Id, cut, StringComparison.OrdinalIgnoreCase))).ToList();
        var finished = cuts.Any(r => !string.Equals(r.Status, "failed", StringComparison.OrdinalIgnoreCase));
        // Being cut: the render is asked for and not ready yet; the flow's last step is under way, not made.
        var cutting = finished && !cuts.Any(r => string.Equals(r.Status, "ready", StringComparison.OrdinalIgnoreCase));
        // A voice is chosen on the production, on the account, or on every scene of the chosen script of THIS recording (submit-script Voice / Profile).
        var voiceChosen = !string.IsNullOrWhiteSpace(production.Voice) || !string.IsNullOrWhiteSpace(production.VoiceProfile)
                          || !string.IsNullOrWhiteSpace(profile?.DefaultVoice) || !string.IsNullOrWhiteSpace(profile?.DefaultVoiceProfile)
                          || chosen is { Scenes.Count: > 0 } said && Bare(said.CaptureId) == Bare(capture.Id)
                             && said.Scenes.All(s => !string.IsNullOrWhiteSpace(s.Voice) || !string.IsNullOrWhiteSpace(s.Profile));
        // When anything of it last moved: the recording, a choice on the production, a script, a take ending, the account's voice.
        DateTime?[] moves = [ready, production.UpdatedAt, chosen?.UpdatedAt, chosen?.TakeHandling?.EndedAt, profile?.Applies,
            .. ofCapture.Select(s => (DateTime?)s.UpdatedAt), .. ofCapture.Select(s => (DateTime?)s.CreatedAt)];
        return (true, new Facts(production, capture, voiceChosen, chosen, ofCapture, finished, RenderFailed: !finished && cuts.Count > 0, LastMove: moves.Max(), Cutting: cutting));
    }

    public static FlowDecision Next(Facts f) => FlowLanes.Stalled(Decide(f), f.LastMove);

    public Task<(bool Ok, IReadOnlyList<AssetDto> Origins)> OriginsAsync(IDataReader reader, int limit) => FlowLanes.OriginsAsync(reader, "capture", limit);

    public string? ProductionOf(AssetDto origin) => origin.ForProductionId;

    public async Task<(bool Ok, FlowDecision? Decision, AssetDto? Origin)> DecideAsync(IDataReader reader, string tenantId, ProductionDto production, AssetDto? origin = null)
    {
        var (ok, facts) = await ReadAsync(reader, tenantId, production, origin);
        return !ok ? (false, null, null) : facts is null ? (true, null, null) : (true, Next(facts), facts.Capture);
    }

    private static FlowDecision Decide(Facts f)
    {
        var (p, capture) = (f.Production, f.Capture);
        if (f.Cutting) return Decision(null, "the video is being cut", busy: "render");
        if (f.Finished) return Decision(null, Made);
        if (f.RenderFailed) return Decision(null, "the render failed");
        // 1. The recording becomes the footage, unless the person chose other footage after it.
        if (Bare(p.FootageAssetId) != Bare(capture.Id))
        {
            if (p.FootageChosenAt is { } chosenAt && capture.ReadyAt is { } readyAt && chosenAt > readyAt) return Decision(null, "other footage was chosen after the recording");
            return Decision(Command("choose-footage", "composer", "ChooseFootage", p.Id, new() { ["CorrelationId"] = p.Id, ["TenantId"] = p.TenantId, ["CaptureId"] = capture.Id }),
                "the recording is ready");
        }
        // 2. A script written for this recording, chosen.
        var script = f.Chosen;
        if (script is null || Bare(script.CaptureId) != Bare(capture.Id))
        {
            if (f.Scripts.FirstOrDefault(s => s.Status == "ready") is { } ready)
                return Decision(Command("choose-script", "composer", "ChooseScript", p.Id, new() { ["CorrelationId"] = p.Id, ["TenantId"] = p.TenantId, ["ScriptId"] = ready.Id }),
                    "a script of the recording is ready");
            if (f.Scripts.Any(s => s.Status == "pending")) return Decision(null, "the script is being written", busy: "script");
            if (f.Scripts.Count > 0) return Decision(null, "the script of the recording failed");
            // The brief in words draft-script takes: its summary, else its request; never cut to fit.
            string[] words = [p.Brief?.Summary?.Trim() ?? string.Empty, p.Brief?.Request?.Trim() ?? string.Empty];
            if (words.FirstOrDefault(w => w.Length is >= MinIntent and <= MaxIntent) is not { } intent)
                return Decision(null, words.Any(w => w.Length > MaxIntent) ? "the brief is too long to write a script from" : "the brief is too short to write a script from");
            var id = ScriptIdOf(p.Id, capture.Id);
            // In the language and tone of the script it replaces, when there is one: the person chose those once already.
            var draft = new Dictionary<string, object?>
            {
                ["CorrelationId"] = id, ["TenantId"] = p.TenantId, ["ProjectId"] = p.ProjectId, ["CaptureId"] = capture.Id, ["Intent"] = intent,
                ["Language"] = script?.Language is { Length: > 0 } language ? language : p.Language ?? "en"
            };
            if (!string.IsNullOrWhiteSpace(script?.Tone)) draft["Tone"] = script.Tone;
            return Decision(Command("draft-script", "screenwriter", "DraftScript", id, draft), "the footage has no script of its own");
        }
        if (script.Status == "pending") return Decision(null, "the script is being written", busy: "script");
        if (script.Status != "ready") return Decision(null, "the chosen script failed");
        // 3. The voice: a take of the chosen script, chosen. Choosing a script clears the take, so a chosen take is this script's.
        if (string.IsNullOrWhiteSpace(p.NarrationId))
        {
            if (script.TakeId is { Length: > 0 } take)
            {
                if (script.TakeHandling?.Status == "completed")
                    return Decision(Command("choose-narration", "composer", "ChooseNarration", p.Id, new() { ["CorrelationId"] = p.Id, ["TenantId"] = p.TenantId, ["NarrationId"] = take }),
                        "the take is spoken");
                if (script.TakeHandling?.Status == "failed") return Decision(null, "the take failed");
                return Decision(null, "the take is being spoken", busy: "voice");
            }
            if (!f.VoiceChosen) return Decision(null, "waiting for a voice", "voice");
            var takeId = TakeIdOf(p.Id, script.Id);
            return Decision(Command("narrate-script", "generator", "NarrateScript", takeId,
                new() { ["CorrelationId"] = takeId, ["TenantId"] = p.TenantId, ["ProjectId"] = p.ProjectId, ["ScriptId"] = script.Id, ["ProductionId"] = p.Id }),
                "the script is ready and a voice is chosen");
        }
        // 4. The video.
        var render = RenderIdOf(p.Id, capture.Id, script.Id, p.NarrationId);
        return Decision(Command("render-production", "renderer", "RenderProduction", render, new() { ["CorrelationId"] = render, ["TenantId"] = p.TenantId, ["ProjectId"] = p.ProjectId, ["ProductionId"] = p.Id }),
            "footage, script and voice are chosen");
    }

    /// <summary>
    /// One of the flow's steps sent by anyone but the flow while Sudio is making the video (Sudio.Docs#140): refused, so nothing is paid for twice
    /// and the footage is never cut before its script and voice. Null when it may go ahead: the command touches no production in flow (another
    /// recording, no recording asked for), the flow waits on the person or has stopped, or the command IS the flow's next step. A director that
    /// did not wait is what this is for: on 2026-10-22 one rendered the footage alone, and one wrote and spoke a second script.
    /// </summary>
    /// <param name="production">The production when the caller has read it already (render-production's edge, which waits for it to settle).</param>
    public async Task<string?> UnderWayAsync(string schema, JsonObject data, string tenantId, IDataReader reader, ProductionDto? production)
    {
        if (!Guarded.Contains(schema)) return null;
        string? Str(string key) => data[key] is JsonValue v && v.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text) ? text.Trim() : null;
        // The production whose flow the command would touch, and the recording it is about when it names one.
        var productionId = schema is "render-production" or "narrate-script" ? Str("ProductionId") : schema == "draft-script" ? null : Str("CorrelationId");
        var capture = schema == "draft-script" ? Str("CaptureId") : null;
        if (schema == "narrate-script" && Str("ScriptId") is { } scriptId)
        {
            // As narrate-script's edge reads it: lower-cased.
            var (okScript, script) = await reader.TryGetScriptAsync(tenantId, scriptId.ToLowerInvariant());
            if (!okScript) return "The script store could not be read; try again.";
            capture = script?.CaptureId;
        }
        if (productionId is null && capture is not null)
        {
            var (okCapture, recording) = await reader.TryGetAssetAsync(tenantId, $"asset://capture/{Bare(capture)}");
            if (!okCapture) return "The asset store could not be read; try again.";
            productionId = recording?.ForProductionId;
        }
        if (production is null)
        {
            var (okProduction, read) = await FlowLanes.ProductionAsync(reader, tenantId, productionId);
            if (!okProduction) return "The production store could not be read; try again.";
            if (read is null) return null;
            production = read;
        }
        var (ok, facts) = await ReadAsync(reader, tenantId, production);
        if (!ok) return "The store could not be read; try again.";
        if (facts is null || capture is not null && Bare(capture) != Bare(facts.Capture.Id)) return null;
        var decision = Next(facts);
        // The voice is the person's (Sudio.Docs#140, the owner's decision): while the video waits for it, a take in a voice nobody chose is
        // refused, and the fix named. On sudio.io the director, told the video waits for a voice, picked one itself and narrated.
        if (decision.WaitingFor == "voice" && capture is not null && string.Equals(schema, "narrate-script", StringComparison.OrdinalIgnoreCase))
            return $"VOICE_NOT_CHOSEN: production {production.Id}'s video waits for the person to choose its voice, and this take would speak its script in a voice they did not choose. Ask them which voice (list-voice-profiles names the voices), then send choose-voice with CorrelationId = {production.Id} and Voice = the voice they named (or Profile = a voice profile's key): Sudio then speaks the script and makes the video by itself.";
        if (!decision.Moving || decision.Next is { } next && string.Equals(next.Schema, schema, StringComparison.OrdinalIgnoreCase) && FlowLanes.Same(next, data)) return null;
        return $"FLOW_UNDER_WAY: Sudio is making this production's video from the recording asked for it ({decision.Why}) and sends {schema} itself: sent now it would be done twice, or cut the footage before its script and voice. Tell the person it is under way and send nothing for it; get-production's flow says how it stands, and these steps are free again once it has stopped; while it waits for the person's voice, choose-voice with their choice is the way on.";
    }

    private static FlowStep Command(string schema, string source, string type, string correlationId, Dictionary<string, object?> data) => new(schema, source, type, correlationId, data);

    /// <summary>A capture's bare id, lower-cased, whether written asset://capture/{id} or {id}: a script keeps its CaptureId as it was sent.</summary>
    public static string Bare(string? id)
    {
        var s = (id ?? string.Empty).Trim().ToLowerInvariant();
        return s.StartsWith("asset://capture/", StringComparison.Ordinal) ? s["asset://capture/".Length..] : s;
    }

    /// <summary>The script written for a recording of a production: one id, so it is drafted once (a second draft-script while it is pending fails it).</summary>
    public static string ScriptIdOf(string productionId, string captureId) => FlowLanes.NameBased($"sudio:script-of:{productionId.Trim().ToLowerInvariant()}:{Bare(captureId)}");

    public static string TakeIdOf(string productionId, string scriptId) => FlowLanes.NameBased($"sudio:take-of:{productionId.Trim().ToLowerInvariant()}:{scriptId.Trim().ToLowerInvariant()}");

    public static string RenderIdOf(string productionId, string captureId, string scriptId, string narrationId) =>
        FlowLanes.NameBased($"sudio:render-of:{productionId.Trim().ToLowerInvariant()}:{Bare(captureId)}:{scriptId.Trim().ToLowerInvariant()}:{narrationId.Trim().ToLowerInvariant()}");
}
