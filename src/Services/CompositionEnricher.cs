using System.Text.Json;
using System.Text.Json.Nodes;
using CloudEventData;
using Contracts;
using Contracts.Model;
using Contracts.Model.Accounting;
using Contracts.Model.Composing;
using Services.Queries;

namespace Services;

/// <summary>
/// Components never read each other's state: the edge copies what a command needs from the read models into the command.
/// The Renderer renders a PRODUCTION as composed now: the composition (footage, music, preset, intro card, and, when a script is
/// chosen, its scenes with the chosen narration take's assets and measured durations) comes from the Composer's production
/// document, the ScreenWriter's script and the Generator's narrations; every asset named must belong to the production's PROJECT
/// (its library). The Designer's card takes the project's BRAND KIT (accent, logo, the product's name) when the agent omits them,
/// so every production of a platform opens the same way. Fail-closed: no production, no footage, a script written for another
/// capture, a take with a scene still pending, a logo that is not a ready image of the project = the command is refused here
/// with the fix spelled out, never queued.
/// </summary>
public static partial class CompositionEnricher
{
    public const string Schema = "render-production";
    public const string NarrationChoiceSchema = "choose-narration";
    public const string ScriptSchema = "draft-script";
    public const string NarrationSchema = "narrate-script";
    /// <summary>One sentence in one voice, before a whole script is bought (2026-09-22).</summary>
    public const string PreviewSchema = "preview-voice";
    /// <summary>The organisation's own voice (2026-09-22): the edge says by name which knob a provider will not take; the aggregate would refuse in silence.</summary>
    public const string SetVoiceProfileSchema = "set-voice-profile";
    public const string RemoveSchema = "remove-asset";
    public const string CardSchema = "design-card";
    /// <summary>A look of the platform's own, written from a brief (2026-09-12): the door for a platform none of the studio's four fits.</summary>
    public const string LookSchema = "design-look";
    public const string BrandSchema = "set-brand";
    public const string ArchiveSchema = "archive-production";
    /// <summary>A new name for a project or one video (2026-09-17): the aggregate is silent on a no-op, so the edge says which one it would have been.</summary>
    public const string RenameProjectSchema = "rename-project";
    public const string DefaultProjectSchema = "set-default-project";
    public const string RenameProductionSchema = "rename-production";
    /// <summary>A video varied from another (2026-09-16): BasedOn is checked here, the brief is the agent's to record.</summary>
    public const string StartSchema = "start-production";
    /// <summary>Bring your own video (2026-09-16): a finished MP4 declared as a production's render; a finished script handed over.</summary>
    public const string AdoptSchema = "adopt-render";
    public const string SubmitSchema = "submit-script";
    /// <summary>The person's own subtitle track on a render they brought in (2026-09-18).</summary>
    public const string AttachSchema = "attach-captions";
    /// <summary>The moment of a render's poster, chosen by the person (2026-10-16, Sudio.Docs#9): the Renderer needs the render's video and length.</summary>
    public const string ChoosePosterSchema = "choose-poster";
    /// <summary>A recording brought in WITH its own recorder's steps (2026-09-18): the edge says in words what the aggregate would silently refuse.</summary>
    /// <summary>A supporting asset in a named role (2026-09-18): the edge says why an asset cannot take the role; the aggregate would raise nothing.</summary>
    public const string AttachAssetSchema = "attach-asset";
    public const string WatermarkRole = "watermark";
    /// <summary>The proof sheet of a recording's marks (2026-09-18): the Renderer reads no asset, so the edge hands it the frame and every step that recorded a box.</summary>
    public const string ProofSchema = "proof-marks";
    public const string UploadSchema = "request-upload";
    /// <summary>Several files declared at once, each described when the person said what it is (2026-10-16, Sudio.Docs#118).</summary>
    public const string UploadsSchema = "request-uploads";
    public const string ImportSchema = "import-asset";
    /// <summary>What an asset is to the people who use it (2026-09-18): the module key must be free across every kind, and only the edge can see them all.</summary>
    public const string DescribeSchema = "describe-asset";
    /// <summary>A module named by its KEY instead of its id (2026-09-18): the edge resolves it to the holder before the component sees the command.</summary>
    public const string FootageSchema = "choose-footage";
    public const string PlaceSchema = "place-card";
    public const string IntroSchema = "choose-intro";
    public const string MusicSchema = "change-music";
    public const string CaptionsContentType = "application/x-subrip";
    /// <summary>A WebVTT track (2026-10-16, Sudio.Docs#25): the Composer turns it into SubRip under the render's .srt key when it lands.</summary>
    public const string WebVttContentType = "text/vtt";
    /// <summary>A walkthrough that uploads a file to the site it records (2026-09-16): the steps name library files, the edge resolves them.</summary>
    public const string WalkthroughSchema = "record-walkthrough";
    /// <summary>The same walk with no video (2026-10-04): one still per step, free, to see the real pages before a storyboard is drawn or a recording is paid for. Enriched and refused exactly as the recording is.</summary>
    public const string RehearsalSchema = "rehearse-walkthrough";
    /// <summary>What adopt-render takes: the same two video types the capture upload takes.</summary>
    public static readonly string[] RenderContentTypes = ["video/mp4", "video/webm"];
    public const string PublishSchema = "publish-to-youtube";
    /// <summary>A project handed to a guest by link (2026-09-15): the share record is Accounting's, the checks are the edge's.</summary>
    public const string ShareSchema = "share-project";
    /// <summary>A production's video by link (2026-10-01): the edge proves the production and writes the link id the event carries.</summary>
    public const string ShareProductionSchema = "share-production";
    public const string SendShareSchema = "send-share";
    /// <summary>The person's line on a send-share, in UTF-16 units — the unit Accounting's sanitiser counts, so the schema's bound (code points) never lets through what the email would drop.</summary>
    public const int SendShareMessageMaxLength = 500;
    /// <summary>The words heard in an asset (2026-09-16): the Generator transcribes, the edge keeps the bill sane.</summary>
    public const string TranscribeSchema = "transcribe-asset";
    /// <summary>The janitor's purge (platform scope): enriched only for the derived set — what was made from the asset goes with it.</summary>
    public const string PurgeSchema = "purge-asset";
    /// <summary>A production's storyboard (2026-10-04): drawn by the Generator on the account's own OpenAI key; the edge holds it to the account's settings.</summary>
    public const string StoryboardSchema = "design-storyboard";
    /// <summary>A film's keyframes from the production's ready storyboard (2026-10-08, Synion.Docs#59): the edge stamps everything from that board.</summary>
    public const string KeyframesSchema = "derive-keyframes";
    /// <summary>A production's film from its ready keyframes (2026-10-08, Synion.Docs#60): the edge stamps everything from that board and the account's films model.</summary>
    public const string FilmSchema = "shoot-film";
    public const string StopFilmSchema = "stop-film";
    /// <summary>The clips of a film a production's cut keeps, and the cut itself (2026-10-08, Synion.Docs#61).</summary>
    public const string ChooseClipsSchema = "choose-clips";
    public const string CutFilmSchema = "cut-film";
    /// <summary>The storyboard process manager's (storyboard-pm) check of a storyboard's panels (platform scope): the edge stamps the account's keys.</summary>
    public const string CheckStoryboardSchema = "check-storyboard-design";
    /// <summary>A production's storyboard by link (2026-10-04): the video link's twin, for the newest ready storyboard.</summary>
    public const string ShareStoryboardSchema = "share-storyboard";
    /// <summary>The account's settings per feature (2026-10-04): the catalogue and the bounds are the edge's (FeatureSettings).</summary>
    public const string SetFeatureSettingSchema = "set-feature-setting";
    public const string ClearFeatureSettingSchema = "clear-feature-setting";
    /// <summary>The kinds an agent may ask the words of: footage, an uploaded/imported audio or video, a finished render.</summary>
    public static readonly string[] TranscribableKinds = ["capture", "audio", "render"];
    /// <summary>design-card's Brand line is bounded by its schema; the project's name is cut to fit when it stands in.</summary>
    private const int CardBrandMaxLength = 40;
    /// <summary>
    /// The scene ceiling a submitted script is held to: the ScreenWriter's own <c>Scripts.MaxScenes</c>, raised from 20 to 60 on
    /// 2026-09-17 (the Generator voices 60, the Renderer plans 200). The edge kept refusing at 20 until 2026-09-18, so a drafted
    /// script could run to 60 scenes and a director's own could not. Raise it with the ScreenWriter's, never alone.
    /// 120 since 2026-09-19, with the ScreenWriter's and the Generator's: a supplied script is cut into atomic scenes
    /// because the scene is its unit of substitution and localisation, and two real ones ran to 70 and 71.
    /// </summary>
    public const int MaxScenes = 240;

    /// <summary>The EXPLANATION half of a walkthrough MODULE (2026-09-22): a still frame of the page before the action, carrying the words, the caption and the highlight.</summary>
    private const string RoleExplanation = "explanation";
    /// <summary>The ACTION half: the click or the typing itself, at its own length, language-neutral.</summary>
    private const string RoleAction = "action";
    private static readonly string[] Roles = [RoleExplanation, RoleAction];
    /// <summary>How much of the recording an Explanation is cut: one still frame at InMs, which is the shortest scene the studio cuts. The Renderer holds it for as long as the voice runs.</summary>
    private const int StillMs = 500;
    /// <summary>The words the render DRAWS when they differ from the words the voice READS: the same bound as the narration.</summary>
    private const int CaptionMaxLength = 600;
    /// <summary>One sentence, for hearing a voice before a script is bought (2026-09-22): the Generator's Narrations.PreviewMaxLength.</summary>
    private const int PreviewMaxLength = 300;
    /// <summary>How many steps one scene may mark (2026-09-18): the ScreenWriter's Scripts.MaxEmphasisPerScene and the Renderer's Overlays.MaxMarksPerScene. Raise them together.</summary>
    private const int MaxEmphasisPerScene = 12;
    /// <summary>The least room a mark needs before its step, in ms: the Renderer's Overlays.MinEmphasisSeconds. A marked step closer than this to its scene's start is refused with the fix.</summary>
    private const int MinMarkLeadMs = 300;
    /// <summary>
    /// The shortest scene the Renderer cuts, in ms: its Timeline.MinSceneMs. Until 2026-09-20 the edge said yes to a 460 ms scene
    /// twice (submit-script, then render-production) and the Renderer dropped the cut without a word: a render pending for ever.
    /// </summary>
    private const int MinSceneMs = 500;

    /// <summary>
    /// The commands that name their project by CorrelationId and prove it by nothing else the edge reads (2026-10-15, Sudio.Docs#113):
    /// the Composer finds the project by that id and, when there is none, drops the command without a word after this edge said 201.
    /// A director on a page with no project invented the id of request-upload twice and the person's picture went nowhere. The other
    /// project commands (rename-project, describe-asset, attach-captions, adopt-render, remove-asset) read the project, or the asset
    /// or production that names it, and refuse with the right id already.
    /// </summary>
    public static readonly IReadOnlySet<string> ProjectSchemas = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        UploadSchema, UploadsSchema, ImportSchema, "complete-upload", "archive-project", BrandSchema
    };

    /// <summary>How scenes are joined and pictures move (2026-10-16, Sudio.Docs#120): production settings, checked by their schemas; one thing more here.</summary>
    public const string TransitionsSchema = "set-transitions";
    public const string MotionSchema = "set-motion";

    /// <summary>A scene named twice in set-transitions or set-motion Scenes: the Composer would record neither, so the agent hears which.</summary>
    private static string? CheckSceneLooks(CloudEventRequest ce)
    {
        if (Payload(ce)?["Scenes"] is not JsonArray scenes) return null;
        var twice = scenes.Select(s => Whole(s?["Index"])).Where(i => i is not null).GroupBy(i => i!.Value).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        return twice.Count == 0 ? null : $"Scenes names scene {string.Join(", ", twice)} more than once: one entry per scene (the whole list replaces the scenes' own settings).";
    }

    /// <summary>The commands that make a board the account's day counts (Sudio.Docs#47): a design, a change of panels, keyframes.</summary>
    private static bool MakesBoard(string schemaName) =>
        string.Equals(schemaName, StoryboardSchema, StringComparison.OrdinalIgnoreCase) || PanelSchemas.Contains(schemaName) || string.Equals(schemaName, KeyframesSchema, StringComparison.OrdinalIgnoreCase);

    /// <summary>Returns an error message to refuse with, or null when the envelope now carries what the component needs.</summary>
    /// <param name="documents">Reads a stored document back (2026-10-16, Sudio.Docs#30): a transcript's words for the writer. Null = none can be read here.</param>
    public static async Task<string?> EnrichAsync(string? schemaName, CloudEventRequest ce, string tenantId, IDataReader reader, AppSettings? settings = null, CompositionExpectations? expectations = null, IStoredDocuments? documents = null)
    {
        if (schemaName is not null && ProjectSchemas.Contains(schemaName) && await CheckProjectAsync(schemaName, ce, tenantId, reader, settings, expectations) is { } noProject) return noProject;
        // While Sudio carries a production on (its video from a recording, Sudio.Docs#140; its board from a rehearsal, #51), the lane's steps
        // are Sudio's alone. render-production asks after its production has settled, with the production it read.
        if (schemaName is not null && !string.Equals(schemaName, Schema, StringComparison.OrdinalIgnoreCase)
            && await FlowLanes.UnderWayAsync(schemaName, Payload(ce), tenantId, reader) is { } underWay) return underWay;
        if (string.Equals(schemaName, ShareSchema, StringComparison.OrdinalIgnoreCase)) return await EnrichShareAsync(ce, tenantId, reader, settings);
        if (string.Equals(schemaName, ShareProductionSchema, StringComparison.OrdinalIgnoreCase)) return await EnrichShareProductionAsync(ce, tenantId, reader, settings);
        if (string.Equals(schemaName, SendShareSchema, StringComparison.OrdinalIgnoreCase)) return await EnrichSendShareAsync(ce, tenantId, reader, settings);
        if (string.Equals(schemaName, ShareStoryboardSchema, StringComparison.OrdinalIgnoreCase)) return await EnrichShareStoryboardAsync(ce, tenantId, reader, settings);
        // A board is made under the account's day (Sudio.Docs#47): its check and its hold are one step, never two commands' at once.
        using var day = expectations is not null && schemaName is not null && MakesBoard(schemaName) ? await expectations.BoardDayAsync(tenantId) : null;
        if (string.Equals(schemaName, StoryboardSchema, StringComparison.OrdinalIgnoreCase)) return await EnrichStoryboardAsync(ce, tenantId, reader, settings, expectations);
        if (schemaName is not null && PanelSchemas.Contains(schemaName)) return await EnrichPanelsAsync(schemaName, ce, tenantId, reader, settings, expectations);
        if (schemaName is not null && BoardFactSchemas.Contains(schemaName)) return await EnrichBoardFactAsync(schemaName, ce, tenantId, reader, expectations);
        if (string.Equals(schemaName, KeyframesSchema, StringComparison.OrdinalIgnoreCase)) return await EnrichKeyframesAsync(ce, tenantId, reader, settings, expectations);
        if (string.Equals(schemaName, FilmSchema, StringComparison.OrdinalIgnoreCase)) return await EnrichFilmAsync(ce, tenantId, reader, settings);
        if (string.Equals(schemaName, MakeFilmSchema, StringComparison.OrdinalIgnoreCase)) return await EnrichMakeFilmAsync(ce, tenantId, reader, settings, expectations);
        if (string.Equals(schemaName, StopFilmSchema, StringComparison.OrdinalIgnoreCase)) return await CheckStopFilmAsync(ce, tenantId, reader);
        if (string.Equals(schemaName, ChooseClipsSchema, StringComparison.OrdinalIgnoreCase)) return await CheckChooseClipsAsync(ce, tenantId, reader);
        if (string.Equals(schemaName, CutFilmSchema, StringComparison.OrdinalIgnoreCase)) return await EnrichCutFilmAsync(ce, tenantId, reader, settings, expectations);
        if (string.Equals(schemaName, CheckStoryboardSchema, StringComparison.OrdinalIgnoreCase)) return await EnrichCheckStoryboardAsync(ce, tenantId, reader);
        if (string.Equals(schemaName, SetFeatureSettingSchema, StringComparison.OrdinalIgnoreCase)) return await CheckFeatureSettingAsync(ce, clearing: false, settings, tenantId, reader);
        if (string.Equals(schemaName, ClearFeatureSettingSchema, StringComparison.OrdinalIgnoreCase)) return await CheckFeatureSettingAsync(ce, clearing: true, settings, tenantId, reader);
        if (string.Equals(schemaName, PublishSchema, StringComparison.OrdinalIgnoreCase)) return await EnrichPublishAsync(ce, tenantId, reader, settings);
        if (string.Equals(schemaName, ScriptSchema, StringComparison.OrdinalIgnoreCase)) return await EnrichScriptAsync(ce, tenantId, reader, settings, documents);
        if (string.Equals(schemaName, NarrationSchema, StringComparison.OrdinalIgnoreCase)) return await EnrichNarrationAsync(ce, tenantId, reader, settings);
        if (string.Equals(schemaName, PreviewSchema, StringComparison.OrdinalIgnoreCase)) return await EnrichPreviewAsync(ce, tenantId, reader, settings);
        if (string.Equals(schemaName, SetVoiceProfileSchema, StringComparison.OrdinalIgnoreCase)) return CheckVoiceProfile(ce);
        if (string.Equals(schemaName, RemoveSchema, StringComparison.OrdinalIgnoreCase)) return await EnrichRemoveAsync(ce, tenantId, reader);
        if (string.Equals(schemaName, PurgeSchema, StringComparison.OrdinalIgnoreCase)) return await EnrichPurgeAsync(ce, reader);
        if (string.Equals(schemaName, TranscribeSchema, StringComparison.OrdinalIgnoreCase)) return await EnrichTranscribeAsync(ce, tenantId, reader, settings);
        if (string.Equals(schemaName, CardSchema, StringComparison.OrdinalIgnoreCase)) return await EnrichCardAsync(ce, tenantId, reader);
        if (string.Equals(schemaName, LookSchema, StringComparison.OrdinalIgnoreCase)) return await EnrichLookAsync(ce, tenantId, reader, settings);
        if (string.Equals(schemaName, BrandSchema, StringComparison.OrdinalIgnoreCase)) return await CheckBrandAsync(ce, tenantId, reader);
        if (string.Equals(schemaName, ArchiveSchema, StringComparison.OrdinalIgnoreCase)) return await EnrichArchiveAsync(ce, tenantId, reader);
        if (string.Equals(schemaName, RenameProjectSchema, StringComparison.OrdinalIgnoreCase)) return await CheckRenameProjectAsync(ce, tenantId, reader);
        if (string.Equals(schemaName, DefaultProjectSchema, StringComparison.OrdinalIgnoreCase)) return await CheckDefaultProjectAsync(ce, tenantId, reader, settings, expectations);
        if (string.Equals(schemaName, RenameProductionSchema, StringComparison.OrdinalIgnoreCase)) return await CheckRenameProductionAsync(ce, tenantId, reader);
        if (string.Equals(schemaName, StartSchema, StringComparison.OrdinalIgnoreCase)) return await EnrichStartAsync(ce, tenantId, reader);
        if (string.Equals(schemaName, AdoptSchema, StringComparison.OrdinalIgnoreCase)) return await EnrichAdoptAsync(ce, tenantId, reader);
        if (string.Equals(schemaName, AttachSchema, StringComparison.OrdinalIgnoreCase)) return await EnrichAttachAsync(ce, tenantId, reader);
        if (string.Equals(schemaName, ChoosePosterSchema, StringComparison.OrdinalIgnoreCase)) return await EnrichChoosePosterAsync(ce, tenantId, reader);
        if (string.Equals(schemaName, AttachAssetSchema, StringComparison.OrdinalIgnoreCase)) return await EnrichAttachAssetAsync(ce, tenantId, reader);
        if (string.Equals(schemaName, ProofSchema, StringComparison.OrdinalIgnoreCase)) return await EnrichProofAsync(ce, tenantId, reader);
        if (string.Equals(schemaName, UploadSchema, StringComparison.OrdinalIgnoreCase)) return await CheckUploadAsync(ce, tenantId, reader, settings) ?? CheckImportedSteps(ce);
        if (string.Equals(schemaName, UploadsSchema, StringComparison.OrdinalIgnoreCase)) return await EnrichUploadsAsync(ce, tenantId, reader, settings);
        if (string.Equals(schemaName, ImportSchema, StringComparison.OrdinalIgnoreCase)) return CheckImportedSteps(ce);
        if (string.Equals(schemaName, DescribeSchema, StringComparison.OrdinalIgnoreCase)) return await EnrichDescribeAsync(ce, tenantId, reader);
        if (string.Equals(schemaName, FootageSchema, StringComparison.OrdinalIgnoreCase)) return await EnrichKeyedAsync(ce, tenantId, reader, "CaptureId", "CaptureKey", "capture");
        if (string.Equals(schemaName, PlaceSchema, StringComparison.OrdinalIgnoreCase)) return await EnrichKeyedAsync(ce, tenantId, reader, "AssetId", "Key", "clip");
        if (string.Equals(schemaName, IntroSchema, StringComparison.OrdinalIgnoreCase)) return await EnrichKeyedAsync(ce, tenantId, reader, "IntroAssetId", "IntroKey", "clip");
        if (string.Equals(schemaName, MusicSchema, StringComparison.OrdinalIgnoreCase)) return await EnrichKeyedAsync(ce, tenantId, reader, "MusicAssetId", "MusicKey", "audio");
        if (string.Equals(schemaName, SubmitSchema, StringComparison.OrdinalIgnoreCase)) return await EnrichSubmitAsync(ce, tenantId, reader);
        if (string.Equals(schemaName, TransitionsSchema, StringComparison.OrdinalIgnoreCase) || string.Equals(schemaName, MotionSchema, StringComparison.OrdinalIgnoreCase)) return CheckSceneLooks(ce);
        if (string.Equals(schemaName, CompositionExpectations.ReviseSchema, StringComparison.OrdinalIgnoreCase)) return await CheckReviseSceneAsync(ce, tenantId, reader);
        if (string.Equals(schemaName, NarrationChoiceSchema, StringComparison.OrdinalIgnoreCase)) return await CheckChooseNarrationAsync(ce, tenantId, reader, settings, expectations);
        if (string.Equals(schemaName, WalkthroughSchema, StringComparison.OrdinalIgnoreCase) || string.Equals(schemaName, RehearsalSchema, StringComparison.OrdinalIgnoreCase)) return await EnrichWalkthroughAsync(ce, tenantId, reader, string.Equals(schemaName, RehearsalSchema, StringComparison.OrdinalIgnoreCase), settings, expectations);
        if (!string.Equals(schemaName, Schema, StringComparison.OrdinalIgnoreCase)) return null;

        var data = Payload(ce);
        if (data is null) return "The payload is not a JSON object.";
        var productionId = Text(data["ProductionId"])?.Trim().ToLowerInvariant();
        if (productionId is null || !Guid.TryParse(productionId, out _)) return "ProductionId must be the production's uuid (start-production's CorrelationId).";
        var (okProduction, production) = await reader.TryGetProductionAsync(tenantId, productionId);
        if (!okProduction) return "The production store could not be read; try again.";
        if (production is null) return $"No production '{productionId}' for this tenant: start-production inside the project first (list-productions shows the project's videos).";
        var (expected, budgetMs, unreached) = await ReachExpectedAsync(production, tenantId, reader, settings, expectations);
        if (unreached is not null) return unreached;
        production = expected!;
        var (settled, repeats, unsettled) = await SettleAsync(production, tenantId, reader, settings, budgetMs, render => !Films.IsCut(render));
        if (unsettled is not null) return unsettled;
        if (repeats is not null) return Unchanged(repeats, production);
        production = settled!;
        if (await FlowLanes.UnderWayAsync(Schema, data, tenantId, reader, production) is { } early) return early;
        var projectId = Text(data["ProjectId"])?.Trim().ToLowerInvariant();
        if (projectId is not null && !string.Equals(projectId, production.ProjectId, StringComparison.OrdinalIgnoreCase))
            return $"ProjectId does not match: production '{productionId}' belongs to project '{production.ProjectId}'.";
        if (string.Equals(production.Status, "archived", StringComparison.OrdinalIgnoreCase))
            return $"Production '{productionId}' is archived: it takes no more changes and cannot be rendered again. Start a new production (start-production) for a new cut.";
        var (ok, project) = await reader.TryGetProjectAsync(tenantId, production.ProjectId);
        if (!ok) return "The project store could not be read; try again.";
        if (project is null) return $"No project '{production.ProjectId}' for this tenant.";
        if (!project.IsActive) return "The project is archived; nothing can be rendered.";
        // A production of pictures and clips (2026-10-16, Sudio.Docs#120) is cut from its chosen script alone: footage or a script, never neither.
        if (string.IsNullOrWhiteSpace(production.FootageAssetId) && string.IsNullOrWhiteSpace(production.ScriptId))
            return "The production has nothing to cut yet: choose-footage (CorrelationId = the production id) with a READY recording of the project, or choose-script with a script of the project's pictures and clips (submit-script, each scene naming its SourceAssetId).";
        // The brief is the prompt that made the video, kept (2026-09-16). Nothing renders without it: it is what the
        // person reads later, what a colleague they share the project with reads, and what the next video starts from.
        if (production.Brief is null)
            return "This production has no brief yet: record-brief (CorrelationId = the production id) with the person's Request in their words, your Summary (goal and audience, start URL and flow, the choices you made and why) and the Decisions so far. The brief is what the person and anyone they share the project with read on the production page, and what a new video is started from — nothing renders without it.";

        var composition = new JsonObject
        {
            ["FootageAssetId"] = production.FootageAssetId,
            ["MusicAssetId"] = production.MusicAssetId,
            ["Preset"] = string.IsNullOrWhiteSpace(production.Preset) ? "clean" : production.Preset
        };
        // What this render is a cut OF (2026-09-25): the Renderer records it and the Synchroniser compares it with the production's.
        if (production.Revision is { } revision) composition["Revision"] = revision;
        if (!string.IsNullOrWhiteSpace(production.IntroAssetId))
        {
            var refusal = await EnrichIntroAsync(composition, production, tenantId, reader);
            if (refusal is not null) return refusal;
        }
        if (await EnrichWatermarkAsync(composition, production, tenantId, reader) is { } unmarked) return unmarked;
        // What the render draws OVER the footage (set-overlays) is made from the SCRIPT — its narration and its
        // emphasisStep — so without one there is nothing to draw and the agent hears why rather than getting a
        // render that silently ignored what it asked for.
        if ((production.Captions || production.Emphasis) && string.IsNullOrWhiteSpace(production.ScriptId))
            return "This production draws captions or click marks over the footage (set-overlays), and both are made from the script's scenes: choose-script first (draft-script from this capture if it has none), or set-overlays with Captions false and Emphasis false to render without them.";
        if (!string.IsNullOrWhiteSpace(production.ScriptId))
        {
            var refusal = await EnrichScenesAsync(composition, production, tenantId, reader);
            if (refusal is not null) return refusal;
        }
        // Every card the cut carries, checked the way the intro is and copied in playing order. A card placed at a
        // scene the chosen script does not have is refused here rather than silently dropped by the Renderer.
        var scenes = (composition["Scenes"] as JsonArray)?.Select(s => s?["Index"]?.GetValue<int>()).Where(i => i is not null).Select(i => i!.Value).ToHashSet() ?? [];
        if (await EnrichPlacementsAsync(composition, production, tenantId, reader, scenes, "the chosen script has no scene {0}: get-script shows the scenes") is { } misplaced) return misplaced;
        // The mark is drawn in the product's own colour, the way the card is painted in it.
        if (production.Emphasis && !string.IsNullOrWhiteSpace(project.Accent)) composition["Accent"] = project.Accent;
        data["ProjectId"] = production.ProjectId;
        data["Composition"] = composition;
        ce.Data = data;
        return null;
    }

    /// <summary>The supporting assets in a named role (2026-09-18, #5), checked the way the intro is: the watermark must still be a ready image of this project.</summary>
    private static async Task<string?> EnrichWatermarkAsync(JsonObject composition, ProductionDto production, string tenantId, IDataReader reader)
    {
        if (production.Attachments.FirstOrDefault(a => string.Equals(a.Role, WatermarkRole, StringComparison.OrdinalIgnoreCase)) is not { } mark) return null;
        var (okMark, image) = await reader.TryGetAssetAsync(tenantId, mark.AssetId.Trim().ToLowerInvariant());
        if (!okMark) return "The asset store could not be read; try again.";
        if (WatermarkRefusal(image, mark.AssetId, production.ProjectId) is { } notUsable) return $"{notUsable} attach-asset Role watermark with another image, or detach-asset Role watermark to render without one.";
        composition["Watermark"] = new JsonObject { ["AssetId"] = image!.Id, ["Corner"] = mark.Corner, ["Scale"] = mark.Scale, ["Opacity"] = mark.Opacity };
        return null;
    }

    /// <summary>
    /// Every card the cut carries, checked the way the intro is and copied in playing order. A card placed at a scene the cut does not
    /// have is refused here rather than silently dropped by the Renderer; <paramref name="noScene"/> says why in the cut's own words ({0} = the scene).
    /// </summary>
    private static async Task<string?> EnrichPlacementsAsync(JsonObject composition, ProductionDto production, string tenantId, IDataReader reader, IReadOnlySet<int> scenes, string noScene)
    {
        if (production.Placements.Count == 0) return null;
        var placed = new JsonArray();
        foreach (var card in production.Placements)
        {
            var id = card.AssetId.Trim().ToLowerInvariant();
            var (okCard, asset) = await reader.TryGetAssetAsync(tenantId, id);
            if (!okCard) return "The asset store could not be read; try again.";
            if (asset is null || !string.Equals(asset.Kind, "clip", StringComparison.OrdinalIgnoreCase) || !string.Equals(asset.ProjectId, production.ProjectId, StringComparison.OrdinalIgnoreCase))
                return $"The card placed at '{Where(card)}' is not a clip of this project: place-card with one of this project's clips (design-card, or request-upload kind clip), or remove-card to take it out.";
            if (!string.Equals(asset.Status, "ready", StringComparison.OrdinalIgnoreCase))
                return $"The card placed at '{Where(card)}' is not ready yet (or failed): wait for get-asset to say ready, place another, or remove-card to render without it.";
            if (card.SceneIndex is { } index && !scenes.Contains(index))
                return $"A card is placed at '{Where(card)}', but {string.Format(System.Globalization.CultureInfo.InvariantCulture, noScene, index)}, or remove-card and place it at the start or the end instead.";
            placed.Add(new JsonObject { ["AssetId"] = id, ["At"] = card.At, ["SceneIndex"] = card.SceneIndex, ["VoiceFromStart"] = card.VoiceFromStart });
        }
        composition["Placements"] = placed;
        return null;
    }

    /// <summary>A film's voice (2026-10-19, Synion.Docs#61 slice 2): its script, each kept clip's scene in it, and the chosen take's narration of each scene (none when no take is chosen).</summary>
    private sealed record FilmVoice(string ScriptId, string? NarrationId, IReadOnlyDictionary<string, Contracts.Model.Writing.SceneDto> SceneByClip, IReadOnlyDictionary<int, AssetDto> NarrationByScene);

    /// <summary>
    /// The voice cut-film lays under the clips: the production's chosen script when it is a script of the cut (a scene for every kept
    /// clip), and its chosen take, read as render-production reads one. A script of anything else (a recording's, an earlier film's)
    /// leaves the cut silent; one that voices some kept clips but not all is refused in words, with the two ways out.
    /// </summary>
    private static async Task<(string? Refusal, FilmVoice? Voice)> FilmVoiceAsync(ProductionDto production, IReadOnlyList<FilmClipDto> kept, string tenantId, IDataReader reader)
    {
        if (string.IsNullOrWhiteSpace(production.ScriptId)) return (null, null);
        var scriptId = production.ScriptId.Trim().ToLowerInvariant();
        var (ok, script) = await reader.TryGetScriptAsync(tenantId, scriptId);
        if (!ok) return ("The script store could not be read; try again.", null);
        if (script is null || !string.Equals(script.ProjectId, production.ProjectId, StringComparison.OrdinalIgnoreCase)) return (null, null);
        var sceneByClip = Films.ScenesOf(script, kept);
        if (sceneByClip.Count == 0) return (null, null);
        if (!string.Equals(script.Status, "ready", StringComparison.OrdinalIgnoreCase))
            return ($"The film's chosen script '{scriptId}' is not ready yet: wait for get-script to say ready, then cut-film again.", null);
        var unvoiced = kept.Where(c => !sceneByClip.ContainsKey(c.AssetId!.Trim().ToLowerInvariant())).Select(c => c.Index).ToList();
        if (unvoiced.Count > 0)
            return ($"SCRIPT_NOT_OF_CUT: the chosen script '{scriptId}' says the words of some clips this cut keeps, but not of clip(s) {string.Join(", ", unvoiced)}. Write the film's script again (submit-script with FilmId), choose it and voice it (choose-script, narrate-script, choose-narration), or leave those clips out (choose-clips).", null);
        if (string.IsNullOrWhiteSpace(production.NarrationId)) return (null, new FilmVoice(scriptId, null, sceneByClip, new Dictionary<int, AssetDto>()));
        var narrationId = production.NarrationId.Trim().ToLowerInvariant();
        var (_, take, noTake) = await ReadTakeAsync(production.ProjectId, narrationId, scriptId, sceneByClip.Values.OrderBy(sc => sc.Index).ToList(), tenantId, reader);
        return noTake is not null ? (noTake, null) : (null, new FilmVoice(scriptId, narrationId, sceneByClip, take!));
    }

    /// <summary>
    /// cut-film (2026-10-08, Synion.Docs#61): the production's newest film cut from the clips it keeps. Waits for the changes this edge
    /// forwarded and refuses a cut that would repeat the newest one, as render-production does; refuses in words when there is nothing to
    /// cut: BRIEF_REQUIRED (nothing renders without a brief), NO_FILM, FILM_SHOOTING, NO_CLIPS. Then everything the Renderer needs is stamped, whatever a caller sent: ProjectId, FilmId, the kept clips in panel order
    /// (each its index, asset, measured length and panel's words) and the production's music, look, cards and watermark. THE VOICE
    /// (2026-10-19, slice 2): when the production's chosen script is the film's (a scene for each kept clip: submit-script with FilmId),
    /// each clip carries its scene's words and, with a chosen take, its narration, as a render's scenes do; a script of anything else
    /// leaves the cut silent, and a film without a voice has its words burned on the picture, as every video without one.
    /// </summary>
    private static async Task<string?> EnrichCutFilmAsync(CloudEventRequest ce, string tenantId, IDataReader reader, AppSettings? settings, CompositionExpectations? expectations)
    {
        var data = Payload(ce);
        if (data is null) return "The payload is not a JSON object.";
        if (NotText(data, ["CorrelationId", "ProductionId"]) is { } notText) return notText;
        foreach (var filled in new[] { "ProjectId", "FilmId", "Clips", "Composition" }) data.Remove(filled);
        var renderId = Str(data, "CorrelationId")?.ToLowerInvariant();
        if (renderId is null || !Guid.TryParse(renderId, out _)) return "CorrelationId must be a fresh UUID you mint: it becomes the cut's id, asset://render/{CorrelationId} (get-asset).";
        var productionId = Str(data, "ProductionId")?.ToLowerInvariant();
        if (productionId is null || !Guid.TryParse(productionId, out _)) return "ProductionId must be the production's uuid: the production whose film is cut.";
        var (okProduction, production) = await reader.TryGetProductionAsync(tenantId, productionId);
        if (!okProduction) return "The production store could not be read; try again.";
        if (production is null) return $"No production '{productionId}' for this tenant: list-productions shows the project's videos and storyboards.";
        // The film first (Copilot's review of Synion.Api#77): a new film does not move the production's revision, so a cut is the same
        // cut only when it is of the same film as well as of the same revision.
        var films = await reader.TryGetAssetsAsync(tenantId, production.ProjectId, productionId, Films.Kind, null, 1, null, null, null);
        if (!films.Success) return "The asset store could not be read; try again.";
        if (films.Assets.FirstOrDefault(f => f.PurgedAt is null) is not { Film: not null } film)
            return "NO_FILM: this production has no film to cut. Shoot it first (shoot-film, from its ready keyframes; get-production filmAction says what to send), then cut it.";
        if (string.Equals(film.Status, "pending", StringComparison.OrdinalIgnoreCase))
            return $"FILM_SHOOTING: this production's film is being shot now ({film.Id}): wait for it to finish (get-asset; get-production film), then cut it.";
        var (expected, budgetMs, unreached) = await ReachExpectedAsync(production, tenantId, reader, settings, expectations);
        if (unreached is not null) return unreached;
        production = expected!;
        var (settled, repeats, unsettled) = await SettleAsync(production, tenantId, reader, settings, budgetMs,
            render => string.Equals(render.FootageAssetId, film.Id, StringComparison.OrdinalIgnoreCase));
        if (unsettled is not null) return unsettled;
        if (repeats is not null) return Unchanged(repeats, production).Replace("send render-production again", "send cut-film again", StringComparison.Ordinal);
        production = settled!;
        if (string.Equals(production.Status, "archived", StringComparison.OrdinalIgnoreCase))
            return $"Production '{productionId}' is archived: it takes no more changes and cannot be cut again. Start a new production for a new cut.";
        var (okProject, project) = await reader.TryGetProjectAsync(tenantId, production.ProjectId);
        if (!okProject) return "The project store could not be read; try again.";
        if (project is null || !project.IsActive) return "The project is archived; nothing can be rendered.";
        if (production.Brief is null)
            return "BRIEF_REQUIRED: this production has no brief yet: record-brief (CorrelationId = the production id) with the person's Request in their words, your Summary (the film: its story, its storyboard and how it was made) and the Decisions so far, then send cut-film again. Nothing renders without a brief: it is what the person and anyone they share the project with read on the production page.";
        var kept = Films.KeptIn(film, production);
        if (kept.Count == 0)
            return Films.Cuttable(film).Count == 0
                ? $"NO_CLIPS: no clip of film '{film.CorrelationId}' was shot, so there is nothing to cut. Shoot the missing clips (shoot-film with BasedOnFilmId), then cut it."
                : $"NO_CLIPS: none of the clips this production keeps (choose-clips) is a shot clip of film '{film.CorrelationId}' any more. Choose the clips again (choose-clips), then cut it.";

        var (noVoice, voice) = await FilmVoiceAsync(production, kept, tenantId, reader);
        if (noVoice is not null) return noVoice;
        var composition = new JsonObject
        {
            ["MusicAssetId"] = production.MusicAssetId,
            ["Preset"] = string.IsNullOrWhiteSpace(production.Preset) ? "clean" : production.Preset,
            // A film without a voice has its words drawn on the picture, as every video without one; with a voice, Captions alone decides.
            ["BurnCaptions"] = production.Captions || voice?.NarrationId is null
        };
        if (voice is not null)
        {
            composition["ScriptId"] = voice.ScriptId;
            if (voice.NarrationId is not null) composition["NarrationId"] = voice.NarrationId;
        }
        if (production.Revision is { } revision) composition["Revision"] = revision;
        if (!string.IsNullOrWhiteSpace(production.IntroAssetId) && await EnrichIntroAsync(composition, production, tenantId, reader) is { } noIntro) return noIntro;
        if (await EnrichWatermarkAsync(composition, production, tenantId, reader) is { } unmarked) return unmarked;
        if (await EnrichPlacementsAsync(composition, production, tenantId, reader, Enumerable.Range(0, kept.Count).ToHashSet(), $"the film's cut has {kept.Count} scenes, one per kept clip (0 to {kept.Count - 1})") is { } misplaced) return misplaced;
        var clips = new JsonArray();
        foreach (var clip in kept)
        {
            var key = clip.AssetId!.Trim().ToLowerInvariant();
            var entry = new JsonObject { ["Index"] = clip.Index, ["AssetId"] = key, ["DurationMs"] = (int)Math.Min(int.MaxValue, clip.DurationMs!.Value) };
            // The words read are the words heard: the scene's own Caption, else what it says, else the panel's words.
            var scene = voice?.SceneByClip.GetValueOrDefault(key);
            var words = !string.IsNullOrWhiteSpace(scene?.Caption) ? scene!.Caption : !string.IsNullOrWhiteSpace(scene?.Narration) ? scene!.Narration : clip.Words;
            if (!string.IsNullOrWhiteSpace(words)) entry["Caption"] = words.Trim();
            if (scene is not null && voice!.NarrationByScene.TryGetValue(scene.Index, out var spoken))
            {
                entry["NarrationAssetId"] = spoken.Id;
                entry["NarrationDurationMs"] = spoken.Narration!.DurationMs;
            }
            clips.Add(entry);
        }
        data["CorrelationId"] = renderId;
        data["ProductionId"] = productionId;
        data["ProjectId"] = production.ProjectId;
        data["FilmId"] = film.CorrelationId.Trim().ToLowerInvariant();
        data["Clips"] = clips;
        data["Composition"] = composition;
        ce.Data = data;
        return null;
    }

    /// <summary>
    /// choose-clips (2026-10-08, Synion.Docs#61): the clips of the production's NEWEST film, the one cut-film cuts, each a clip that was
    /// shot; the film is stamped when it was left out. A clip named twice is the same choice; one not shot, or another film, is said in words.
    /// </summary>
    private static async Task<string?> CheckChooseClipsAsync(CloudEventRequest ce, string tenantId, IDataReader reader)
    {
        var data = Payload(ce);
        if (data is null) return "The payload is not a JSON object.";
        if (NotText(data, ["CorrelationId", "FilmId"]) is { } notText) return notText;
        var productionId = Str(data, "CorrelationId")?.ToLowerInvariant();
        if (productionId is null || !Guid.TryParse(productionId, out _)) return "CorrelationId must be the production's uuid: the production whose cut keeps these clips.";
        var (okProduction, production) = await reader.TryGetProductionAsync(tenantId, productionId);
        if (!okProduction) return "The production store could not be read; try again.";
        if (production is null) return $"No production '{productionId}' for this tenant: list-productions shows the project's videos and storyboards.";
        if (string.Equals(production.Status, "archived", StringComparison.OrdinalIgnoreCase)) return $"Production '{productionId}' is archived: it takes no more changes.";
        var films = await reader.TryGetAssetsAsync(tenantId, production.ProjectId, productionId, Films.Kind, null, 1, null, null, null);
        if (!films.Success) return "The asset store could not be read; try again.";
        if (films.Assets.FirstOrDefault(f => f.PurgedAt is null) is not { Film: not null } film)
            return "NO_FILM: this production has no film whose clips can be chosen. Shoot it first (shoot-film).";
        if (Str(data, "FilmId")?.ToLowerInvariant() is { Length: > 0 } named && !string.Equals(named, film.CorrelationId, StringComparison.OrdinalIgnoreCase))
            return $"Film '{named}' is not this production's newest film, '{film.CorrelationId}': its cut is cut from that one. Leave FilmId out to choose that film's clips.";
        var shot = Films.Cuttable(film).Select(c => c.Index).ToHashSet();
        if (data["Clips"] is JsonArray listed)
            foreach (var n in listed)
                if (n is JsonValue v && v.TryGetValue<int>(out var i) && i >= 0 && !shot.Contains(i))
                    return $"Clips names clip {i}, and film '{film.CorrelationId}' {((film.Film!.Clips.Any(c => c.Index == i)) ? "did not shoot it" : $"has no clip {i}")}: keep only shot clips ({(shot.Count == 0 ? "none was shot" : string.Join(", ", shot.Order()))}).";
        data["CorrelationId"] = productionId;
        data["FilmId"] = film.CorrelationId.Trim().ToLowerInvariant();
        ce.Data = data;
        return null;
    }

    /// <summary>
    /// The production as the render will cut it (2026-09-25, a customer's report). The read model is a moment behind the commands
    /// that change it, and a render sent in the same second as choose-narration was cut from the take BEFORE it: a new id over the
    /// previous video's exact bytes, which only hashing the file told apart. So when the production still reads as the very revision
    /// its newest live render was cut from, a change just sent may be on its way: read it again for a few seconds and cut whatever
    /// lands. When nothing does, the render would repeat that one (Repeats), and the answer is to say so rather than make it,
    /// unless that one was cut before the cut rules last changed (CutRulesChangedAt): the same revision makes another video now.
    /// </summary>
    /// <param name="sameCut">Which of the production's renders this one could repeat (2026-10-08): a recording's cut repeats only a recording's
    /// cut, a film's only one of the same film. Null = any.</param>
    private static async Task<(ProductionDto? Production, AssetDto? Repeats, string? Refusal)> SettleAsync(ProductionDto production, string tenantId, IDataReader reader, AppSettings? settings, int? budgetMs = null, Func<AssetDto, bool>? sameCut = null)
    {
        if (production.Revision is not { } revision || string.Equals(production.Status, "archived", StringComparison.OrdinalIgnoreCase)) return (production, null, null);
        var (read, newest) = await NewestLiveRenderAsync(production, tenantId, reader, sameCut);
        if (!read) return (null, null, "The asset store could not be read; try again.");
        if (newest?.Revision != revision) return (production, null, null);
        var rendering = settings?.Rendering ?? new RenderingSettings();
        var poll = Math.Max(1, rendering.SettlePollMs);
        var budget = Math.Max(0, budgetMs ?? rendering.SettleMs);
        for (var waited = 0; waited < budget; waited += poll)
        {
            await Task.Delay(Math.Min(poll, budget - waited));
            var (ok, fresh) = await reader.TryGetProductionAsync(tenantId, production.Id);
            if (!ok) return (null, null, "The production store could not be read; try again.");
            if (fresh is not null && fresh.Revision != revision) return (fresh, null, null);
        }
        // Named as it stands NOW: the render found before the wait may have failed, been removed or finished during it.
        (read, newest) = await NewestLiveRenderAsync(production, tenantId, reader, sameCut);
        if (!read) return (null, null, "The asset store could not be read; try again.");
        return Repeats(newest, revision) ? (production, newest, null) : (production, null, null);
    }

    /// <summary>
    /// What this edge forwarded to the production and has not seen land yet: the render waits, up to
    /// SettleMs, until the production reads the revision expected of it, and cuts that. Still below after the wait (a slow pipeline,
    /// a command refused downstream, a repeated choice that raised nothing): it cuts what landed, the render says so (its revision
    /// below the production's), and the expectation is dropped. The time spent here comes off the settle's own budget.
    /// </summary>
    private static async Task<(ProductionDto? Production, int? BudgetMs, string? Refusal)> ReachExpectedAsync(ProductionDto production, string tenantId, IDataReader reader, AppSettings? settings, CompositionExpectations? expectations)
    {
        if (expectations?.Expected(tenantId, production.Id) is not { } expected) return (production, null, null);
        if ((production.Revision ?? 0) >= expected) { expectations.Reached(tenantId, production.Id, production.Revision); return (production, null, null); }
        var rendering = settings?.Rendering ?? new RenderingSettings();
        var poll = Math.Max(1, rendering.SettlePollMs);
        var budget = Math.Max(0, rendering.SettleMs);
        var waited = 0;
        while (waited < budget)
        {
            var delay = Math.Min(poll, budget - waited);
            await Task.Delay(delay);
            waited += delay;
            var (ok, fresh) = await reader.TryGetProductionAsync(tenantId, production.Id);
            if (!ok) return (null, null, "The production store could not be read; try again.");
            if (fresh is null) break;
            production = fresh;
            if ((production.Revision ?? 0) >= expected) { expectations.Reached(tenantId, production.Id, production.Revision); return (production, budget - waited, null); }
        }
        expectations.Forget(tenantId, production.Id);
        return (production, 0, null);
    }

    /// <summary>
    /// choose-narration (2026-10-07, Synion.Docs#82): a take voices the script it was made from, so it is chosen on a production that
    /// has a script. The Composer ignored it otherwise, after this edge had answered 202, and a director rendered the whole recording
    /// silent while it believed the video voiced. A choose-script this edge forwarded a moment ago is waited for first, as a render
    /// waits (<see cref="ReachExpectedAsync"/>), so sending the two back to back still works.
    /// </summary>
    private static async Task<string?> CheckChooseNarrationAsync(CloudEventRequest ce, string tenantId, IDataReader reader, AppSettings? settings, CompositionExpectations? expectations)
    {
        var data = Payload(ce);
        if (data is null) return "The payload is not a JSON object.";
        if (Text(data["CorrelationId"])?.Trim().ToLowerInvariant() is not { Length: > 0 } productionId) return null;   // the schema names what is missing
        var (ok, production) = await reader.TryGetProductionAsync(tenantId, productionId);
        if (!ok) return "The production store could not be read; try again.";
        if (production is null) return null;
        var (reached, _, refusal) = await ReachExpectedAsync(production, tenantId, reader, settings, expectations);
        if (refusal is not null) return refusal;
        if (string.IsNullOrWhiteSpace((reached ?? production).ScriptId))
            return "No script is chosen on this production yet: choose-script first, with the script this take voices (scriptId on its narration assets, list-assets kind=narration), then choose-narration again. Without a script the take is not used, and the render would be the whole recording, silent.";
        return null;
    }

    /// <summary>The newest render of the production that is pending or ready and still there: the one a new render would repeat.</summary>
    private static async Task<(bool Read, AssetDto? Render)> NewestLiveRenderAsync(ProductionDto production, string tenantId, IDataReader reader, Func<AssetDto, bool>? sameCut = null)
    {
        var renders = await reader.TryGetAssetsAsync(tenantId, production.ProjectId, production.Id, "render", null, 20, null, null, null);
        if (!renders.Success) return (false, null);
        var now = DateTime.UtcNow;
        return (true, renders.Assets.FirstOrDefault(a => a.Status is "pending" or "ready" && a.PurgedAt is null && (a.ExpiresAt is null || a.ExpiresAt > now) && (sameCut is null || sameCut(a))));
    }

    /// <summary>
    /// When a revision last began to cut into another video (2026-10-01: a script without a voice has its words burned and each
    /// scene held until they are read). A render made before it was cut by other rules, so it is never the one a new render of
    /// the same revision repeats, and it stays where it is. Move it on whenever the edge or the Renderer changes what a revision
    /// cuts into.
    /// </summary>
    public static readonly DateTime CutRulesChangedAt = new(2026, 10, 1, 17, 25, 0, DateTimeKind.Utc);

    /// <summary>The render a new one would repeat: cut from this very revision, by the rules a render is cut by now.</summary>
    /// <summary>
    /// Whether cut-film would make the same video again (2026-10-09, Copilot's review of Synion.Api#79): the production's newest live cut of
    /// this film is of the revision it has now. get-production's actions read it, so they never offer a cut the edge refuses as unchanged.
    /// </summary>
    public static async Task<(bool Read, bool Cut)> FilmCutAsync(ProductionDto production, AssetDto film, string tenantId, IDataReader reader)
    {
        if (production.Revision is not { } revision) return (true, false);
        var (read, newest) = await NewestLiveRenderAsync(production, tenantId, reader, render => string.Equals(render.FootageAssetId, film.Id, StringComparison.OrdinalIgnoreCase));
        return (read, read && Repeats(newest, revision));
    }

    private static bool Repeats(AssetDto? render, int revision) => render is { } r && r.Revision == revision && r.CreatedAt >= CutRulesChangedAt;

    /// <summary>What a render that would repeat the newest one is told: which render already is this cut, and the ways on.</summary>
    private static string Unchanged(AssetDto render, ProductionDto production) =>
        string.Equals(render.Status, "pending", StringComparison.OrdinalIgnoreCase)
            ? $"COMPOSITION_UNCHANGED: render '{render.Id}' is being cut from this production exactly as it stands (revision {production.Revision}) and has not finished: rendering again would make the same video under a second id. Wait for it (get-asset every 10 seconds). If you have just changed the production, that change made no difference (the same choice again) or has not landed yet: read get-production until its revision is past {production.Revision}, then send render-production again."
            : $"COMPOSITION_UNCHANGED: render '{render.Id}' was cut from this production exactly as it stands (revision {production.Revision}): nothing in its composition has changed since, so rendering again would make the same video under a new id. If you have just changed the production (a choose-*, place-card, set-overlays, attach-asset or revise-scene), that change made no difference (the same choice again) or has not landed yet: read get-production until its revision is past {production.Revision}, then send render-production again. To cut the same composition again anyway, remove-asset '{render.Id}' first.";

    /// <summary>
    /// start-production with BasedOn (2026-09-16): the source must be a production of this tenant and of the SAME project
    /// (a video is varied inside its platform's project; another platform starts from the copied brief instead). Lineage
    /// only — the Purpose is filled from the source when omitted, nothing else is copied: the agent reads the source's
    /// brief, confirms the changes with the person, and records the new brief itself.
    /// </summary>
    private static async Task<string?> EnrichStartAsync(CloudEventRequest ce, string tenantId, IDataReader reader)
    {
        var data = Payload(ce);
        if (data is null) return "The payload is not a JSON object.";
        var basedOn = Text(data["BasedOn"])?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(basedOn)) return null;
        if (!Guid.TryParse(basedOn, out _)) return "BasedOn must be a production id (a uuid): list-productions shows the project's videos.";
        var (ok, source) = await reader.TryGetProductionAsync(tenantId, basedOn);
        if (!ok) return "The production store could not be read; try again.";
        if (source is null)
            return $"BasedOn '{basedOn}' is not a production of this tenant: list-productions shows the videos, get-production their briefs. To start from a brief you read elsewhere, omit BasedOn and record-brief on the new production yourself.";
        var projectId = Text(data["ProjectId"])?.Trim().ToLowerInvariant();
        if (projectId is not null && !string.Equals(projectId, source.ProjectId, StringComparison.OrdinalIgnoreCase))
            return $"BasedOn '{basedOn}' belongs to project '{source.ProjectId}', not '{projectId}': a video is varied inside its platform's project. For another platform, omit BasedOn and record-brief on the new production with the brief you adapted.";
        if (NotText(data, ["Purpose"]) is { } notText) return notText;
        if (string.IsNullOrWhiteSpace(Text(data["Purpose"])) && !string.IsNullOrWhiteSpace(source.Purpose)) data["Purpose"] = source.Purpose;
        data["BasedOn"] = basedOn;
        ce.Data = data;
        return null;
    }

    /// <summary>
    /// A publication carries the account's connected channel (id + the encrypted token the Publisher decrypts) and the account's
    /// defaults where the caller said nothing. Fail-closed: the lane off, the render not ready or gone, the production archived,
    /// or NO CHANNEL = refused here with what to do (the human connects at connectUrl), never queued.
    /// </summary>
    private static async Task<string?> EnrichPublishAsync(CloudEventRequest ce, string tenantId, IDataReader reader, AppSettings? settings)
    {
        var data = Payload(ce);
        if (data is null) return "The payload is not a JSON object.";
        if (settings is null || !settings.YouTube.Enabled) return "YOUTUBE_DISABLED: publishing to YouTube is not enabled on this platform.";
        var assetId = Str(data, "RenderAssetId")?.ToLowerInvariant();
        if (assetId is null || !assetId.StartsWith("asset://render/", StringComparison.Ordinal)) return "RenderAssetId must be a render (asset://render/{uuid}): list-assets kind=render with productionId shows them.";
        var (okAsset, asset) = await reader.TryGetAssetAsync(tenantId, assetId);
        if (!okAsset) return "The asset store could not be read; try again.";
        if (asset is null || !string.Equals(asset.Kind, "render", StringComparison.OrdinalIgnoreCase)) return $"No render '{assetId}' for this tenant: list-assets kind=render shows the ids.";
        if (!string.Equals(asset.Status, "ready", StringComparison.OrdinalIgnoreCase)) return $"Render '{assetId}' is not ready (status {asset.Status}): wait for get-asset to say ready, or render again, then publish.";
        if (asset.PurgedAt is not null || (asset.ExpiresAt is { } expires && expires <= DateTime.UtcNow)) return $"Render '{assetId}' has expired (a newer render superseded it, or its production was archived) and its file is gone: render again, then publish the new render.";
        var productionId = Str(data, "ProductionId")?.ToLowerInvariant();
        if (productionId is null || !Guid.TryParse(productionId, out _)) return "ProductionId must be the production's uuid (start-production's CorrelationId).";
        if (!string.IsNullOrWhiteSpace(asset.ProductionId) && !string.Equals(asset.ProductionId, productionId, StringComparison.OrdinalIgnoreCase))
            return $"ProductionId does not match: render '{assetId}' is of production '{asset.ProductionId}'.";
        var (okProduction, production) = await reader.TryGetProductionAsync(tenantId, productionId);
        if (!okProduction) return "The production store could not be read; try again.";
        if (production is null) return $"No production '{productionId}' for this tenant: list-productions shows the ids.";
        if (!string.Equals(production.ProjectId, asset.ProjectId, StringComparison.OrdinalIgnoreCase)) return $"Render '{assetId}' is not in production '{productionId}''s project.";
        if (string.Equals(production.Status, "archived", StringComparison.OrdinalIgnoreCase)) return $"Production '{productionId}' is archived and its renders are on their way out: start a new production and render again before publishing.";
        var (okProfile, profile) = await reader.TryGetUserProfileAsync(tenantId);
        if (!okProfile) return "The account store could not be read; try again.";
        if (profile is null) return "No account for this tenant.";
        if (!profile.HasYouTube)
            return $"YOUTUBE_NOT_CONNECTED: no YouTube channel is connected to this account. Only the person you work for can connect one: send them {settings.SiteUrl.TrimEnd('/')}/tenants/{tenantId}/account#integrations (they sign in and approve Google's consent screen once), then publish again.";
        if (string.IsNullOrWhiteSpace(Str(data, "Privacy"))) data["Privacy"] = profile.YouTubePrivacy ?? settings.YouTube.DefaultPrivacy;
        if (string.IsNullOrWhiteSpace(Str(data, "CategoryId"))) data["CategoryId"] = profile.YouTubeCategoryId ?? settings.YouTube.DefaultCategoryId;
        data["ProjectId"] = asset.ProjectId;
        data["Connection"] = new JsonObject { ["ChannelId"] = profile.YouTubeChannelId, ["TokenCiphertext"] = profile.YouTubeTokenCiphertext };
        ce.Data = data;
        return null;
    }

    /// <summary>
    /// A share is a credential to ONE project, so the edge proves the project before anything is queued: it exists in THIS
    /// tenant's partition and is active (an archived project's library is expiring). The expiry is stamped HERE — the
    /// aggregate is clock-free, and the token minted later and the document must agree to the second — from TtlDays within
    /// the platform's bounds. Two more refusals an agent can act on: a share id already taken (a duplicate that answered
    /// 201 would be a success it cannot tell from a lie), and the account's daily cap (revoked shares do not count, so
    /// revoking one frees a slot, as the message says). The lane off = refused in words, never queued to vanish.
    /// </summary>
    private static async Task<string?> EnrichShareAsync(CloudEventRequest ce, string tenantId, IDataReader reader, AppSettings? settings)
    {
        var data = Payload(ce);
        if (data is null) return "The payload is not a JSON object.";
        if (settings is null || !settings.SharingEnabled) return "SHARING_DISABLED: sharing a project by link is not enabled on this platform.";
        var shareId = Str(data, "CorrelationId")?.ToLowerInvariant();
        if (shareId is null || !Guid.TryParse(shareId, out _)) return "CorrelationId must be a fresh UUID you mint: it becomes the share id (list-shares and revoke-share name it).";
        var projectId = Str(data, "ProjectId")?.ToLowerInvariant();
        if (projectId is null || !Guid.TryParse(projectId, out _)) return "ProjectId must be the project's uuid (start-project's CorrelationId; list-projects shows them).";
        var (okProject, project) = await reader.TryGetProjectAsync(tenantId, projectId);
        if (!okProject) return "The project store could not be read; try again.";
        if (project is null) return $"No project '{projectId}' for this tenant: list-projects shows the ids.";
        if (!project.IsActive) return $"Project '{projectId}' is archived: its library is expiring, so a link would show a project on its way out. Share an active project.";

        var ttl = settings.Sharing.DefaultTtlDays;
        if (data["TtlDays"] is System.Text.Json.Nodes.JsonValue v)
        {
            if (!v.TryGetValue<int>(out ttl) && !(v.TryGetValue<double>(out var d) && d == Math.Floor(d) && (ttl = (int)d) > 0))
                return $"TtlDays must be a whole number of days between 1 and {settings.Sharing.MaxTtlDays}.";
        }
        if (ttl < 1 || ttl > settings.Sharing.MaxTtlDays) return $"TtlDays must be between 1 and {settings.Sharing.MaxTtlDays} (omit it for {settings.Sharing.DefaultTtlDays}).";

        var (okShare, existing) = await reader.TryGetShareAsync(tenantId, shareId);
        if (!okShare) return "The share store could not be read; try again.";
        if (existing is not null) return $"A share '{shareId}' already exists: a share is made once under its id. Mint a fresh UUID for a new link, or read the existing one with get-share.";
        var (okShares, shares) = await reader.TryGetSharesAsync(tenantId, null, 200);
        if (!okShares) return "The share store could not be read; try again.";
        var now = DateTime.UtcNow;
        var recent = shares.Count(s => !s.IsRevoked && s.CreatedAt >= now.AddDays(-1));
        if (recent >= settings.Sharing.MaxSharesPerDay)
            return $"This account has created {settings.Sharing.MaxSharesPerDay} share links in the last 24 hours: try again later, or revoke-share one you no longer need (list-shares shows them).";

        data["CorrelationId"] = shareId;
        data["ProjectId"] = projectId;
        data["TtlDays"] = ttl;
        data["ExpiresAt"] = now.AddDays(ttl).ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        ce.Data = data;
        return null;
    }

    /// <summary>
    /// A production's video link (2026-10-01). The link always plays the production's newest ready
    /// render, so the edge proves there IS one to play, that the production and its project are active (an archive ends a link at
    /// once, so an archived one is never opened), and that the production has no live link already (one per production: the page
    /// and the agent always find THE link). The share id's rules and the daily cap are share-project's. Then the link id — the
    /// lookup half of the key, a hash of the production and the share — is written on the command for the event to carry; a
    /// 60-bit collision with a link already out is refused, never overwritten. Whatever a caller sent as ProjectId or LinkId is replaced.
    /// </summary>
    private static async Task<string?> EnrichShareProductionAsync(CloudEventRequest ce, string tenantId, IDataReader reader, AppSettings? settings)
    {
        var data = Payload(ce);
        if (data is null) return "The payload is not a JSON object.";
        if (settings is null || !settings.SharingEnabled) return "SHARING_DISABLED: sharing a video by link is not enabled on this platform.";
        var shareId = Str(data, "CorrelationId")?.ToLowerInvariant();
        if (shareId is null || !Guid.TryParse(shareId, out _)) return "CorrelationId must be a fresh UUID you mint: it becomes the share id (list-shares and revoke-share name it).";
        var productionId = Str(data, "ProductionId")?.ToLowerInvariant();
        if (productionId is null || !Guid.TryParse(productionId, out _)) return "ProductionId must be the production's uuid (start-production's CorrelationId; list-productions shows them).";
        var (okProduction, production) = await reader.TryGetProductionAsync(tenantId, productionId);
        if (!okProduction) return "The production store could not be read; try again.";
        if (production is null) return $"No production '{productionId}' for this tenant: list-productions shows the ids.";
        if (string.Equals(production.Status, "archived", StringComparison.OrdinalIgnoreCase)) return $"Production '{productionId}' is archived, and archiving ends a video's link: start a new production for a new cut and share that one.";
        var (okProject, project) = await reader.TryGetProjectAsync(tenantId, production.ProjectId);
        if (!okProject) return "The project store could not be read; try again.";
        if (project is null || !project.IsActive) return $"Project '{production.ProjectId}' is archived, and archiving ends a video's link: share a production of an active project.";
        var (okRender, render) = await reader.TryGetNewestRenderAsync(tenantId, productionId);
        if (!okRender) return "The asset store could not be read; try again.";
        if (render is null) return $"Production '{productionId}' has no ready render yet: render it first (render-a-video, or adopt-render for a video made elsewhere), then share it. The link will play its newest render from then on.";

        var (okShare, existing) = await reader.TryGetShareAsync(tenantId, shareId);
        if (!okShare) return "The share store could not be read; try again.";
        if (existing is not null) return $"A share '{shareId}' already exists: a share is made once under its id. Mint a fresh UUID for a new link, or read the existing one with get-share.";
        var (okLinks, links) = await reader.TryGetSharesAsync(tenantId, production.ProjectId, 200, productionId);
        if (!okLinks) return "The share store could not be read; try again.";
        if (links.FirstOrDefault(s => s.IsProduction && !s.IsRevoked) is { } live)
            return $"Production '{productionId}' already has a live video link (share {live.Id}): list-shares productionId={productionId} gives it. It always plays the newest render, so there is nothing to share again; to replace the link, revoke-share that one first.";
        var (okShares, shares) = await reader.TryGetSharesAsync(tenantId, null, 200);
        if (!okShares) return "The share store could not be read; try again.";
        var now = DateTime.UtcNow;
        if (shares.Count(s => !s.IsRevoked && s.CreatedAt >= now.AddDays(-1)) >= settings.Sharing.MaxSharesPerDay)
            return $"This account has created {settings.Sharing.MaxSharesPerDay} share links in the last 24 hours: try again later, or revoke-share one you no longer need (list-shares shows them).";

        var linkId = VideoLink.LinkIdFor(productionId, shareId);
        var (okLink, taken) = await reader.TryGetShareLinkAsync(linkId);
        if (!okLink) return "The share store could not be read; try again.";
        if (taken is not null) return "That share id gives a link that is already out: mint a fresh UUID as CorrelationId and send again.";

        data["CorrelationId"] = shareId;
        data["ProductionId"] = productionId;
        data["ProjectId"] = production.ProjectId;
        data["LinkId"] = linkId;
        ce.Data = data;
        return null;
    }

    /// <summary>
    /// A share's link sent by email (Sudio.Docs#8, 2026-10-18): the share must be this tenant's and LIVE (a video or storyboard link
    /// with something to show, a project's guest link before its expiry). The edge writes the link exactly as list-shares answers
    /// it, what it opens by name, its kind and the account's email as the sender; whatever a caller sent in those is replaced. The
    /// address is one bare address; the person's line is theirs, bounded by the schema.
    /// </summary>
    private static async Task<string?> EnrichSendShareAsync(CloudEventRequest ce, string tenantId, IDataReader reader, AppSettings? settings)
    {
        var data = Payload(ce);
        if (data is null) return "The payload is not a JSON object.";
        if (settings is null || !settings.SharingEnabled) return "SHARING_DISABLED: sharing by link is not enabled on this platform.";
        var shareId = Str(data, "CorrelationId")?.ToLowerInvariant();
        if (shareId is null || !Guid.TryParse(shareId, out _)) return "CorrelationId must be the share id (a uuid): list-shares shows them.";
        var to = Str(data, "To");
        if (to is null || !System.Net.Mail.MailAddress.TryCreate(to, out var address) || !string.Equals(address.Address, to, StringComparison.OrdinalIgnoreCase))
            return "To must be one bare email address (name@example.com), the one the person gave.";
        // The person's line, judged as Accounting will judge it (the same bound, in the same unit: UTF-16), so nothing of theirs is dropped on the way.
        if (data.ContainsKey("Message"))
        {
            var message = Str(data, "Message");
            if (string.IsNullOrWhiteSpace(message) || message.All(c => char.IsControl(c) || char.IsWhiteSpace(c))) return "Message is blank: leave it out, or send the line the person wrote.";
            if (message.Length > SendShareMessageMaxLength) return $"Message is longer than {SendShareMessageMaxLength} characters: shorten the person's line, or leave it out.";
            if (message.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t'))) return "Message carries control characters: send the line as the person wrote it, letters and line breaks only.";
            data["Message"] = message;
        }
        var (okShare, share) = await reader.TryGetShareAsync(tenantId, shareId);
        if (!okShare) return "The share store could not be read; try again.";
        if (share is null) return $"No share '{shareId}' for this tenant: list-shares shows them.";
        var now = DateTime.UtcNow;
        // Each send is an email from Sudio's own address to any address the person names: bounded per account and day, as invitations are.
        var (okShares, shares) = await reader.TryGetSharesAsync(tenantId, null, 200);
        if (!okShares) return "The share store could not be read; try again.";
        var sentToday = shares.Sum(s => s.SentTo.Count(x => x.At >= now.AddDays(-1)));
        if (sentToday >= settings.Sharing.MaxSendsPerDay)
            return $"This account has emailed share links {settings.Sharing.MaxSendsPerDay} times in the last 24 hours, the most in a day: hand the person the link to send themselves, or try again tomorrow.";
        string link, kind; string? title;
        if (share.IsProduction)
        {
            var state = await VideoShares.StateAsync(share, reader);
            if (state is null) return "The share's production could not be read; try again.";
            if (state.Status != ShareStatus.Live || string.IsNullOrWhiteSpace(share.LinkId))
                return $"SHARE_NOT_LIVE: share '{shareId}' is {state.Status}{Because(state.EndedReason)}, so there is nothing to send. Share the production again for a fresh link, then send that one.";
            link = VideoShares.Link(settings.SiteUrl, VideoLink.KeyFor(share.LinkId!, settings.SharingSigningSecret));
            title = state.Production?.Name; kind = "video";
        }
        else if (share.IsStoryboard)
        {
            var state = await StoryboardShares.StateAsync(share, reader);
            if (state is null) return "The share's production could not be read; try again.";
            if (state.Status != ShareStatus.Live || string.IsNullOrWhiteSpace(share.LinkId))
                return $"SHARE_NOT_LIVE: share '{shareId}' is {state.Status}{Because(state.EndedReason)}, so there is nothing to send. Share the storyboard again for a fresh link, then send that one.";
            link = StoryboardShares.Link(settings.SiteUrl, StoryboardLink.KeyFor(share.LinkId!, settings.SharingSigningSecret));
            title = StoryboardShares.TitleOf(state.Storyboard); kind = "storyboard";
        }
        else if (share.IsProject)
        {
            var guest = SharingQueries.Link(share, now, settings);
            if (guest is null) return $"SHARE_NOT_LIVE: share '{shareId}' is {share.EffectiveStatus(now)}, so there is nothing to send. share-project again for a fresh link, then send that one.";
            var (okProject, project) = await reader.TryGetProjectAsync(tenantId, share.ProjectId);
            if (!okProject) return "The project store could not be read; try again.";
            link = guest; title = project?.Name; kind = "project";
        }
        else return $"Share '{shareId}' is of a kind this host cannot send ({share.KindOrProject}).";
        var (okProfile, profile) = await reader.TryGetUserProfileAsync(tenantId);
        if (!okProfile) return "Your account could not be read; try again.";
        var from = Emails.Normalise(profile?.Email);
        if (string.IsNullOrWhiteSpace(from)) return "This account has no email address to send from: set one on the account page.";
        data["CorrelationId"] = shareId;
        data["To"] = to;
        data["FromEmail"] = from;
        data["Link"] = link;
        data["Title"] = title ?? string.Empty;
        data["Kind"] = kind;
        ce.Data = data;
        return null;
    }

    private static string Because(string? endedReason) => string.IsNullOrWhiteSpace(endedReason) ? string.Empty : $" ({endedReason})";

    /// <summary>
    /// A production's storyboard link (2026-10-04): share-production's rules for its own kind. The link always shows the
    /// production's newest READY storyboard, so the edge proves there is one (a render is not asked for: a storyboard comes
    /// before any recording, and a production may hold nothing else), that the production and its project are active, and that
    /// the production has no storyboard link already (one per production; its video link is another kind and counts apart).
    /// The share id's rules and the day's cap (shared by every kind) are share-project's. The link id is the storyboard link's
    /// own (<see cref="StoryboardLink"/>), so it can never open a video; a collision with a link already out is refused, never
    /// overwritten. Whatever a caller sent as ProjectId or LinkId is replaced.
    /// </summary>
    private static async Task<string?> EnrichShareStoryboardAsync(CloudEventRequest ce, string tenantId, IDataReader reader, AppSettings? settings)
    {
        var data = Payload(ce);
        if (data is null) return "The payload is not a JSON object.";
        if (settings is null || !settings.SharingEnabled) return "SHARING_DISABLED: sharing a storyboard by link is not enabled on this platform.";
        if (NotText(data, ["CorrelationId", "ProductionId"]) is { } notText) return notText;
        var shareId = Str(data, "CorrelationId")?.ToLowerInvariant();
        if (shareId is null || !Guid.TryParse(shareId, out _)) return "CorrelationId must be a fresh UUID you mint: it becomes the share id (list-shares and revoke-share name it).";
        var productionId = Str(data, "ProductionId")?.ToLowerInvariant();
        if (productionId is null || !Guid.TryParse(productionId, out _)) return "ProductionId must be the production's uuid (start-production's CorrelationId; list-productions shows them).";
        var (okProduction, production) = await reader.TryGetProductionAsync(tenantId, productionId);
        if (!okProduction) return "The production store could not be read; try again.";
        if (production is null) return $"No production '{productionId}' for this tenant: list-productions shows the ids.";
        if (string.Equals(production.Status, "archived", StringComparison.OrdinalIgnoreCase)) return $"Production '{productionId}' is archived, and archiving ends a storyboard's link: design the storyboard in a new production and share that one.";
        var (okProject, project) = await reader.TryGetProjectAsync(tenantId, production.ProjectId);
        if (!okProject) return "The project store could not be read; try again.";
        if (project is null || !project.IsActive) return $"Project '{production.ProjectId}' is archived, and archiving ends a storyboard's link: share a production of an active project.";
        var (okBoard, board) = await reader.TryGetNewestStoryboardAsync(tenantId, productionId);
        if (!okBoard) return "The asset store could not be read; try again.";
        if (board is null) return $"Production '{productionId}' has no ready storyboard yet: design-storyboard first and wait for get-asset to say ready (design-a-storyboard), then share it. The link shows its newest ready storyboard from then on.";

        var (okShare, existing) = await reader.TryGetShareAsync(tenantId, shareId);
        if (!okShare) return "The share store could not be read; try again.";
        if (existing is not null) return $"A share '{shareId}' already exists: a share is made once under its id. Mint a fresh UUID for a new link, or read the existing one with get-share.";
        var (okLinks, links) = await reader.TryGetSharesAsync(tenantId, production.ProjectId, 200, productionId);
        if (!okLinks) return "The share store could not be read; try again.";
        if (links.FirstOrDefault(s => s.IsStoryboard && !s.IsRevoked) is { } live)
            return $"Production '{productionId}' already has a live storyboard link (share {live.Id}): list-shares productionId={productionId} kind=storyboard gives it. It always shows the newest ready storyboard, so there is nothing to share again; to replace the link, revoke-share that one first.";
        var (okShares, shares) = await reader.TryGetSharesAsync(tenantId, null, 200);
        if (!okShares) return "The share store could not be read; try again.";
        var now = DateTime.UtcNow;
        if (shares.Count(s => !s.IsRevoked && s.CreatedAt >= now.AddDays(-1)) >= settings.Sharing.MaxSharesPerDay)
            return $"This account has created {settings.Sharing.MaxSharesPerDay} share links in the last 24 hours: try again later, or revoke-share one you no longer need (list-shares shows them).";

        var linkId = StoryboardLink.LinkIdFor(productionId, shareId);
        var (okLink, taken) = await reader.TryGetShareLinkAsync(linkId);
        if (!okLink) return "The share store could not be read; try again.";
        if (taken is not null) return "That share id gives a link that is already out: mint a fresh UUID as CorrelationId and send again.";

        data["CorrelationId"] = shareId;
        data["ProductionId"] = productionId;
        data["ProjectId"] = production.ProjectId;
        data["LinkId"] = linkId;
        ce.Data = data;
        return null;
    }

    /// <summary>
    /// design-storyboard (2026-10-04): a production's panels, drawn by Synion.Generator in ONE style on the ACCOUNT's own OpenAI
    /// key — there is no platform key for drawing, so a missing key is refused here with how a key reaches Synion, never queued
    /// to fail panel by panel. Refused, each in words an agent can act on: the production missing or archived, its project
    /// archived, the storyboard id already used, a panel with no frame on a board that is not Imagined (FRAME_REQUIRED) or a
    /// frame on one that is (IMAGINED_WITH_FRAMES), no OpenAI key on the account, more than one style (STYLE_REQUIRED), a
    /// preset the studio does not have, a sample that is not a ready image of the project, more panels than the account's
    /// maxPanels (TOO_MANY_PANELS) and the account's boardsPerDay reached (DAILY_LIMIT), each naming the setting that changes
    /// it, and a frame that is not a ready image of the project (FRAME_NOT_USABLE). Then ProjectId (the production's), the Style (the
    /// studio's default preset when none was given), StyleReferences (the samples' storage keys and types, in order — only for
    /// a style taken from samples; none for a preset or directions, whose sheets the Generator holds), each panel's Frame and
    /// the page it was taken on, Imagined and ModelProviderKeys are stamped: always the edge's, whatever a caller sent.
    /// </summary>
    private static async Task<string?> EnrichStoryboardAsync(CloudEventRequest ce, string tenantId, IDataReader reader, AppSettings? settings, CompositionExpectations? expectations = null, IReadOnlySet<int>? writtenByChange = null)
    {
        var data = Payload(ce);
        if (data is null) return "The payload is not a JSON object.";
        if (NotText(data, ["CorrelationId", "ProductionId", "Title", "Cast", "CastSheetAssetId", "Request"]) is { } notText) return notText;
        // The cast (2026-10-05): the people described once, for every panel's prompt. Blank is none; the Generator bounds and sanitises it.
        if (Sent(data, "Cast") && string.IsNullOrWhiteSpace(Str(data, "Cast"))) data.Remove("Cast");
        var storyboardId = Str(data, "CorrelationId")?.ToLowerInvariant();
        if (storyboardId is null || !Guid.TryParse(storyboardId, out _)) return $"CorrelationId must be a fresh UUID you mint: it becomes the storyboard id, and the storyboard is {Storyboards.AssetPrefix}{{CorrelationId}} (get-asset).";
        var productionId = Str(data, "ProductionId")?.ToLowerInvariant();
        if (productionId is null || !Guid.TryParse(productionId, out _)) return "ProductionId must be the production's uuid (list-productions; start-production for a storyboard on its own).";

        var (okProduction, production) = await reader.TryGetProductionAsync(tenantId, productionId);
        if (!okProduction) return "The production store could not be read; try again.";
        if (production is null) return $"No production '{productionId}' for this tenant: list-productions shows the project's videos, or start-production a new one to hold the storyboard.";
        if (string.Equals(production.Status, "archived", StringComparison.OrdinalIgnoreCase)) return $"Production '{productionId}' is archived: it takes no more work. Start a new production (start-production) for the storyboard.";
        // The brief first (2026-10-08, the owner: a storyboard made in the director console had none). A record-brief this edge forwarded
        // a moment ago is waited for, as a render waits for what it was sent, so the two can go back to back.
        var (briefed, _, unbriefed) = await ReachExpectedAsync(production, tenantId, reader, settings, expectations);
        if (unbriefed is not null) return unbriefed;
        production = briefed!;
        if (production.Brief is null)
            return "BRIEF_REQUIRED: this production has no brief yet: record-brief (CorrelationId = the production id) with the person's Request in THEIR words, your Summary (the board as planned: the story, or the site and its flow; the style) and Decisions = [], then send design-storyboard again. A storyboard's production keeps its brief like a video's: it is what the person, and anyone they share the project with, read on the production page, and what every later change is noted on.";
        var (okProject, project) = await reader.TryGetProjectAsync(tenantId, production.ProjectId);
        if (!okProject) return "The project store could not be read; try again.";
        if (project is null || !project.IsActive) return $"Project '{production.ProjectId}' is archived: its library is expiring, so nothing new is made in it. Design the storyboard in a production of an active project.";

        var assetId = Storyboards.AssetIdOf(storyboardId);
        var (okExisting, existing) = await reader.TryGetAssetAsync(tenantId, assetId);
        if (!okExisting) return "The asset store could not be read; try again.";
        if (existing is not null) return $"A storyboard '{storyboardId}' already exists: a storyboard is designed once under its id. Mint a fresh UUID for a new one, or read this one with get-asset ({assetId}).";

        // What the panels are drawn FROM comes before anything is read for them: every panel names its frame, or the board is Imagined.
        if (data["Panels"] is not JsonArray panels || panels.Count == 0)
            return "Panels is required: the storyboard's panels in order, each with Shows (what the picture shows), FrameAssetId (the still it is drawn from; none on a board sent with Imagined true) and, when you know them, Words (what is said or read over it), Camera and Timing.";
        // Kept panels (2026-10-05, #48): the unchanged panels of the board this design follows, filled in and stamped before the grounding
        // reads them, so a kept panel of a site board carries its frame and a kept panel of an imagined board carries none.
        // The panels whose words this command writes: a panel command says which; a design, every panel not kept as it was.
        IReadOnlySet<int> written = writtenByChange ?? WrittenPanels(panels);
        // A design's panels that must say their seconds (Sudio.Docs#127): every new one, and a kept one sent with a Timing of its own. Read
        // before the kept panels are filled in from the board they keep, whose Timing may be the free words of a board from before.
        var timed = writtenByChange is null
            ? panels.Select((p, i) => (p, i)).Where(x => x.p is JsonObject o && (!Sent(o, "KeepFromPanel") || Sent(o, "Timing"))).Select(x => x.i).ToHashSet()
            : [];
        // A kept panel sent with the length it already says (its words, or the same seconds) keeps its own Timing: never refused for it.
        var sameLength = new HashSet<int>();
        if (await StampKeptPanelsAsync(data, panels, tenantId, productionId, reader, sameLength) is { } notKept) return notKept;
        timed.ExceptWith(sameLength);
        // A new board is held to its walk's end; a change of one the person has (a panel command, or a design that keeps panels of a board) never
        // is. Decided once the kept panels are stamped: a design naming a board but keeping none of it draws every panel anew.
        var whole = writtenByChange is null && !panels.Any(p => p is JsonObject o && o["Kept"] is JsonObject);
        var (ungrounded, imagined) = CheckStoryboardGrounding(data, panels);
        if (ungrounded is not null) return ungrounded;
        // What holds from one panel to the next (2026-10-09, the owner: the panels' words did not connect): every panel of a story after the
        // first says it, as each is drawn alone. A kept panel keeps its own; a board of a website's pages shows the pages as they are.
        if (imagined)
            for (var i = 1; i < panels.Count; i++)
                if (panels[i] is JsonObject p && p["Kept"] is not JsonObject && string.IsNullOrWhiteSpace(Text(p["Continuity"])))
                    return $"CONTINUITY_REQUIRED: Panels[{i}] says nothing of what holds from the panel before it. Every panel after the first sends Continuity: where the main character is and which way they face or move, what they hold or wear, what is around them, as the previous panel left them, and how that reads from this panel's camera angle (the same direction of travel, the same side of the action).";
        // A panel's role and module (Sudio.Docs#128): explain or act, and a short key; blank is none, as the panel commands clear them.
        for (var i = 0; i < panels.Count; i++)
        {
            if (panels[i] is not JsonObject p) continue;
            if (NotText(p, ["Role", "Module"], $"Panels[{i}].") is { } notWords) return notWords;
            var role = Text(p["Role"])?.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(role)) p.Remove("Role");
            else if (role is not ("explain" or "act")) return $"Panels[{i}].Role is '{role}': a panel explains (explain: the page and what is about to happen) or acts (act: the step done), or says neither (leave it out).";
            else p["Role"] = role;
            var module = Text(p["Module"])?.Trim();
            if (string.IsNullOrEmpty(module)) p.Remove("Module");
            else if (module.Length > 64) return $"Panels[{i}].Module is {module.Length} characters: a module's key is short (64 at most), named after its step ('new-expense').";
            else p["Module"] = module;
        }
        // A module's panels stand together (Sudio.Docs#128): the page shows them as one and moves or removes them whole, so no panel of
        // another module, or of none, sits between two of them. Read once the kept panels carry their own.
        var modules = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? previous = null;
        for (var i = 0; i < panels.Count; i++)
        {
            var key = panels[i] is JsonObject p ? Text(p["Module"]) : null;
            if (key is not null && !string.Equals(key, previous, StringComparison.OrdinalIgnoreCase) && !modules.Add(key))
                return $"MODULE_SPLIT: panel {i + 1} is in module '{key}', and another panel stands between it and the rest of that module: a module's panels stand together. Move the whole module (move-panel with Module), keep the panel next to its module, or take it out of the module (write-panels with Module '').";
            previous = key;
        }
        // Every panel written says how long it holds (2026-10-21, Sudio.Docs#127), kept from now on as "4 s": the board adds up to a length.
        foreach (var i in timed.Order())
        {
            if (panels[i] is not JsonObject p) continue;
            // A number is its seconds, as a schema-typed caller may send it.
            var timing = p["Timing"] is JsonValue v && v.GetValueKind() == System.Text.Json.JsonValueKind.Number ? v.ToJsonString() : Text(p["Timing"]);
            if (Storyboards.SecondsOf(timing) is not { } seconds) return Storyboards.TimingRequired($"Panels[{i}].Timing", timing);
            p["Timing"] = Storyboards.TimingOf(seconds);
        }
        // A version that draws nothing (2026-10-09: words changed, panels moved or removed) copies its pictures: no key, no drawer, never refused for the day's boards.
        var drawsNothing = panels.All(p => p is JsonObject o && o["Kept"] is JsonObject);

        // The account is read ONCE: who draws for it (its storyboards model, on its own OpenAI key; the studio's GPU draws no storyboard since
        // 2026-10-11), its OpenAI key, and its settings for the feature.
        var (okAccount, account) = await reader.TryGetUserProfileAsync(tenantId);
        if (!okAccount) return "The account store could not be read; try again.";
        var feature = FeatureCatalogue.Find(settings, FeatureSettings.Storyboards);
        var provider = feature is null ? Storyboards.Provider : FeatureModels.EffectiveProvider(feature, account);
        if (!drawsNothing && string.Equals(provider, Storyboards.Provider, StringComparison.Ordinal) && account?.ModelProviderKeys.GetValueOrDefault(Storyboards.Provider) is not { Ciphertext.Length: > 0 })
            return $"PROVIDER_KEY_MISSING: a storyboard is drawn only on the account's OWN OpenAI key, a few cents a panel billed to it, and this account has none. Tell the person in one plain sentence, and draw nothing until it is there: they set their OpenAI key on their account page, under Integrations ({(settings?.SiteUrl ?? "https://sudio.io").TrimEnd('/')}/tenants/{tenantId}/account#integrations). An assistant on the person's own machine can also send it with set-model-provider-key (Provider openai; its schema says how the key reaches you). Never ask for the key in the conversation, and never repeat it.";

        // The film of the board (2026-10-22, Sudio.Docs#92): its keyframes, the film and the cut follow by themselves. Read before the style
        // check fills in the default, so a board with no style named is drawn in pencil, as the realistic preset's is.
        var styleNamed = data["Style"] is JsonObject named && named.Count > 0;
        if (Sent(data, "Film") && (data["Film"] is not JsonValue filmFlag || !filmFlag.TryGetValue<bool>(out _)))
            return "Film must be true or false: true when the person wants the film of this board (its keyframes, the film shot from them and its cut, made by themselves), left out otherwise.";
        var film = data["Film"] is JsonValue wantedFlag && wantedFlag.TryGetValue<bool>(out var filmWanted) && filmWanted;
        if (film && !imagined)
            return "FILM_NEEDS_IMAGINED: a film is made of an imagined story, and this board is drawn from a website's pages, which are real already. For a video of the site, record it (record-walkthrough); for a film, send Imagined true with the person's story.";
        var (styleRefusal, references) = await CheckStoryboardStyleAsync(data, tenantId, production.ProjectId, reader);
        if (styleRefusal is not null) return styleRefusal;
        // The realistic preset (2026-10-18, Synion.Docs#59): a new imagined board wanted as photographs is drawn in pencil, and its keyframes
        // are made from it once it is ready (storyboard-pm hears the board say so). A board of a website's pages is real already.
        var realistic = data["Style"] is JsonObject chosenStyle && string.Equals(Text(chosenStyle["Preset"]), Storyboards.RealisticPreset, StringComparison.Ordinal);
        var keyframes = realistic || film;
        if (keyframes && !imagined)
            return "REALISTIC_NEEDS_IMAGINED: the realistic preset makes photographs of an imagined story, and this board is drawn from a website's pages, which are real already. Draw it in another style (minimal or hitchcock), or leave Style out.";
        // A redesign steers the board (2026-10-09, the owner: a request made in the director console never reached the brief): the person's
        // words come with it, the Generator records them, and the brief notes them. A first design has its brief already.
        // A board being drawn counts as one the person has: a design sent beside it changes what they asked for. A failed one drew nothing.
        static bool Standing(AssetDto b) => !Storyboards.IsKeyframes(b) && b.Status is "ready" or "pending" && b.PurgedAt is null;
        var (okPlans, earlierBoards) = await Storyboards.BoardsAsync(reader, tenantId, production.ProjectId, productionId, seen => seen.Any(Standing));
        if (!okPlans) return "The asset store could not be read; try again.";
        var redesign = earlierBoards.Any(Standing);
        // A board the person has is made into photographs by derive-keyframes, never designed again as realistic (the director did that on
        // 2026-10-08): it would redraw the board they approved, on their key, and photograph the new drawing.
        if (film && redesign)
            return "FILM_HAS_BOARD: this production has a storyboard already, and a film designed with its board is for a NEW story. For the film of the board the person has, send make-film with TenantId and this ProductionId: its keyframes, the film and the cut follow by themselves.";
        if (keyframes && redesign)
            return "REALISTIC_HAS_BOARD: this production has a storyboard already, and the realistic preset is for a NEW story. To make the board the person has into photographs, send derive-keyframes with a fresh CorrelationId, TenantId and this ProductionId, nothing else. To change the story itself, change that board (the panel commands), then derive-keyframes from it.";
        // Drawn in pencil when asked realistic, or for a film with no look named (the person named one: the board is drawn in it).
        if (realistic || film && !styleNamed) data["Style"] = new JsonObject { ["Preset"] = Storyboards.RealisticDrawnIn };
        if (string.IsNullOrWhiteSpace(Str(data, "Request")) || !redesign)
        {
            // A first design is not a steering: its brief says what was asked already.
            data.Remove("Request");
            if (redesign)
                return "REQUEST_REQUIRED: this production has a storyboard already, so this design changes it: send Request, what the person asked for in their own words. It is noted on the production's brief as a steering decision.";
        }
        if (await StampCastSheetAsync(data, tenantId, production.ProjectId, productionId, reader) is { } notSheet) return notSheet;

        var maxPanels = FeatureSettings.ValueOf(settings, account, FeatureSettings.Storyboards, FeatureSettings.MaxPanels);
        var ceiling = FeatureSettings.Find(settings, FeatureSettings.Storyboards)!.SettingNamed(FeatureSettings.MaxPanels)!.Maximum;
        if (panels.Count > maxPanels)
            return $"TOO_MANY_PANELS: this storyboard has {panels.Count} panels and the account allows {maxPanels} in one storyboard (its storyboards maxPanels setting). Merge panels, or split the story into two storyboards — or, when the person asks for longer boards, set-feature-setting with Feature storyboards, Name maxPanels and a Value up to {ceiling} (a panel is billed to their own OpenAI key).";

        var perDay = FeatureSettings.ValueOf(settings, account, FeatureSettings.Storyboards, FeatureSettings.BoardsPerDay);
        var (okCount, started) = await BoardsStartedAsync(reader, tenantId, expectations);
        if (!okCount) return "The asset store could not be read; try again.";
        // A realistic board is two (2026-10-18, the review): the pencil board now and its keyframes once it is ready, which derive-keyframes counts.
        var boardsAsked = keyframes ? 2 : 1;
        if (!drawsNothing && keyframes && perDay < boardsAsked)
            return $"DAILY_LIMIT: a realistic board is two storyboards (the drawing and its keyframes), and this account's storyboards boardsPerDay setting allows {perDay} in 24 hours, so waiting does not help. Draw it in another style, or, when the person asks for realistic boards, set-feature-setting with Feature storyboards, Name boardsPerDay and a Value of at least 2 (up to {FeatureSettings.Find(settings, FeatureSettings.Storyboards)!.SettingNamed(FeatureSettings.BoardsPerDay)!.Maximum}).";
        if (!drawsNothing && started + boardsAsked > perDay)
            return $"DAILY_LIMIT: this account has started {started} storyboards in the last 24 hours{(keyframes ? " and a realistic board is two (the drawing and its keyframes)" : "")}, and its storyboards boardsPerDay setting allows {perDay}.{await FreesUpAsync(reader, tenantId, "storyboard", started, perDay, boardsAsked)} Try again then — or, when the person asks for more, set-feature-setting with Feature storyboards, Name boardsPerDay and a Value up to {FeatureSettings.Find(settings, FeatureSettings.Storyboards)!.SettingNamed(FeatureSettings.BoardsPerDay)!.Maximum}.";

        // The film's own limits (Sudio.Docs#92), before anything is drawn: the account's films a day, and its seconds from the panels' timing.
        if (film && await CheckFilmLimitsAsync(panels.Select(p => Text((p as JsonObject)?["Timing"])), tenantId, reader, settings, account) is { } filmLimit) return filmLimit;

        // Each panel's frame, read last: the stills are the many reads, and every cheaper refusal has been said by now.
        // One read of each still and each walk, for the stamping and the page's words alike.
        var (stills, walked) = (new Dictionary<string, AssetDto?>(StringComparer.Ordinal), new Dictionary<string, AssetDto?>(StringComparer.Ordinal));
        if (!imagined && await StampPanelFramesAsync(panels, tenantId, production.ProjectId, reader, stills, walked) is { } notUsable) return notUsable;
        // What the page says (Sudio.Docs#129): the labels the walk clicks, and the walk's end, read from the steps the stills were kept on.
        if (!imagined && await CheckPageWordsAsync(panels, written, whole, panelCommand: writtenByChange is not null, tenantId, reader, stills, walked) is { } offPage) return offPage;

        data["CorrelationId"] = storyboardId;
        data["ProductionId"] = productionId;
        data["ProjectId"] = production.ProjectId;
        data["Imagined"] = imagined;
        // The wish for keyframes is the edge's word, whatever a caller sent.
        if (keyframes) data["Keyframes"] = true; else data.Remove("Keyframes");
        if (film) data["Film"] = true; else data.Remove("Film");
        // Only a style taken from samples has references (the Generator holds a preset's own sheets); a caller's never survives.
        if (references.Count > 0) data["StyleReferences"] = references; else data.Remove("StyleReferences");
        StampModelProviderKeys(data, account);
        // Who draws, and which model: always the edge's, whatever a caller sent (the Generator obeys the stamp; absent = OpenAI, its configured model).
        data.Remove("Provider"); data.Remove(ModelField);
        data["Provider"] = provider;
        if (feature is not null && FeatureModels.Effective(feature, account).Model is { } model) data[ModelField] = model;
        // Accepted: a board that draws counts toward the account's day from now on (Sudio.Docs#47).
        if (!drawsNothing) expectations?.HoldBoard(tenantId, storyboardId);
        ce.Data = data;
        return null;
    }

    /// <summary>
    /// The account's storyboards started in the last 24 hours (Sudio.Docs#47): the boards this edge holds, shown by the store or not, and every
    /// other board the store counts. Read under the account's <see cref="CompositionExpectations.BoardDayAsync"/> where a board is made.
    /// </summary>
    private static async Task<(bool Ok, long Started)> BoardsStartedAsync(IDataReader reader, string tenantId, CompositionExpectations? expectations)
    {
        var held = expectations?.HeldBoards(tenantId) ?? [];
        var (ok, others) = await reader.TryCountStoryboardsAsync(tenantId, DateTime.UtcNow.AddDays(-1), [.. held.Select(Storyboards.AssetIdOf)]);
        return (ok, others + held.Count);
    }

    /// <summary>
    /// derive-keyframes (2026-10-08, Synion.Docs#59): a film's keyframes, every drawn panel of the production's READY storyboard redrawn as a
    /// photograph with the same composition, on the studio's own GPU whatever the account's storyboards model is. The person names nothing
    /// but the production: the board is the one a change follows (get-production storyboard.readyId), never a keyframe board itself.
    /// Refused, each in words an agent can act on: the production missing or archived, its project archived, the id already used, no ready
    /// board (NO_READY_BOARD), a board drawn from a site's pages (BOARD_OF_PAGES: they are real already), the production's keyframes still
    /// being made (KEYFRAMES_DRAWING: a second job would draw them twice) and the account's boardsPerDay reached (DAILY_LIMIT). Then
    /// everything the Generator needs is stamped from that board, whatever a caller sent: ProjectId, FromStoryboardId, Title, Cast, the
    /// picture of its people (CastPicture: Given when it is the person's own, never when it is a board's drawing) and its DRAWN panels in
    /// order, each with its words and its picture (Panels).
    /// </summary>
    private static async Task<string?> EnrichKeyframesAsync(CloudEventRequest ce, string tenantId, IDataReader reader, AppSettings? settings, CompositionExpectations? expectations = null)
    {
        var data = Payload(ce);
        if (data is null) return "The payload is not a JSON object.";
        if (NotText(data, ["CorrelationId", "ProductionId"]) is { } notText) return notText;
        foreach (var filled in new[] { "ProjectId", "FromStoryboardId", "Title", "Cast", "CastPicture", "Panels" }) data.Remove(filled);
        var storyboardId = Str(data, "CorrelationId")?.ToLowerInvariant();
        if (storyboardId is null || !Guid.TryParse(storyboardId, out _)) return $"CorrelationId must be a fresh UUID you mint: it becomes the keyframe board's id, {Storyboards.AssetPrefix}{{CorrelationId}} (get-asset).";
        var productionId = Str(data, "ProductionId")?.ToLowerInvariant();
        if (productionId is null || !Guid.TryParse(productionId, out _)) return "ProductionId must be the production's uuid: the production whose storyboard is made real.";

        var (okProduction, production) = await reader.TryGetProductionAsync(tenantId, productionId);
        if (!okProduction) return "The production store could not be read; try again.";
        if (production is null) return $"No production '{productionId}' for this tenant: list-productions shows the project's videos and storyboards.";
        if (string.Equals(production.Status, "archived", StringComparison.OrdinalIgnoreCase)) return $"Production '{productionId}' is archived: it takes no more work.";
        var (okProject, project) = await reader.TryGetProjectAsync(tenantId, production.ProjectId);
        if (!okProject) return "The project store could not be read; try again.";
        if (project is null || !project.IsActive) return $"Project '{production.ProjectId}' is archived: its library is expiring, so nothing new is made in it.";

        var (okExisting, existing) = await reader.TryGetAssetAsync(tenantId, Storyboards.AssetIdOf(storyboardId));
        if (!okExisting) return "The asset store could not be read; try again.";
        if (existing is not null) return $"A storyboard '{storyboardId}' already exists: keyframes are made once under their id. Mint a fresh UUID.";

        // Every board of the production, page by page: a pending keyframe board or the ready plan may lie past any page (Copilot's review).
        var (okBoards, boards) = await Storyboards.BoardsAsync(reader, tenantId, production.ProjectId, productionId, _ => false);
        if (!okBoards) return "The asset store could not be read; try again.";
        if (boards.FirstOrDefault(b => Storyboards.IsKeyframes(b) && b.Status == "pending" && b.PurgedAt is null) is { } drawing)
            return $"KEYFRAMES_DRAWING: this production's keyframes are being made now ({drawing.Id}): wait for them (get-asset; get-production keyframes), and tell the person what its handling says. Asking again would draw them twice.";
        var ready = boards.FirstOrDefault(b => !Storyboards.IsKeyframes(b) && b.Status == "ready" && b.PurgedAt is null);
        var drawn = ready is null ? [] : Storyboards.Stored(ready);
        if (ready?.Storyboard is not { } board || drawn.Count == 0)
            return "NO_READY_BOARD: this production has no finished storyboard to make real. Design one first (design-a-storyboard), or, when one is being drawn, wait for get-asset to say ready; then ask again.";
        if (!board.Imagined)
            return $"BOARD_OF_PAGES: storyboard '{ready.CorrelationId}' was drawn from a site's pages, and those pages are real already: keyframes are made of an imagined story (a board designed with Imagined true).";

        var (okAccount, account) = await reader.TryGetUserProfileAsync(tenantId);
        if (!okAccount) return "The account store could not be read; try again.";
        var perDay = FeatureSettings.ValueOf(settings, account, FeatureSettings.Storyboards, FeatureSettings.BoardsPerDay);
        var (okCount, started) = await BoardsStartedAsync(reader, tenantId, expectations);
        if (!okCount) return "The asset store could not be read; try again.";
        // A realistic board's own keyframes were counted when it was designed (two boards): never refused for the day here (Synion.Docs#59).
        if (started >= perDay && !Storyboards.KeyframesComing(ready, boards, DateTime.UtcNow))
            return $"DAILY_LIMIT: this account has started {started} storyboards in the last 24 hours (keyframes count as one), and its storyboards boardsPerDay setting allows {perDay}.{await FreesUpAsync(reader, tenantId, "storyboard", started, perDay, 1)} Try again then — or, when the person asks for more, set-feature-setting with Feature storyboards, Name boardsPerDay and a Value up to {FeatureSettings.Find(settings, FeatureSettings.Storyboards)!.SettingNamed(FeatureSettings.BoardsPerDay)!.Maximum}.";

        // Who the people are: the picture of them the board followed. The person's own (a photo or a drawing of theirs) is who they are as
        // it is; a board's own drawing (its sheet, or an earlier board's) is made into a photograph first.
        if (board.CastSheet is { HasPicture: true } sheet)
        {
            var given = string.Equals(sheet.Status, "given", StringComparison.OrdinalIgnoreCase);
            var assetId = sheet.AssetId?.Trim().ToLowerInvariant();
            if (given && !string.IsNullOrEmpty(assetId))
            {
                var (okSheet, picture) = await reader.TryGetAssetAsync(tenantId, assetId);
                if (!okSheet) return "The asset store could not be read; try again.";
                if (picture is null || string.Equals(picture.Source, Storyboards.PanelSource, StringComparison.OrdinalIgnoreCase)) given = false;
            }
            var stamped = new JsonObject { ["StorageKey"] = sheet.StorageKey, ["ContentType"] = (sheet.ContentType ?? "image/png").Trim().ToLowerInvariant(), ["Given"] = given };
            if (!string.IsNullOrEmpty(assetId)) stamped["AssetId"] = assetId;
            data["CastPicture"] = stamped;
        }
        var panels = new JsonArray();
        foreach (var p in drawn)
        {
            var panel = new JsonObject { ["Shows"] = p.Shows };
            if (p.Words is not null) panel["Words"] = p.Words;
            if (p.Camera is not null) panel["Camera"] = p.Camera;
            if (p.Timing is not null) panel["Timing"] = p.Timing;
            var picture = new JsonObject { ["StorageKey"] = p.StorageKey, ["ContentType"] = (p.ContentType ?? "image/png").Trim().ToLowerInvariant() };
            if (p.Bytes is > 0) picture["Bytes"] = p.Bytes;
            if (p.Width is > 0 && p.Height is > 0) { picture["Width"] = p.Width; picture["Height"] = p.Height; }
            panel["Picture"] = picture;
            panels.Add(panel);
        }
        data["CorrelationId"] = storyboardId;
        data["ProductionId"] = productionId;
        data["ProjectId"] = production.ProjectId;
        data["FromStoryboardId"] = ready.CorrelationId.Trim().ToLowerInvariant();
        data["Title"] = board.Title;
        if (!string.IsNullOrWhiteSpace(board.Cast)) data["Cast"] = board.Cast;
        data["Panels"] = panels;
        expectations?.HoldBoard(tenantId, storyboardId);
        ce.Data = data;
        return null;
    }

    /// <summary>
    /// shoot-film (2026-10-08, Synion.Docs#60): a production's film, one clip per keyframe of its newest READY keyframe board, shot by the
    /// studio's own GPU on the account's films model. The person names nothing but the production. Refused, each in words: the production
    /// missing or archived, its project archived, the id already used, no ready keyframes (NO_KEYFRAMES), the production's film being shot
    /// now (FILM_SHOOTING: a second job would shoot it twice), the account's filmsPerDay reached (DAILY_LIMIT) and a film longer than its
    /// secondsPerFilm (FILM_TOO_LONG: its clips' seconds added up, as the Generator will read them from the panels' timing). Then
    /// everything the Generator needs is stamped from that board, whatever a caller sent: ProjectId, FromKeyframesId, Title, Cast, Model
    /// (the account's films model), and its made keyframes in order with their words and pictures (Clips).
    /// </summary>
    private static async Task<string?> EnrichFilmAsync(CloudEventRequest ce, string tenantId, IDataReader reader, AppSettings? settings)
    {
        var data = Payload(ce);
        if (data is null) return "The payload is not a JSON object.";
        if (NotText(data, ["CorrelationId", "ProductionId"]) is { } notText) return notText;
        foreach (var filled in new[] { "ProjectId", "FromKeyframesId", "Title", "Cast", "Model", "Clips" }) data.Remove(filled);
        var filmId = Str(data, "CorrelationId")?.ToLowerInvariant();
        if (filmId is null || !Guid.TryParse(filmId, out _)) return $"CorrelationId must be a fresh UUID you mint: it becomes the film's id, {Films.AssetPrefix}{{CorrelationId}} (get-asset).";
        var productionId = Str(data, "ProductionId")?.ToLowerInvariant();
        if (productionId is null || !Guid.TryParse(productionId, out _)) return "ProductionId must be the production's uuid: the production whose keyframes are shot.";

        var (okProduction, production) = await reader.TryGetProductionAsync(tenantId, productionId);
        if (!okProduction) return "The production store could not be read; try again.";
        if (production is null) return $"No production '{productionId}' for this tenant: list-productions shows the project's videos and storyboards.";
        if (string.Equals(production.Status, "archived", StringComparison.OrdinalIgnoreCase)) return $"Production '{productionId}' is archived: it takes no more work.";
        var (okProject, project) = await reader.TryGetProjectAsync(tenantId, production.ProjectId);
        if (!okProject) return "The project store could not be read; try again.";
        if (project is null || !project.IsActive) return $"Project '{production.ProjectId}' is archived: its library is expiring, so nothing new is made in it.";

        var (okExisting, existing) = await reader.TryGetAssetAsync(tenantId, Films.AssetIdOf(filmId));
        if (!okExisting) return "The asset store could not be read; try again.";
        if (existing is not null) return $"A film '{filmId}' already exists: a film is shot once under its id. Mint a fresh UUID.";

        var films = await reader.TryGetAssetsAsync(tenantId, production.ProjectId, productionId, Films.Kind, "pending", 1, null, null, null);
        if (!films.Success) return "The asset store could not be read; try again.";
        if (films.Assets.FirstOrDefault(f => f.PurgedAt is null) is { } shooting)
            return $"FILM_SHOOTING: this production's film is being shot now ({shooting.Id}): wait for it (get-asset; get-production film), and tell the person what its handling says; or, when they no longer want it, stop-film. Asking again would shoot it twice.";

        // Based on an earlier film (2026-10-08, the owner: shoot only the missing clips): that film of this production, the keyframes it was
        // shot from, and which of its clips are kept (landed, not named in Reshoot) and copied for free.
        var basedOn = await EarlierFilmAsync(data, tenantId, productionId, reader);
        if (basedOn.Refusal is { } refusedEarlier) return refusedEarlier;
        var earlier = basedOn.Film;
        AssetDto? keyframes;
        if (earlier is null)
        {
            var (okBoards, boards) = await Storyboards.BoardsAsync(reader, tenantId, production.ProjectId, productionId, seen => seen.Any(b => Storyboards.IsKeyframes(b) && b.Status == "ready"));
            if (!okBoards) return "The asset store could not be read; try again.";
            keyframes = boards.FirstOrDefault(b => Storyboards.IsKeyframes(b) && b.Status == "ready" && b.PurgedAt is null);
        }
        else
        {
            var (okFrom, from) = await reader.TryGetAssetAsync(tenantId, Storyboards.AssetIdOf(earlier.Film!.DerivedFrom ?? string.Empty));
            if (!okFrom) return "The asset store could not be read; try again.";
            keyframes = from is { Status: "ready", PurgedAt: null } && Storyboards.IsKeyframes(from) ? from : null;
            if (keyframes is null)
                return $"NO_KEYFRAMES: the keyframes film '{earlier.CorrelationId}' was shot from are gone, so its missing clips cannot start from them. Shoot a new film from the newest keyframes (shoot-film without BasedOnFilmId).";
        }
        var made = keyframes is null ? [] : Storyboards.Stored(keyframes);
        if (keyframes?.Storyboard is not { } board || made.Count == 0)
            return "NO_KEYFRAMES: this production has no finished keyframes to shoot. Make them first (derive-keyframes, from its ready storyboard), or, when they are being made, wait for get-asset to say ready; then ask again.";
        var keep = new FilmClipDto?[made.Count];
        if (earlier is not null)
        {
            var earlierClips = earlier.Film!.Clips;
            if (earlierClips.Count != made.Count || made.Select((p, i) => earlierClips.FirstOrDefault(c => c.Index == i)?.Shows == p.Shows).Any(same => !same))
                return $"FILM_CHANGED: film '{earlier.CorrelationId}' no longer matches the keyframes it was shot from, so its clips cannot be kept beside new ones. Shoot a new film (shoot-film without BasedOnFilmId).";
            if (basedOn.Reshoot.Where(i => i >= made.Count).Select(i => (int?)i).FirstOrDefault() is { } outside)
                return $"Reshoot names clip {outside}, and film '{earlier.CorrelationId}' has {made.Count} clips (indexes 0 to {made.Count - 1}).";
            for (var i = 0; i < made.Count; i++)
                if (earlierClips.FirstOrDefault(c => c.Index == i) is { IsReady: true, StorageKey.Length: > 0, Bytes: > 0, Width: > 0, Height: > 0, DurationMs: > 0 } landed && !basedOn.Reshoot.Contains(i))
                    keep[i] = landed;
            if (keep.All(k => k is not null))
                return $"NOTHING_TO_SHOOT: every clip of film '{earlier.CorrelationId}' landed. Name the clips the person wants shot again in Reshoot (their index), or shoot a new film without BasedOnFilmId.";
        }

        var (okAccount, account) = await reader.TryGetUserProfileAsync(tenantId);
        if (!okAccount) return "The account store could not be read; try again.";
        var perDay = FeatureSettings.ValueOf(settings, account, FeatureSettings.Films, FeatureSettings.FilmsPerDay);
        var (okCount, started) = await reader.TryCountFilmsAsync(tenantId, DateTime.UtcNow.AddDays(-1));
        if (!okCount) return "The asset store could not be read; try again.";
        if (started >= perDay)
            return $"DAILY_LIMIT: this account has started {started} films in the last 24 hours, and its films filmsPerDay setting allows {perDay}.{await FreesUpAsync(reader, tenantId, "film", started, perDay, 1)} Try again then — or, when the person asks for more, set-feature-setting with Feature films, Name filmsPerDay and a Value up to {FeatureSettings.Find(settings, FeatureSettings.Films)!.SettingNamed(FeatureSettings.FilmsPerDay)!.Maximum}.";
        var seconds = made.Where((_, i) => keep[i] is null).Sum(p => Films.SecondsOf(p.Timing));
        var most = FeatureSettings.ValueOf(settings, account, FeatureSettings.Films, FeatureSettings.SecondsPerFilm);
        if (seconds > most)
            return $"FILM_TOO_LONG: this film would shoot {seconds:0.#} seconds ({keep.Count(k => k is null)} clips, each as long as its panel's timing says), and the account's films secondsPerFilm setting allows {most}. Shorten the panels' timing on the storyboard, or, when the person asks for longer films, set-feature-setting with Feature films, Name secondsPerFilm and a Value up to {FeatureSettings.Find(settings, FeatureSettings.Films)!.SettingNamed(FeatureSettings.SecondsPerFilm)!.Maximum}.";

        var clips = new JsonArray();
        foreach (var (p, i) in made.Select((p, i) => (p, i)))
        {
            var clip = new JsonObject { ["Shows"] = p.Shows };
            if (p.Words is not null) clip["Words"] = p.Words;
            if (p.Camera is not null) clip["Camera"] = p.Camera;
            if (p.Timing is not null) clip["Timing"] = p.Timing;
            var start = new JsonObject { ["StorageKey"] = p.StorageKey, ["ContentType"] = (p.ContentType ?? "image/png").Trim().ToLowerInvariant() };
            if (p.Bytes is > 0) start["Bytes"] = p.Bytes;
            if (p.Width is > 0 && p.Height is > 0) { start["Width"] = p.Width; start["Height"] = p.Height; }
            clip["Start"] = start;
            if (keep[i] is { } kept)
                clip["Kept"] = new JsonObject { ["StorageKey"] = kept.StorageKey, ["ContentType"] = kept.ContentType ?? "video/mp4", ["Bytes"] = kept.Bytes, ["Width"] = kept.Width, ["Height"] = kept.Height, ["DurationMs"] = kept.DurationMs };
            clips.Add(clip);
        }
        data.Remove("Reshoot");
        if (earlier is null) data.Remove("BasedOnFilmId"); else data["BasedOnFilmId"] = earlier.CorrelationId.Trim().ToLowerInvariant();
        data["CorrelationId"] = filmId;
        data["ProductionId"] = productionId;
        data["ProjectId"] = production.ProjectId;
        data["FromKeyframesId"] = keyframes!.CorrelationId.Trim().ToLowerInvariant();
        data["Title"] = board.Title;
        if (!string.IsNullOrWhiteSpace(board.Cast)) data["Cast"] = board.Cast;
        if (FeatureModels.EffectiveModel(settings, FeatureSettings.Films, account) is { } model) data["Model"] = model;
        data["Clips"] = clips;
        ce.Data = data;
        return null;
    }

    private sealed record EarlierFilm(AssetDto? Film, IReadOnlySet<int> Reshoot, string? Refusal);

    /// <summary>shoot-film's BasedOnFilmId and Reshoot (2026-10-08): the earlier film of this production, and the landed clips to shoot again; none = a film of its own.</summary>
    private static async Task<EarlierFilm> EarlierFilmAsync(JsonObject data, string tenantId, string productionId, IDataReader reader)
    {
        var reshoot = new HashSet<int>();
        if (data["Reshoot"] is JsonArray listed)
            foreach (var n in listed)
            {
                if (n is not JsonValue v || !v.TryGetValue<int>(out var i) || i < 0) return new(null, reshoot, "Reshoot lists clip indexes (film.clips[].index): whole numbers from 0.");
                reshoot.Add(i);
            }
        if (data["BasedOnFilmId"] is null)
            return reshoot.Count > 0 ? new(null, reshoot, "Reshoot goes with BasedOnFilmId: the film whose clips are shot again.") : new(null, reshoot, null);
        var id = Str(data, "BasedOnFilmId")?.ToLowerInvariant();
        if (id is null || !Guid.TryParse(id, out _)) return new(null, reshoot, "BasedOnFilmId must be the uuid of an earlier film of this production: get-production film.id.");
        var (ok, film) = await reader.TryGetAssetAsync(tenantId, Films.AssetIdOf(id));
        if (!ok) return new(null, reshoot, "The asset store could not be read; try again.");
        if (!Films.Is(film) || film!.Film is null || !string.Equals(film.ProductionId, productionId, StringComparison.OrdinalIgnoreCase))
            return new(null, reshoot, $"No film '{id}' of this production: get-production names its newest film (film.id).");
        if (film.PurgedAt is not null) return new(null, reshoot, $"Film '{id}' was removed and its clips with it: shoot a new film without BasedOnFilmId.");
        return new(film, reshoot, null);
    }

    /// <summary>stop-film (2026-10-08): only a film of this tenant that is being shot can be stopped; anything else is said in words.</summary>
    private static async Task<string?> CheckStopFilmAsync(CloudEventRequest ce, string tenantId, IDataReader reader)
    {
        var data = Payload(ce);
        if (data is null) return "The payload is not a JSON object.";
        var filmId = Str(data, "CorrelationId")?.ToLowerInvariant();
        if (filmId is null || !Guid.TryParse(filmId, out _)) return "CorrelationId must be the film's id: shoot-film's CorrelationId (get-production film.id).";
        var (ok, film) = await reader.TryGetAssetAsync(tenantId, Films.AssetIdOf(filmId));
        if (!ok) return "The asset store could not be read; try again.";
        if (!Films.Is(film)) return $"FILM_NOT_SHOOTING: no film '{filmId}' for this tenant: get-production names its newest film (film.id).";
        if (!string.Equals(film!.Status, "pending", StringComparison.OrdinalIgnoreCase))
            return $"FILM_NOT_SHOOTING: film '{filmId}' is {film.Status}: nothing of it is being shot. Its missing clips can be shot with shoot-film and BasedOnFilmId.";
        data["CorrelationId"] = filmId;
        ce.Data = data;
        return null;
    }

    /// <summary>
    /// The storyboard's style: ONE of a preset of the studio's, the person's directions, or the person's own sample images
    /// (1..5 READY images of the production's project, each a PNG, JPEG or WebP, listed once). None given is the studio's
    /// default preset, stamped here (owner, 2026-10-04: the agent draws, says which style was used and that another can be
    /// asked for; it no longer asks first). More than one is refused (STYLE_REQUIRED). On success the Style carries only the
    /// one in force (trimmed, a preset lowercased) and the samples' storage keys come back, in order, as the StyleReferences.
    /// </summary>
    /// <summary>
    /// When what was asked fits under a daily limit again (Sudio.Docs#131): as many of the oldest items counted in the rolling 24 hours
    /// as must leave for <paramref name="asked"/> more to fit (two for a realistic board; several under a lowered setting), the last of
    /// them plus a day. Read only on the way to a DAILY_LIMIT refusal; said as a sentence with the time in UTC and how long that is, or
    /// nothing when it cannot be read.
    /// </summary>
    private static async Task<string> FreesUpAsync(IDataReader reader, string tenantId, string kind, long started, int perDay, int asked)
    {
        var now = DateTime.UtcNow;
        var needed = Queries.UsageQueries.Needed(started, perDay, asked);
        var (ok, times) = await reader.TryGetOldestStartedAsync(tenantId, kind, now.AddDays(-1), needed);
        if (!ok || Queries.UsageQueries.FreesUpAt(times, needed) is not { } at) return "";
        var wait = at - now;
        var span = wait.TotalMinutes < 1 ? "in a moment" : wait.TotalMinutes < 90 ? $"in {Math.Ceiling(wait.TotalMinutes)} minutes" : $"in about {Math.Round(wait.TotalHours)} hours";
        return $" The next one frees up at {at:HH:mm} UTC ({span}).";
    }

    private static async Task<(string? Refusal, JsonArray References)> CheckStoryboardStyleAsync(JsonObject data, string tenantId, string projectId, IDataReader reader)
    {
        if (data["Style"] is not JsonObject style)
        {
            if (Sent(data, "Style")) return ("Style must be an object holding one of Preset, SampleAssetIds or Directions, or leave it out for the studio's default.", []);
            style = [];
        }
        if (NotText(style, ["Preset", "Directions"], "Style.") is { } notText) return (notText, []);
        var preset = Text(style["Preset"])?.Trim().ToLowerInvariant();
        var directions = Text(style["Directions"])?.Trim();
        if (Sent(style, "SampleAssetIds") && style["SampleAssetIds"] is not JsonArray) return ("Style.SampleAssetIds must be a list of image asset ids (asset://image/{uuid}), one to five.", []);
        var samples = style["SampleAssetIds"] as JsonArray;
        var given = new[] { !string.IsNullOrEmpty(preset), !string.IsNullOrEmpty(directions), samples is { Count: > 0 } }.Count(g => g);
        if (given > 1) return ($"STYLE_REQUIRED: Style names {given} styles at once, and a storyboard is drawn in ONE. Send only the one the person asked for — their sample images (Style.SampleAssetIds), their directions (Style.Directions) or a preset (Style.Preset: {Storyboards.PresetWords}) — or leave Style out for {Storyboards.DefaultPreset}.", []);
        // None given: the studio's default. The agent says which style was used and that another can be asked for (list-storyboard-styles).
        if (given == 0) preset = Storyboards.DefaultPreset;

        var chosen = new JsonObject();
        var references = new JsonArray();
        if (!string.IsNullOrEmpty(preset))
        {
            if (!Storyboards.IsPreset(preset))
                return ($"Style.Preset '{preset}' is not one of the studio's styles: {Storyboards.PresetWords}. For any other look, send the person's sample images (Style.SampleAssetIds) or their directions (Style.Directions) instead.", []);
            chosen["Preset"] = preset;
        }
        else if (!string.IsNullOrEmpty(directions)) chosen["Directions"] = directions;
        else
        {
            if (samples!.Count > Storyboards.MaxSamples)
                return ($"Style.SampleAssetIds names {samples.Count} images: a style is taken from one to {Storyboards.MaxSamples} samples. Keep the ones that show the look best.", []);
            var ids = new JsonArray();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < samples.Count; i++)
            {
                var id = Text(samples[i])?.Trim().ToLowerInvariant();
                if (string.IsNullOrEmpty(id)) return ($"Style.SampleAssetIds[{i}] must be an image asset id (asset://image/{{uuid}}) of this project.", []);
                if (!seen.Add(id)) return ($"Style.SampleAssetIds names '{id}' twice: list each sample once.", []);
                var (ok, asset) = await reader.TryGetAssetAsync(tenantId, id);
                if (!ok) return ("The asset store could not be read; try again.", []);
                if (ImageRefusal($"Style sample '{id}'", "a sample", asset, projectId) is { } why)
                    return ($"{why} A style sample is a READY image of the production's project: bring the person's sample in with import-asset (Kind image) or request-upload, wait for get-asset to say ready, then name it.", []);
                ids.Add(id);
                references.Add(new JsonObject { ["StorageKey"] = asset!.StorageKey, ["ContentType"] = asset.ContentType!.Trim().ToLowerInvariant() });
            }
            chosen["SampleAssetIds"] = ids;
        }
        data["Style"] = chosen;
        return (null, references);
    }

    /// <summary>
    /// Why an asset cannot be an image the drawing reads — a style sample, a panel's frame — or null when it can: a READY image
    /// of this project, its file still there, of a type the drawing provider reads. <paramref name="what"/> names it in the
    /// caller's own words ("Style sample '…'"), <paramref name="a"/> is the noun the type is refused with ("a sample").
    /// </summary>
    private static string? ImageRefusal(string what, string a, AssetDto? asset, string projectId)
    {
        if (asset is null) return $"{what} is not an asset of this tenant.";
        if (!string.Equals(asset.Kind, "image", StringComparison.OrdinalIgnoreCase)) return $"{what} is a {asset.Kind}, not an image.";
        if (!string.Equals(asset.ProjectId, projectId, StringComparison.OrdinalIgnoreCase)) return $"{what} belongs to another project.";
        if (asset.PurgedAt is not null) return $"{what} has been removed (its file is gone).";
        if (!string.Equals(asset.Status, "ready", StringComparison.OrdinalIgnoreCase)) return $"{what} is not ready yet (or failed).";
        if (string.IsNullOrWhiteSpace(asset.StorageKey)) return $"{what} has no file yet.";
        if (asset.ContentType is not { } type || !Storyboards.SampleContentTypes.Contains(type.Trim().ToLowerInvariant()))
            return $"{what} is {(string.IsNullOrWhiteSpace(asset.ContentType) ? "of an unknown type" : asset.ContentType)}: {a} is a PNG, JPEG or WebP image.";
        return null;
    }

    /// <summary>
    /// What a storyboard is drawn FROM (owner, 2026-10-04: "the storyboard should not be drawn guessing"). The test is whether
    /// the person gave a website: a site is rehearsed and EVERY panel names the still it is drawn from (FrameAssetId); with no
    /// site to look at — an ad idea, a pitch, a story in their words — the board is sent Imagined and NO panel names one. A
    /// panel with no frame on a board that is not Imagined is refused naming both ways out (FRAME_REQUIRED); a frame on an
    /// Imagined board is refused as one or the other (IMAGINED_WITH_FRAMES). Reads nothing. A caller's Frame, PageUrl and
    /// PageTitle are removed here, whichever kind of board it is: they are the edge's to write.
    /// </summary>
    /// <summary>
    /// Kept panels (2026-10-05, #48): a change to a board is a NEW board that keeps the unchanged panels. BasedOnStoryboardId names the READY
    /// storyboard of this production it follows; a panel with KeepFromPanel keeps the picture of that panel of it. The earlier panel's words
    /// (Shows, Words, Camera, Timing, FrameAssetId) fill in what the agent left out — a kept panel is the same panel — and its picture is
    /// stamped as Kept (storage key, type, size, the page it was taken on) for the Generator to copy, never a caller's. Refused, in words:
    /// a KeepFromPanel with no board (KEEP_NEEDS_BOARD), a board that is not a ready storyboard of this production or not of the same kind
    /// (BOARD_NOT_USABLE), an index that is not a drawn panel of it (PANEL_NOT_KEPT), and a design that keeps every panel (NOTHING_TO_DRAW).
    /// </summary>
    private static async Task<string?> StampKeptPanelsAsync(JsonObject data, JsonArray panels, string tenantId, string productionId, IDataReader reader, ISet<int>? sameLength = null)
    {
        foreach (var node in panels) if (node is JsonObject p) p.Remove("Kept");
        data.Remove("Carried");
        if (NotText(data, ["BasedOnStoryboardId"]) is { } notText) return notText;
        var basedOn = Str(data, "BasedOnStoryboardId")?.ToLowerInvariant();
        if (string.IsNullOrEmpty(basedOn)) { data.Remove("BasedOnStoryboardId"); basedOn = null; }
        if (basedOn is not null && !Guid.TryParse(basedOn, out _))
            return "BasedOnStoryboardId must be the uuid of a READY storyboard of this production (the storyboard id, without the asset://storyboard/ prefix): the board whose unchanged panels this design keeps.";

        var keeps = new List<(int Panel, int From)>();
        for (var i = 0; i < panels.Count; i++)
        {
            if (panels[i] is not JsonObject panel || !Sent(panel, "KeepFromPanel")) continue;
            var from = Whole(panel["KeepFromPanel"]);
            if (from is null || from < 0) return $"Panels[{i}].KeepFromPanel must be a whole number: the 0-based index of the panel of the BasedOnStoryboardId board whose picture this panel keeps.";
            keeps.Add((i, from.Value));
        }
        if (keeps.Count == 0) return null;
        if (basedOn is null)
            return $"KEEP_NEEDS_BOARD: Panels[{keeps[0].Panel}].KeepFromPanel names a panel to keep, and BasedOnStoryboardId says which board it is kept from: send the storyboard id of the READY board the person is changing.";

        var (ok, board) = await reader.TryGetAssetAsync(tenantId, Storyboards.AssetIdOf(basedOn));
        if (!ok) return "The asset store could not be read; try again.";
        if (board is null || !string.Equals(board.Kind, "storyboard", StringComparison.OrdinalIgnoreCase))
            return $"BOARD_NOT_USABLE: no storyboard '{basedOn}' for this tenant: list-assets kind=storyboard with the production's productionId shows its boards.";
        if (!string.Equals(board.ProductionId, productionId, StringComparison.OrdinalIgnoreCase))
            return $"BOARD_NOT_USABLE: storyboard '{basedOn}' belongs to another production: a panel keeps its picture only within the production.";
        if (!string.Equals(board.Status, "ready", StringComparison.OrdinalIgnoreCase))
            return $"BOARD_NOT_USABLE: storyboard '{basedOn}' is {board.Status}, not ready: a panel is kept only from a board whose drawing finished (get-asset on asset://storyboard/{basedOn}).";
        var earlier = board.Storyboard;
        var imagined = data["Imagined"] is JsonValue flag && flag.TryGetValue(out bool value) && value;
        if (earlier is null || earlier.Imagined != imagined)
            return $"BOARD_NOT_USABLE: storyboard '{basedOn}' is {(earlier?.Imagined == true ? "Imagined" : "drawn from a site's pages")} and this design is {(imagined ? "Imagined" : "not")}: a panel keeps its picture only on a board of the same kind.";

        foreach (var (index, from) in keeps)
        {
            var panel = (JsonObject)panels[index]!;
            var source = earlier.Panels.FirstOrDefault(p => p.Index == from);
            if (source is null) return $"PANEL_NOT_KEPT: Panels[{index}].KeepFromPanel is {from}, and storyboard '{basedOn}' has panels 0 to {earlier.Panels.Count - 1}.";
            if (!source.IsReady || string.IsNullOrWhiteSpace(source.StorageKey) || source.Bytes is not > 0)
                return $"PANEL_NOT_KEPT: panel {from} of storyboard '{basedOn}' is {source.Status}{(source.IsReady ? " but has no picture on record" : "")}: only a drawn panel keeps its picture. Write this panel anew (no KeepFromPanel on it).";
            if (string.IsNullOrWhiteSpace(Text(panel["Shows"]))) panel["Shows"] = source.Shows;
            if (!Sent(panel, "Words") && source.Words is not null) panel["Words"] = source.Words;
            if (!Sent(panel, "Camera") && source.Camera is not null) panel["Camera"] = source.Camera;
            if (!Sent(panel, "Timing") && source.Timing is not null) panel["Timing"] = source.Timing;
            // The length it already says, sent back in other words ("4 seconds" for "4 s") or the same: the panel's own Timing, unchanged (Sudio.Docs#127).
            else if (Sent(panel, "Timing") && Storyboards.SameLength(Text(panel["Timing"]), source.Timing)) { panel["Timing"] = source.Timing; sameLength?.Add(index); }
            if (!Sent(panel, "Continuity") && source.Continuity is not null) panel["Continuity"] = source.Continuity;
            // Its role and module (Sudio.Docs#128): a kept panel keeps them, as it keeps its words.
            if (!Sent(panel, "Role") && source.Role is not null) panel["Role"] = source.Role;
            if (!Sent(panel, "Module") && source.Module is not null) panel["Module"] = source.Module;
            if (!Sent(panel, "FrameAssetId") && source.FrameAssetId is not null) panel["FrameAssetId"] = source.FrameAssetId;
            // A ready panel's picture may have no measured size on record (an older board): the studio's size, as the embed shows it.
            panel["Kept"] = new JsonObject
            {
                ["StorageKey"] = source.StorageKey, ["ContentType"] = (source.ContentType ?? "image/png").Trim().ToLowerInvariant(), ["Bytes"] = source.Bytes,
                ["Width"] = source.Width is > 0 ? source.Width.Value : Storyboards.DefaultWidth, ["Height"] = source.Height is > 0 ? source.Height.Value : Storyboards.DefaultHeight,
                ["PageUrl"] = source.PageUrl, ["PageTitle"] = source.PageTitle
            };
        }
        // The panels left exactly as they were (the same picture and words) carry the earlier board's approvals and comments (Sudio.Docs#127).
        var carried = keeps.Where(k => earlier.Panels.FirstOrDefault(p => p.Index == k.From) is { } was && Same((JsonObject)panels[k.Panel]!, was))
            .Select(k => (JsonNode)new JsonObject { ["Index"] = k.Panel, ["FromIndex"] = k.From }).ToArray();
        if (carried.Length > 0) data["Carried"] = new JsonArray(carried); else data.Remove("Carried");
        // Every panel kept is a new version that draws nothing (2026-10-09): its words or its order changed, or panels left it. Only the
        // earlier board again, panel for panel and word for word, is refused.
        var order = earlier.Panels.OrderBy(p => p.Index).ToList();
        // A panel's role or module changed (Sudio.Docs#128) is a change too, though its picture and words, and so its approval, stay.
        if (keeps.Count == panels.Count && keeps.Count == order.Count && keeps.All(k => k.From == order[k.Panel].Index && Same((JsonObject)panels[k.Panel]!, order[k.Panel])
                && string.Equals(Text(panels[k.Panel]!["Role"]) ?? "", order[k.Panel].Role ?? "", StringComparison.Ordinal)
                && string.Equals(Text(panels[k.Panel]!["Module"]) ?? "", order[k.Panel].Module ?? "", StringComparison.Ordinal)))
            return "NOTHING_TO_DRAW: every panel keeps its picture and its words from the earlier board, in the same order, so this design would be that board again. Send what changes (write-panels for words, draw-panels for pictures, move-panel, remove-panel, add-panel), or show the person the board they already have.";
        data["BasedOnStoryboardId"] = basedOn;
        return null;

        static bool Same(JsonObject panel, StoryboardPanelDto was) =>
            string.Equals(Text(panel["Shows"]) ?? "", was.Shows ?? "", StringComparison.Ordinal) && string.Equals(Text(panel["Words"]) ?? "", was.Words ?? "", StringComparison.Ordinal)
            && string.Equals(Text(panel["Camera"]) ?? "", was.Camera ?? "", StringComparison.Ordinal) && string.Equals(Text(panel["Timing"]) ?? "", was.Timing ?? "", StringComparison.Ordinal)
            && string.Equals(Text(panel["Continuity"]) ?? "", was.Continuity ?? "", StringComparison.Ordinal);
    }

    /// <summary>
    /// The newest picture of the people the person gave for this production (2026-10-09): a board's cast sheet that is an image they brought
    /// in (an upload or an import, never a sheet a board drew), ready, of the production's project, of a type a drawing follows. Null when
    /// they never gave one, or it is gone; Success false when the store could not be read, never taken for "none".
    /// </summary>
    internal static async Task<(bool Success, AssetDto? Picture)> PersonsPictureAsync(string tenantId, string projectId, string productionId, IDataReader reader)
    {
        var (ok, boards) = await Storyboards.BoardsAsync(reader, tenantId, projectId, productionId, _ => false, withRemoved: true);
        if (!ok) return (false, null);
        var given = boards.Select(b => b.Storyboard?.CastSheet).Where(s => s is { Status: "given" } && !string.IsNullOrWhiteSpace(s.AssetId))
            .Select(s => s!.AssetId!.Trim().ToLowerInvariant()).Distinct();
        foreach (var id in given)
        {
            var (okAsset, asset) = await reader.TryGetAssetAsync(tenantId, id);
            if (!okAsset) return (false, null);
            if (asset is { PurgedAt: null } && string.Equals(asset.Kind, "image", StringComparison.OrdinalIgnoreCase) && string.Equals(asset.Status, "ready", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(asset.Source, Storyboards.PanelSource, StringComparison.OrdinalIgnoreCase) && string.Equals(asset.ProjectId, projectId, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(asset.StorageKey) && asset.ContentType is { } type && Storyboards.SampleContentTypes.Contains(type.Trim().ToLowerInvariant()))
                return (true, asset);
        }
        return (true, null);
    }

    /// <summary>
    /// The cast sheet (2026-10-05, #52): the picture every panel follows for WHO the people are. Named (CastSheetAssetId), it is a READY
    /// image of the production's project — a photo the person brought, or an earlier board's sheet — stamped as CastSheet for the
    /// Generator to follow instead of drawing the cast (CAST_SHEET_NOT_USABLE otherwise). A change of a board inherits the Cast of the
    /// board it follows when the design sends none (whatever sheet is then followed), and, with no sheet named, the earlier board's
    /// sheet while the Cast is what it was, so the same people stay the same people; a Cast that changed draws a new sheet. The board
    /// followed must be a ready storyboard of this production, or nothing is inherited. With neither, the Generator draws the cast
    /// first. A caller's CastSheet never survives.
    /// </summary>
    private static async Task<string?> StampCastSheetAsync(JsonObject data, string tenantId, string projectId, string productionId, IDataReader reader)
    {
        data.Remove("CastSheet");
        var id = Str(data, "CastSheetAssetId")?.ToLowerInvariant();
        if (string.IsNullOrEmpty(id)) data.Remove("CastSheetAssetId");
        var cast = Str(data, "Cast");

        // The board this design follows, when it is USABLE: a ready, unpurged storyboard of this production (a change that keeps a
        // panel had it checked already; one that rewrites every panel had not). Its Cast fills in what the design left out, whatever
        // sheet is then followed: the words and the picture are two things.
        AssetStoryboardDto? earlier = null;
        var basedOn = Str(data, "BasedOnStoryboardId")?.ToLowerInvariant();
        if (!string.IsNullOrEmpty(basedOn) && Guid.TryParse(basedOn, out _))
        {
            var (okBoard, board) = await reader.TryGetAssetAsync(tenantId, Storyboards.AssetIdOf(basedOn));
            if (!okBoard) return "The asset store could not be read; try again.";
            if (Storyboards.Is(board) && board!.PurgedAt is null && string.Equals(board.ProductionId, productionId, StringComparison.OrdinalIgnoreCase) && string.Equals(board.Status, "ready", StringComparison.OrdinalIgnoreCase))
                earlier = board.Storyboard;
            if (cast is null && !string.IsNullOrWhiteSpace(earlier?.Cast)) data["Cast"] = earlier!.Cast;
        }

        if (!string.IsNullOrEmpty(id))
        {
            var (ok, asset) = await reader.TryGetAssetAsync(tenantId, id);
            if (!ok) return "The asset store could not be read; try again.";
            if (ImageRefusal($"CastSheetAssetId '{id}'", "a cast sheet", asset, projectId) is { } why)
                return $"CAST_SHEET_NOT_USABLE: {why} The cast sheet is a READY image of the production's project: a photo or a drawing of the people the person brought in (import-asset Kind image, or request-upload; wait for get-asset to say ready), or an earlier board's cast sheet (get-asset on that board: storyboard.castSheet.assetId). Leave it out, and the Cast is drawn as a sheet first.";
            data["CastSheetAssetId"] = id;
            data["CastSheet"] = new JsonObject { ["StorageKey"] = asset!.StorageKey, ["ContentType"] = asset.ContentType!.Trim().ToLowerInvariant() };
            return null;
        }

        // The person's own picture of the people (2026-10-09, the owner: a board drawn again from the Cast's words dropped the photo they had
        // given): a design that names no picture follows the newest one they gave for this production, whatever the Cast says, unless it
        // asks for the people drawn from the words (DrawCast).
        var drawCast = data["DrawCast"] is JsonValue flag && flag.TryGetValue(out bool asked) && asked;
        data.Remove("DrawCast");
        // Drawn from the words means drawn from the words: no picture followed, neither theirs nor the earlier board's sheet.
        if (drawCast) return null;
        var (okPicture, given) = await PersonsPictureAsync(tenantId, projectId, productionId, reader);
        if (!okPicture) return "The asset store could not be read; try again.";
        if (given is not null)
        {
            data["CastSheetAssetId"] = given.Id.ToLowerInvariant();
            data["CastSheet"] = new JsonObject { ["StorageKey"] = given.StorageKey, ["ContentType"] = given.ContentType!.Trim().ToLowerInvariant() };
            return null;
        }

        // The earlier board's sheet, while the Cast is what it was (none sent = as it was; a Cast sent to a board that had none is a change too).
        if (earlier?.CastSheet is not { HasPicture: true } sheet) return null;
        if (cast is not null && !string.Equals(cast, earlier.Cast?.Trim(), StringComparison.Ordinal)) return null;
        if (!string.IsNullOrWhiteSpace(sheet.AssetId)) data["CastSheetAssetId"] = sheet.AssetId.Trim().ToLowerInvariant();
        data["CastSheet"] = new JsonObject { ["StorageKey"] = sheet.StorageKey, ["ContentType"] = (sheet.ContentType ?? "image/png").Trim().ToLowerInvariant() };
        return null;
    }

    private static (string? Refusal, bool Imagined) CheckStoryboardGrounding(JsonObject data, JsonArray panels)
    {
        var imagined = false;
        if (Sent(data, "Imagined") && (data["Imagined"] is not JsonValue flag || !flag.TryGetValue(out imagined)))
            return ("Imagined must be true or false: true when the person gave no website and the board is drawn from their words alone (then no panel names a frame), left out when there is a site to rehearse.", false);
        var unframed = new List<int>();
        for (var i = 0; i < panels.Count; i++)
        {
            if (panels[i] is not JsonObject panel) return ($"Panels[{i}] must be an object: Shows and, unless the board is Imagined, FrameAssetId.", false);
            panel.Remove("Frame");
            panel.Remove("PageUrl");
            panel.Remove("PageTitle");
            if (NotText(panel, ["FrameAssetId"], $"Panels[{i}].") is { } notText) return (notText, false);
            var frameId = Text(panel["FrameAssetId"])?.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(frameId))
            {
                panel.Remove("FrameAssetId");
                unframed.Add(i);
                continue;
            }
            if (imagined)
                return ($"IMAGINED_WITH_FRAMES: Imagined is true and Panels[{i}] names a frame ({frameId}): a storyboard is one or the other. The person gave a website: leave Imagined out and give EVERY panel the FrameAssetId of the step it shows (rehearse-walkthrough, then the rehearsal's steps). There is no site to look at (an idea, a pitch, a story in their words): keep Imagined true and take FrameAssetId off every panel.", false);
            panel["FrameAssetId"] = frameId;
        }
        if (!imagined && unframed.Count > 0)
            return ($"FRAME_REQUIRED: {(unframed.Count == panels.Count ? "no panel names a frame" : $"Panels[{string.Join("], Panels[", unframed)}] {(unframed.Count == 1 ? "names" : "name")} no frame")} (FrameAssetId) and Imagined is not true. A storyboard is drawn from what the pages really show, never guessed. Two ways on, by what the person gave you. THEY GAVE A WEBSITE (a URL, a site to show): rehearse-walkthrough the flow first (free), read the rehearsal's steps with get-asset, write each panel from what its step's page really says and name that step's frameAssetId as the panel's FrameAssetId. THEY GAVE NO WEBSITE and want a board of an idea (an ad, a pitch, a story): send Imagined true and name no frame. Never send Imagined true when the person gave a URL.", false);
        return (null, imagined);
    }

    /// <summary>
    /// Each panel's frame, resolved: a READY image of the production's project (PNG, JPEG or WebP, its file still there) that
    /// is not itself a drawn panel of a storyboard (FRAME_NOT_USABLE otherwise). The Generator reads no asset, so the edge
    /// stamps where the still is stored (Frame) and, when the still is a step's frame of a rehearsal or a recording, the page
    /// it was taken on (PageUrl, PageTitle: the step that kept this frame, found on the frame's own walk) — left out when the
    /// frame is an image the person brought in, or its walk no longer says. Each distinct asset is read once.
    /// </summary>
    private static async Task<string?> StampPanelFramesAsync(JsonArray panels, string tenantId, string projectId, IDataReader reader,
        Dictionary<string, AssetDto?>? frameCache = null, Dictionary<string, AssetDto?>? walkCache = null)
    {
        const string fix = "A panel's frame is a READY image of the production's project (PNG, JPEG or WebP, its file still there): a step's frameAssetId from the rehearsal (get-asset on asset://rehearsal/{its id}, steps[]) or from a recording, or an image the person gave you (import-asset Kind image, or request-upload). When the stills have gone, rehearse-walkthrough again: it is free.";
        var frames = frameCache ?? new Dictionary<string, AssetDto?>(StringComparer.Ordinal);
        var walks = walkCache ?? new Dictionary<string, AssetDto?>(StringComparer.Ordinal);
        for (var i = 0; i < panels.Count; i++)
        {
            var panel = (JsonObject)panels[i]!;
            // A kept panel's picture is copied, never drawn again: its frame is not read, and the page it was taken on is the earlier board's.
            if (panel["Kept"] is JsonObject kept)
            {
                if (kept["PageUrl"] is { } pageUrl) panel["PageUrl"] = pageUrl.DeepClone();
                if (kept["PageTitle"] is { } pageTitle) panel["PageTitle"] = pageTitle.DeepClone();
                continue;
            }
            var id = Text(panel["FrameAssetId"])!;
            if (!frames.TryGetValue(id, out var frame))
            {
                var (ok, read) = await reader.TryGetAssetAsync(tenantId, id);
                if (!ok) return "The asset store could not be read; try again.";
                frames[id] = frame = read;
            }
            if (ImageRefusal($"Panels[{i}].FrameAssetId '{id}'", "a frame", frame, projectId) is { } why) return $"FRAME_NOT_USABLE: {why} {fix}";
            if (string.Equals(frame!.Source, Storyboards.PanelSource, StringComparison.OrdinalIgnoreCase))
                return $"FRAME_NOT_USABLE: Panels[{i}].FrameAssetId '{id}' is a drawn panel of a storyboard, not a still of a page: a panel is drawn from what a page really shows, never from another drawing. {fix}";
            panel["Frame"] = new JsonObject { ["StorageKey"] = frame.StorageKey, ["ContentType"] = frame.ContentType!.Trim().ToLowerInvariant() };

            // Where the still was taken: the step that kept this frame, on the walk the frame came from.
            foreach (var walkId in WalksOf(frame))
            {
                if (!walks.TryGetValue(walkId, out var walk))
                {
                    var (ok, read) = await reader.TryGetAssetAsync(tenantId, walkId);
                    if (!ok) return "The asset store could not be read; try again.";
                    walks[walkId] = walk = read;
                }
                if (walk?.Steps?.FirstOrDefault(s => Same(s.FrameAssetId, id)) is not { } step) continue;
                if (!string.IsNullOrWhiteSpace(step.PageUrl)) panel["PageUrl"] = step.PageUrl.Trim();
                if (!string.IsNullOrWhiteSpace(step.PageTitle)) panel["PageTitle"] = step.PageTitle.Trim();
                break;
            }
        }
        return null;
    }

    /// <summary>
    /// The walks a still may be a step of: the asset it names as its source, else the rehearsal and the recording of its own
    /// correlation id (a recorder's frame carries its walk's uuid there, and nothing else links it back). None for an image
    /// the recorder did not take.
    /// </summary>
    private static IEnumerable<string> WalksOf(AssetDto frame)
    {
        if (frame.SourceAssetId?.Trim().ToLowerInvariant() is { } source
            && (source.StartsWith(Assets.RehearsalPrefix, StringComparison.Ordinal) || source.StartsWith(Assets.CapturePrefix, StringComparison.Ordinal)))
            yield return source;
        if (!string.Equals(frame.Source, "capturer", StringComparison.OrdinalIgnoreCase) || !Guid.TryParse(frame.CorrelationId, out _)) yield break;
        var walk = frame.CorrelationId!.Trim().ToLowerInvariant();
        yield return Assets.RehearsalPrefix + walk;
        yield return Assets.CapturePrefix + walk;
    }

    /// <summary>
    /// check-storyboard-design (platform scope, 2026-10-04): the storyboard process manager (storyboard-pm) asks the Generator to
    /// read a storyboard's pending panels with the provider, which takes the ACCOUNT's key. It sends it with the platform
    /// credential on the account's route; the keys stamped are those of the command's own TenantId whichever route it came on,
    /// so a check can never carry another account's key — or none, and fail every panel PROVIDER_KEY_MISSING.
    /// </summary>
    private static async Task<string?> EnrichCheckStoryboardAsync(CloudEventRequest ce, string tenantId, IDataReader reader)
    {
        var data = Payload(ce);
        if (data is null) return "The payload is not a JSON object.";
        var tenant = Str(data, "TenantId") is { Length: > 0 } own ? own : tenantId;
        if (await StampModelProviderKeysAsync(data, tenant, reader) is { } noKeys) return noKeys;
        ce.Data = data;
        return null;
    }

    /// <summary>set-feature-setting / clear-feature-setting (2026-10-04): the catalogue and the bounds are checked here (FeatureSettings), by name; Accounting keeps only the shape.</summary>
    private static async Task<string?> CheckFeatureSettingAsync(CloudEventRequest ce, bool clearing, AppSettings? settings, string tenantId, IDataReader reader)
    {
        var data = Payload(ce);
        if (data is null) return "The payload is not a JSON object.";
        if (NotText(data, ["Feature", "Name"]) is { } notText) return notText;
        if (FeatureSettings.Check(settings, data, clearing) is { } refusal) return refusal;
        // A model but the platform's runs only on the account's own usable key for the provider (2026-10-06, Synion.Docs#1): the
        // owner's rule is that an account without one runs the first model, with nothing to choose. Refused by name, with where the key is set.
        if (!clearing && Text(data["Name"]) == FeatureSettings.ModelSetting && FeatureCatalogue.Find(settings, Text(data["Feature"])) is { } feature
            && !string.Equals(Text(data["Value"]), feature.DefaultModel, StringComparison.Ordinal)
            && feature.Models.FirstOrDefault(m => string.Equals(m.Id, Text(data["Value"]), StringComparison.Ordinal)) is not { RunsOnPlatform: true })   // a model the platform runs itself: no key needed
        {
            var (ok, account) = await reader.TryGetUserProfileAsync(tenantId);
            if (!ok) return "The account store could not be read; try again.";
            var own = FeatureModels.OwnKey(feature, account);
            if (!FeatureModels.Usable(own))
            {
                var provider = ModelProviders.Of(settings).FirstOrDefault(p => p.Id == feature.Provider)?.Name ?? feature.Provider;
                return own is null
                    ? $"MODEL_NEEDS_OWN_KEY: {Text(data["Value"])} runs only on the account's own {provider} key, billed to it, and this account has none. The person sets it on their account page, under Integrations; until then {feature.Name} runs on {feature.DefaultModel}, the platform's."
                    : $"MODEL_NEEDS_OWN_KEY: the account's {provider} key needs attention ({ModelProviders.StateOf(own)}), so {Text(data["Value"])} cannot run on it. The person fixes it on their account page, under Integrations; until then {feature.Name} runs on {feature.DefaultModel}.";
            }
        }
        ce.Data = data;
        return null;
    }

    /// <summary>
    /// The account's own model provider keys (2026-09-13), ciphertext per provider, copied onto every command that calls a
    /// model (draft-script, narrate-script, design-look) so the component uses the account's key in place of the platform's.
    /// Always the account's: whatever a caller sent under this name is replaced, and an account with no key carries no field
    /// (the platform's key stands in). The store not answering is a refusal — a silent fallback would bill the platform
    /// for work the person asked to pay for themselves.
    /// </summary>
    public const string ModelProviderKeysField = "ModelProviderKeys";
    private static async Task<string?> StampModelProviderKeysAsync(JsonObject data, string tenantId, IDataReader reader)
    {
        var (ok, profile) = await reader.TryGetUserProfileAsync(tenantId);
        if (!ok) return "The account store could not be read; try again.";
        StampModelProviderKeys(data, profile);
        return null;
    }

    /// <summary>
    /// The keys AND the model the account runs the feature on (2026-10-06, Synion.Docs#1), from ONE read of the account: the
    /// effective model (<see cref="FeatureModels.Effective"/>: the account's choice on its own usable key, else the platform's
    /// first) is stamped as Model on every command of the feature whose component takes it, overwriting whatever a caller sent.
    /// </summary>
    public const string ModelField = "Model";
    private static async Task<string?> StampKeysAndModelAsync(JsonObject data, string tenantId, IDataReader reader, AppSettings? settings, string featureId)
    {
        var (ok, profile) = await reader.TryGetUserProfileAsync(tenantId);
        if (!ok) return "The account store could not be read; try again.";
        StampFeature(data, profile, FeatureCatalogue.Find(settings, featureId));
        return null;
    }

    /// <summary>
    /// One feature's stamp from an account already read: its effective model as Model, and the account's keys LESS the feature
    /// provider's own when the feature runs on the platform's key (2026-10-07, decision 7 of Synion.Docs#1). An own key the provider
    /// refused last time stays off the command, so the work runs on the platform's key with the feature's first model instead of
    /// failing on that key again; get-tenant-profile says so on the feature, and so does the director.
    /// </summary>
    private static void StampFeature(JsonObject data, Contracts.Model.Accounting.UserProfile? profile, FeatureEntry? feature)
    {
        string? model = null, leaveOff = null;
        if (feature is not null)
        {
            var (effective, key) = FeatureModels.Effective(feature, profile);
            model = effective;
            if (key == FeatureKeys.Platform) leaveOff = feature.Provider;
        }
        StampModelProviderKeys(data, profile, leaveOff);
        data.Remove(ModelField);
        if (model is not null) data[ModelField] = model;
    }

    /// <summary>The same stamp from an account already read (narrate-script reads it once for the voice profile and the keys alike); <paramref name="leaveOff"/> is a provider whose key stays off.</summary>
    private static void StampModelProviderKeys(JsonObject data, Contracts.Model.Accounting.UserProfile? profile, string? leaveOff = null)
    {
        data.Remove(ModelProviderKeysField);
        if (profile is null || profile.ModelProviderKeys.Count == 0) return;
        var keys = new JsonObject();
        foreach (var (provider, key) in profile.ModelProviderKeys)
            if (!string.IsNullOrWhiteSpace(key.Ciphertext) && !string.Equals(provider, leaveOff, StringComparison.Ordinal)) keys[provider] = key.Ciphertext;
        if (keys.Count > 0) data[ModelProviderKeysField] = keys;
    }

    /// <summary>
    /// The CALLER'S own fields, read BY THEIR KIND. Enrichment runs before the schema is checked — the schema cannot check
    /// a command until the edge has stamped what it fills in — so JsonNode.GetValue&lt;T&gt; on a value of another type throws
    /// here and reaches the agent as a 500 with nothing to act on, where every other refusal in this file spells out the fix.
    /// Text() and Whole() answer null for "absent, or not of that kind"; Sent() tells those two apart, and NotText()/NotWhole()
    /// turn the second into a refusal that NAMES the field, in the same voice as the checks around them.
    /// </summary>
    private static string? Text(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static int? Whole(JsonNode? node) => node is not JsonValue v ? null
        : v.TryGetValue<int>(out var i) ? i
        : v.TryGetValue<double>(out var d) && d == Math.Floor(d) && d is >= int.MinValue and <= int.MaxValue ? (int)d
        : null;

    /// <summary>
    /// revise-scene on the ACTION half of a module (2026-10-07, Synion.Docs#15): an Action is language-neutral and carries no words, no
    /// caption and no voice of its own - its Explanation does, as submit-script already says - so the schema promised a refusal that
    /// nothing made. The agent got a 201, the ScreenWriter changed nothing, and the next render waited for a revision that never came.
    /// A title is the Action's own and goes through. A script or a scene this cannot find is the ScreenWriter's to answer, as before.
    /// Refused here, before the command is forwarded, so no expectation is raised for it.
    /// </summary>
    private static async Task<string?> CheckReviseSceneAsync(CloudEventRequest ce, string tenantId, IDataReader reader)
    {
        var data = Payload(ce);
        if (data is null) return "The payload is not a JSON object.";
        var given = new List<string>();
        if (!string.IsNullOrWhiteSpace(Text(data["Narration"]))) given.Add("words");
        if (Sent(data, "Caption")) given.Add("caption");
        if (!string.IsNullOrWhiteSpace(Text(data["Voice"])) || !string.IsNullOrWhiteSpace(Text(data["Profile"]))) given.Add("voice");
        if (given.Count == 0) return null;
        var scriptId = Text(data["CorrelationId"])?.Trim().ToLowerInvariant();
        if (scriptId is null || Whole(data["SceneIndex"]) is not { } index) return null;   // the schema refuses the shape
        var (ok, script) = await reader.TryGetScriptAsync(tenantId, scriptId);
        if (!ok) return "The script store could not be read; try again.";
        var scene = script?.Scenes.FirstOrDefault(s => s.Index == index);
        if (scene is null || !string.Equals(scene.Role, RoleAction, StringComparison.OrdinalIgnoreCase)) return null;
        var explanation = script!.Scenes.Where(s => s.Index < index && s.Module == scene.Module && string.Equals(s.Role, RoleExplanation, StringComparison.OrdinalIgnoreCase)).MaxBy(s => s.Index);
        var there = explanation is null ? "its Explanation" : $"its Explanation (SceneIndex {explanation.Index})";
        return $"SceneIndex {index} is the Action of module '{scene.Module}': it is language-neutral and carries no {string.Join(", ", given)} of its own. Revise {there} instead: the module's words, caption and voice are there.";
    }

    private static bool Sent(JsonObject data, string field) => data[field] is { } v && v.GetValueKind() is not JsonValueKind.Null;

    private static string? NotText(JsonObject data, string[] fields, string whose = "") =>
        fields.FirstOrDefault(f => Sent(data, f) && Text(data[f]) is null) is { } wrong ? $"{whose}{wrong} must be text." : null;

    private static string? NotWhole(JsonObject data, string[] fields, string must, string whose = "") =>
        fields.FirstOrDefault(f => Sent(data, f) && Whole(data[f]) is null) is { } wrong ? $"{whose}{wrong} must be {must}." : null;

    private static string? Str(JsonObject data, string key) => Text(data[key])?.Trim();

    /// <summary>The payload as a JSON object, whatever the host deserialised it as (the expectations read it the same way).</summary>
    internal static JsonObject? Payload(CloudEventRequest ce) => ce.Data switch
    {
        JsonObject o => o,
        string s => JsonNode.Parse(s) as JsonObject,
        null => null,
        _ => JsonNode.Parse(JsonSerializer.Serialize(ce.Data)) as JsonObject
    };

    /// <summary>The intro card that opens the cut: a READY clip of the production's project (design-card, or an uploaded clip). Fail-closed with the fix; drop-intro renders without one.</summary>
    /// <summary>A placement in the words the agent used, for a refusal it can act on.</summary>
    private static string Where(PlacedCardDto card) => card.SceneIndex is { } i ? $"{card.At} {i}" : card.At;

    private static async Task<string?> EnrichIntroAsync(JsonObject composition, ProductionDto production, string tenantId, IDataReader reader)
    {
        var introId = production.IntroAssetId!.Trim().ToLowerInvariant();
        var (ok, asset) = await reader.TryGetAssetAsync(tenantId, introId);
        if (!ok) return "The asset store could not be read; try again.";
        if (asset is null) return $"The chosen intro '{introId}' does not exist for this tenant: choose-intro with a clip from list-assets kind=clip, or drop-intro.";
        if (!string.Equals(asset.Kind, "clip", StringComparison.OrdinalIgnoreCase) || !string.Equals(asset.ProjectId, production.ProjectId, StringComparison.OrdinalIgnoreCase)) return "The chosen intro is not a clip of this project: choose-intro with one of this project's clips (design-card, or request-upload kind clip), or drop-intro.";
        if (!string.Equals(asset.Status, "ready", StringComparison.OrdinalIgnoreCase)) return "The chosen intro is not ready yet (or failed): wait for get-asset to say ready, design another card and choose it, or drop-intro to render without one.";
        composition["IntroAssetId"] = introId;
        return null;
    }

    /// <summary>
    /// A chosen take as a cut lays it (render-production; cut-film since 2026-10-19, Synion.Docs#61): one narration per worded scene of
    /// <paramref name="scenes"/>, each READY with its measured length, by scene index; or the refusal that says what is missing.
    /// </summary>
    internal static async Task<(bool Read, Dictionary<int, AssetDto>? ByScene, string? Refusal)> ReadTakeAsync(string projectId, string narrationId, string scriptId, IReadOnlyList<Contracts.Model.Writing.SceneDto> scenes, string tenantId, IDataReader reader)
    {
        // PAGE to find the take. A project holds one narration asset per scene PER TAKE, so a chosen take is
        // routinely older than the newest page: reading one page and concluding "no scenes" would refuse to render
        // a video whose voice is sitting right there.
        var take = new List<AssetDto>();
        string? cursor = null;
        for (var page = 0; page < 40; page++)
        {
            var read = await reader.TryGetAssetsAsync(tenantId, projectId, null, "narration", null, 200, cursor, null, null);
            if (!read.Success) return (false, null, "The asset store could not be read; try again.");
            take.AddRange(read.Assets.Where(a => a.Narration is { } n && string.Equals(n.NarrationId, narrationId, StringComparison.OrdinalIgnoreCase)));
            cursor = read.NextCursor;
            // Every scene of the take accounted for, or nothing left to read.
            if (cursor is null || (take.Count > 0 && scenes.Where(HasWords).All(sc => take.Any(a => a.Narration!.SceneIndex == sc.Index)))) break;
        }
        if (!scenes.Any(HasWords)) return (true, null, "This script has no narration text in any scene: there is no voice to choose. Render without one (drop-narration), or revise-scene to give the scenes words and narrate-script again.");
        if (take.Count == 0) return (true, null, $"The chosen narration take '{narrationId}' has no scenes on this project yet: wait for list-assets kind=narration to show them, or narrate-script again and choose that take.");
        if (take.Any(a => !string.Equals(a.Narration!.ScriptId, scriptId, StringComparison.OrdinalIgnoreCase))) return (true, null, "The chosen narration take voices another script: choose-narration with a take of the chosen script (narrate-script it if none exists).");
        var byScene = new Dictionary<int, AssetDto>();
        foreach (var a in take) byScene[a.Narration!.SceneIndex] = a;
        // A scene WITHOUT words has no voice to wait for (2026-09-22): the Generator plans none for it.
        var notReady = scenes.Where(HasWords).Where(s => !byScene.TryGetValue(s.Index, out var a) || !string.Equals(a.Status, "ready", StringComparison.OrdinalIgnoreCase) || a.Narration!.DurationMs is not > 0)
            .Select(s => s.Index).ToList();
        if (notReady.Count > 0) return (true, null, $"The narration take is not complete: scene(s) {string.Join(", ", notReady)} have no READY narration yet. Wait for list-assets kind=narration to show them ready (a failed scene: narrate-script again and choose the new take), or drop-narration to render silent.");
        return (true, byScene, null);
    }

    /// <summary>
    /// The scenes the render is cut into: the chosen script's in/out points, and, when a take is chosen, each scene's
    /// narration asset and its measured length (what times the scene: the Renderer holds the last frame while the voice
    /// finishes). Fail-closed on every gap an agent can fix: the script must be ready and written for the chosen footage;
    /// the take must have a READY narration with a duration for EVERY scene.
    /// </summary>
    private static async Task<string?> EnrichScenesAsync(JsonObject composition, ProductionDto production, string tenantId, IDataReader reader)
    {
        var scriptId = production.ScriptId!.Trim().ToLowerInvariant();
        var (ok, script) = await reader.TryGetScriptAsync(tenantId, scriptId);
        if (!ok) return "The script store could not be read; try again.";
        if (script is null) return $"The chosen script '{scriptId}' does not exist for this tenant: choose-script with a script from list-scripts.";
        if (!string.Equals(script.ProjectId, production.ProjectId, StringComparison.OrdinalIgnoreCase)) return "The chosen script belongs to another project: choose-script with one of this project's scripts.";
        if (!string.Equals(script.Status, "ready", StringComparison.OrdinalIgnoreCase)) return "The chosen script is not ready yet (or failed): wait for get-script to say ready, or draft another and choose it.";
        // A script of pictures and clips is written for NO recording (2026-10-16, Sudio.Docs#120): every scene names its own source,
        // and the cut needs no footage at all. A script written for a recording still needs that recording as the footage.
        var recorded = !string.IsNullOrWhiteSpace(script.CaptureId);
        if (recorded && string.IsNullOrWhiteSpace(production.FootageAssetId)) return $"The chosen script is cut from the recording '{script.CaptureId}', and the production has no footage: choose-footage with that recording first.";
        if (recorded && !string.Equals(script.CaptureId, production.FootageAssetId, StringComparison.OrdinalIgnoreCase)) return "The chosen script was written for another capture than the chosen footage: choose-footage with that capture, or draft-script from this footage and choose the new script.";
        if (!recorded) composition.Remove("FootageAssetId");
        if (script.Scenes.Count == 0) return "The chosen script has no scenes to cut by.";
        var scenes = script.Scenes.OrderBy(s => s.Index).ToList();
        var narrationByScene = new Dictionary<int, AssetDto>();
        string? narrationId = null;
        if (!string.IsNullOrWhiteSpace(production.NarrationId))
        {
            narrationId = production.NarrationId.Trim().ToLowerInvariant();
            var (_, take, noTake) = await ReadTakeAsync(production.ProjectId, narrationId, scriptId, scenes, tenantId, reader);
            if (noTake is not null) return noTake;
            narrationByScene = take!;
        }
        // The overlays are read from what is ALREADY recorded — the scene's own narration, and the capture's own
        // record of where and when the emphasised step was clicked. The agent supplies nothing and designs nothing.
        Dictionary<int, AssetStepDto>? steps = null;
        if (production.Emphasis && recorded)
        {
            var (okCapture, capture) = await reader.TryGetAssetAsync(tenantId, production.FootageAssetId!);
            if (!okCapture) return "The asset store could not be read; try again.";
            // The footage's own steps, when it has any. A footage WITHOUT steps is no longer the end of it (2026-09-18): a scene
            // cut from another recording marks THAT recording's steps, so the refusal waits until every source has been read.
            if (capture?.Steps is { Count: > 0 }) steps = capture.Steps.GroupBy(t => t.Index).ToDictionary(g => g.Key, g => g.First());
            composition["SourceWidth"] = capture?.Width;
            composition["SourceHeight"] = capture?.Height;
        }

        // THE RECORDINGS THE SCENES NAME (2026-09-17). A scene may be cut from a capture of its own; each distinct one is
        // checked ONCE however many scenes name it, the way a card is, and against the same three things: this project's, a
        // capture, and ready. Its LENGTH is checked per scene, because that is what the Renderer would otherwise refuse late.
        var sceneSources = new HashSet<string>(scenes.Select(s => s.CaptureId).Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c!.Trim().ToLowerInvariant()), StringComparer.Ordinal);
        var sourceMs = new Dictionary<string, int>(StringComparer.Ordinal);
        var sourceFrame = new Dictionary<string, (int Width, int Height)>(StringComparer.Ordinal);
        // The steps of each recording a scene is cut from (2026-09-18): a mark is a step of the SCENE's recording, not of the footage.
        var sourceSteps = new Dictionary<string, Dictionary<int, AssetStepDto>>(StringComparer.Ordinal);
        // The pictures among them (2026-10-16): held, not cut, so a scene's length is never measured against one.
        var stills = new HashSet<string>(StringComparer.Ordinal);
        foreach (var source in sceneSources)
        {
            var (okSource, clip) = await reader.TryGetAssetAsync(tenantId, source);
            if (!okSource) return "The asset store could not be read; try again.";
            if (clip is null || !SceneSourceKinds.Contains(clip.Kind, StringComparer.OrdinalIgnoreCase) || !string.Equals(clip.ProjectId, production.ProjectId, StringComparison.OrdinalIgnoreCase))
                return $"A scene is cut from '{source}', which is not a {SceneSourceWords} of this project: submit-script naming an asset of the project the production belongs to.";
            if (!string.Equals(clip.Status, "ready", StringComparison.OrdinalIgnoreCase))
                return $"A scene is cut from '{source}', which is not ready yet (or failed): wait for get-asset to say ready before rendering.";
            // A film's clip is a file in its film's folder, read by the film and its index (2026-10-19, Synion.Docs#61): a film is cut with cut-film.
            if (string.Equals(clip.Kind, "clip", StringComparison.OrdinalIgnoreCase) && string.Equals(clip.Source, Films.ClipSource, StringComparison.OrdinalIgnoreCase))
                return $"FILM_CLIP: a scene is cut from '{source}', a clip of a film. A film is cut with cut-film on its production, which reads its clips from the film and its voice from the production's script of it; render-production cuts recordings, pictures and other clips.";
            // A whole extra second is forgiven, as it is for the script's own capture: durations are recorded in whole seconds.
            sourceMs[source] = clip.DurationSeconds is { } secs && secs > 0 ? (secs + 1) * 1000 : int.MaxValue;
            if (string.Equals(clip.Kind, "image", StringComparison.OrdinalIgnoreCase)) { stills.Add(source); sourceMs[source] = int.MaxValue; }
            sourceFrame[source] = (clip.Width ?? 0, clip.Height ?? 0);
            if (production.Emphasis && clip.Steps is { Count: > 0 }) sourceSteps[source] = clip.Steps.GroupBy(t => t.Index).ToDictionary(g => g.Key, g => g.First());
        }
        if (production.Emphasis && steps is null && sourceSteps.Count == 0)
            return "This production marks the recorded click (set-overlays Emphasis), but its footage carries no steps, and neither does any recording its scenes are cut from: record-walkthrough this platform and choose-footage that capture, bring the recording in again with the Steps your own recorder took (request-upload kind capture), or set-overlays with Emphasis false.";
        foreach (var s in scenes)
        {
            // A script written before the edge held scenes to the Renderer's minimum may still carry a shorter one.
            if (s.OutMs - s.InMs < MinSceneMs)
                return $"Scene {s.Index} is {s.OutMs - s.InMs} ms long: a scene plays for at least {MinSceneMs} ms. Revise the script (submit-script) with that scene merged into its neighbour.";
            if (s.CaptureId is not { Length: > 0 } named) continue;
            var key = named.Trim().ToLowerInvariant();
            if (sourceMs.TryGetValue(key, out var ms) && s.OutMs > ms)
                return $"Scene {s.Index} ends at {s.OutMs / 1000.0:0.##}s but the recording it is cut from is shorter than that. Revise the script (submit-script) or name another recording.";
        }

        composition["ScriptId"] = scriptId;
        composition["NarrationId"] = narrationId;
        // A video WITHOUT a voice draws its words whatever Captions says (2026-10-01, the owner's decision): they are all it says,
        // and the 29 September demo's video, with neither, explained nothing. With a voice, Captions alone decides.
        composition["BurnCaptions"] = production.Captions || narrationId is null;
        // How each scene looks (2026-10-16, Sudio.Docs#120): the transition it arrives on and how a picture moves, the scene's own
        // setting first, else the production's. The first scene arrives on nothing; "none" is a picture held still.
        var firstIndex = scenes[0].Index;
        composition["Scenes"] = new JsonArray(scenes.Select(s =>
        {
            var scene = new JsonObject { ["Index"] = s.Index, ["InMs"] = s.InMs, ["OutMs"] = s.OutMs };
            if (s.Index != firstIndex && (production.SceneTransitions.FirstOrDefault(t => t.Index == s.Index) is { } ownTransition
                    ? (ownTransition.Transition, ownTransition.DurationMs)
                    // A length set with no transition named is a crossfade of that length (set-transitions DurationMs alone).
                    : (production.Transition ?? (production.TransitionMs is > 0 ? "crossfade" : null), production.TransitionMs ?? 0)) is ({ Length: > 0 } transition, var transitionMs))
            {
                scene["Transition"] = transition;
                if (transitionMs > 0) scene["TransitionMs"] = transitionMs;
            }
            if (s.CaptureId is { Length: > 0 } shown && stills.Contains(shown.Trim().ToLowerInvariant())
                && (production.SceneMotions.FirstOrDefault(m => m.Index == s.Index)?.Motion ?? production.Motion) is { Length: > 0 } motion && motion != "none")
                scene["Motion"] = motion;
            if (s.CaptureId is { Length: > 0 } cutFrom)
            {
                var key = cutFrom.Trim().ToLowerInvariant();
                scene["SourceAssetId"] = key;
                // Its own frame travels with it: the mark of a scene cut from a phone recording is not mapped from the desktop one.
                if (sourceFrame.TryGetValue(key, out var frame) && frame is { Width: > 0, Height: > 0 })
                {
                    scene["SourceWidth"] = frame.Width;
                    scene["SourceHeight"] = frame.Height;
                }
            }
            if (narrationByScene.TryGetValue(s.Index, out var n))
            {
                scene["NarrationAssetId"] = n.Id;
                scene["NarrationDurationMs"] = n.Narration!.DurationMs;
            }
            // The caption is the scene's own Caption when it has one, and its NARRATION otherwise: the words the viewer hears
            // are the words they read, unless the writer said the voice must say something else (an address spelled out,
            // 2026-09-22). The words ride on EVERY scripted render — the subtitle track is written from them — and Captions
            // decides the burning only for a video WITH a voice: without one they are always burned (BurnCaptions, above).
            var drawn = string.IsNullOrWhiteSpace(s.Caption) ? s.Narration : s.Caption;
            if (!string.IsNullOrWhiteSpace(drawn)) scene["Caption"] = drawn;
            // Which half of a walkthrough module this scene is (2026-09-22): the Renderer derives the mechanics — the still, the
            // hold, the hard cut, the highlight that fades, the click heard — from this one word.
            if (s.Role is { Length: > 0 } role) scene["Role"] = role;
            // The mark goes where the capture says the click landed, at the moment it recorded. A scene the writer
            // left without an emphasisStep, or one whose step was not a click, simply has none.
            // The steps are those of the recording THE SCENE is cut from (2026-09-18) — the footage's for a scene of the
            // footage, the named recording's otherwise — and a scene may mark several, each at its own recorded moment.
            var marksFrom = s.CaptureId is { Length: > 0 } cut ? sourceSteps.GetValueOrDefault(cut.Trim().ToLowerInvariant()) : steps;
            var asked = s.EmphasisSteps is { Count: > 0 } many ? many : s.EmphasisStep is { } single ? [single] : [];
            // An EXPLANATION highlights the controls its ACTION operates, so its marks are read against the ACTION's window: its
            // own is a single still frame, in which nothing at all could happen (2026-09-22).
            var until = s.Role == RoleExplanation && script.Scenes.FirstOrDefault(a => a.Index == s.Index + 1) is { Role: RoleAction } act && act.Module == s.Module ? act.OutMs : s.OutMs;
            var marks = marksFrom is null ? [] : asked.Select(ix => marksFrom.GetValueOrDefault(ix))
                .Where(st => st is { Box: { Width: > 0, Height: > 0 }, AtMs: not null } && st.AtMs >= s.InMs && st.AtMs <= until)
                .OrderBy(st => st!.AtMs).Take(MaxEmphasisPerScene).ToList();
            // The step's kind rides with its mark (2026-10-15, Sudio.Docs#17): a typed step is heard as typing, a click as one tick.
            JsonObject Mark(AssetStepDto st) => new() { ["X"] = st.Box!.X, ["Y"] = st.Box.Y, ["Width"] = st.Box.Width, ["Height"] = st.Box.Height, ["AtMs"] = st.AtMs, ["Kind"] = st.Kind };
            if (marks.Count > 0) scene["Emphasis"] = Mark(marks[0]!);
            if (marks.Count > 1) scene["Emphases"] = new JsonArray(marks.Select(st => (JsonNode)Mark(st!)).ToArray());
            return (JsonNode)scene;
        }).ToArray());
        return null;
    }

    /// <summary>
    /// design-card: the project's brand kit stands in for what the agent omitted (Accent, LogoAssetId, and the product's name as
    /// Brand), so every production of the platform opens the same way; a logo, given or copied, must be a READY image asset of the
    /// project (the Designer reads its bytes from storage; it never fetches a URL). The project must exist and be active.
    /// </summary>
    private static async Task<string?> EnrichCardAsync(CloudEventRequest ce, string tenantId, IDataReader reader)
    {
        var data = Payload(ce);
        if (data is null) return "The payload is not a JSON object.";
        // Read below to be filled in from the card's recipe or the project's brand kit when they are blank, so a wrong
        // KIND is named here: taken for blank, it would be quietly replaced by a default the caller never asked for.
        if (NotText(data, ["Look", "Title", "Subtitle", "Kicker", "Brand", "Accent", "LogoAssetId"]) is { } notText) return notText;
        var projectId = Text(data["ProjectId"])?.Trim().ToLowerInvariant();
        if (projectId is null || !Guid.TryParse(projectId, out _)) return "ProjectId must be the project's uuid.";
        var (ok, project) = await reader.TryGetProjectAsync(tenantId, projectId);
        if (!ok) return "The project store could not be read; try again.";
        if (project is null) return $"No project '{projectId}' for this tenant.";
        if (!project.IsActive) return "The project is archived; no card can be designed for it.";

        // A look of the platform's own is named by ID where the studio's four are named by name. The Designer tells
        // them apart by shape alone and reads the composition from storage — so the edge is what checks the look
        // exists, is READY and belongs to THIS project, and says which door to take when it does not.
        var look = Text(data["Look"])?.Trim().ToLowerInvariant();
        if (!string.IsNullOrEmpty(look) && Guid.TryParse(look, out _))
        {
            var (okLook, own) = await reader.TryGetLookAsync(tenantId, look);
            if (!okLook) return "The look store could not be read; try again.";
            if (own is null) return $"No look '{look}' for this tenant: list-looks shows the studio's looks and this platform's own, and design-look writes a new one.";
            if (!string.Equals(own.ProjectId, projectId, StringComparison.OrdinalIgnoreCase))
                return $"Look '{look}' belongs to project '{own.ProjectId}', not '{projectId}': a look is the design system of one platform. design-look writes one for this project.";
            if (!string.Equals(own.Status, "ready", StringComparison.OrdinalIgnoreCase))
                return string.Equals(own.Status, "failed", StringComparison.OrdinalIgnoreCase)
                    ? $"Look '{look}' was never made: {own.LastError} Design the look again (design-look) under a new id, or choose one of the studio's looks (list-looks)."
                    : $"Look '{look}' is still being written: get-look until it is ready (a look takes under a minute), then design the card.";
            data["Look"] = look;
        }

        // A card id is minted once: re-sending design-card with the same one used to return 201 and change nothing at
        // all (the aggregate reads it as a redelivery), which is a success an agent cannot tell from a lie. Say so.
        var cardId = Text(data["CorrelationId"])?.Trim().ToLowerInvariant();
        if (!string.IsNullOrEmpty(cardId))
        {
            var (okExisting, existing) = await reader.TryGetAssetAsync(tenantId, $"asset://clip/{cardId}");
            if (!okExisting) return "The asset store could not be read; try again.";
            if (existing is not null)
                return $"Card '{cardId}' already exists (a card is rendered once, never edited): mint a NEW CorrelationId. To make a variation of this one, send BasedOn 'asset://clip/{cardId}' with just the fields you want to change.";
        }

        // BasedOn: this card, but different. The recipe of an existing card stands in for everything left unsaid —
        // the same mechanism as the brand kit below, so "the same words in another look" is one field instead of a re-send.
        var basedOn = Text(data["BasedOn"])?.Trim().ToLowerInvariant();
        if (!string.IsNullOrEmpty(basedOn))
        {
            var (okSource, source) = await reader.TryGetAssetAsync(tenantId, basedOn);
            if (!okSource) return "The asset store could not be read; try again.";
            if (source is null || !string.Equals(source.Kind, "clip", StringComparison.OrdinalIgnoreCase))
                return $"BasedOn '{basedOn}' is not a card of this tenant: list-assets kind=clip shows the project's cards (each carries the recipe it was made from).";
            if (!string.Equals(source.ProjectId, projectId, StringComparison.OrdinalIgnoreCase))
                return $"BasedOn '{basedOn}' belongs to project '{source.ProjectId}', not '{projectId}': a card is varied inside its own project.";
            if (source.Card is not { } recipe)
                return $"BasedOn '{basedOn}' was made before cards carried their recipe, so there is nothing to copy: send the fields you want.";
            if (string.IsNullOrWhiteSpace(Text(data["Look"]))) data["Look"] = recipe.Look;
            if (string.IsNullOrWhiteSpace(Text(data["Title"]))) data["Title"] = recipe.Title;
            if (string.IsNullOrWhiteSpace(Text(data["Subtitle"])) && !string.IsNullOrWhiteSpace(recipe.Subtitle)) data["Subtitle"] = recipe.Subtitle;
            if (string.IsNullOrWhiteSpace(Text(data["Kicker"])) && !string.IsNullOrWhiteSpace(recipe.Kicker)) data["Kicker"] = recipe.Kicker;
            if (string.IsNullOrWhiteSpace(Text(data["Brand"])) && !string.IsNullOrWhiteSpace(recipe.Brand)) data["Brand"] = recipe.Brand;
            if (string.IsNullOrWhiteSpace(Text(data["Accent"])) && !string.IsNullOrWhiteSpace(recipe.Accent)) data["Accent"] = recipe.Accent;
            if (string.IsNullOrWhiteSpace(Text(data["LogoAssetId"])) && !string.IsNullOrWhiteSpace(recipe.LogoAssetId)) data["LogoAssetId"] = recipe.LogoAssetId;
            // The adjustments copy the same way, FIELD BY FIELD rather than as a block: "that card with the logo
            // moved" must keep its text scale, and a field neither card set stays unset so the look still decides it.
            if (recipe.Options is { } from)
            {
                var to = data["Options"] as JsonObject ?? [];
                if (!Sent(to, "LogoPosition") && from.LogoPosition is { } p) to["LogoPosition"] = p;
                if (!Sent(to, "LogoScale") && from.LogoScale is { } ls) to["LogoScale"] = ls;
                if (!Sent(to, "TextAlign") && from.TextAlign is { } a) to["TextAlign"] = a;
                if (!Sent(to, "TextScale") && from.TextScale is { } ts) to["TextScale"] = ts;
                if (!Sent(to, "DurationSeconds") && from.DurationSeconds is { } d) to["DurationSeconds"] = d;
                if (to.Count > 0) data["Options"] = to;
            }
            data.Remove("BasedOn");   // the component is asked for a card, not for a lineage
        }

        if (string.IsNullOrWhiteSpace(Text(data["Accent"])) && !string.IsNullOrWhiteSpace(project.Accent)) data["Accent"] = project.Accent;
        if (string.IsNullOrWhiteSpace(Text(data["LogoAssetId"])) && !string.IsNullOrWhiteSpace(project.LogoAssetId)) data["LogoAssetId"] = project.LogoAssetId;
        if (string.IsNullOrWhiteSpace(Text(data["Brand"])) && !string.IsNullOrWhiteSpace(project.Name))
            data["Brand"] = project.Name.Length <= CardBrandMaxLength ? project.Name : project.Name[..CardBrandMaxLength].TrimEnd();
        ce.Data = data;

        var logoId = Text(data["LogoAssetId"])?.Trim().ToLowerInvariant();
        return string.IsNullOrEmpty(logoId) ? null : await CheckLogoAsync(logoId, projectId, tenantId, reader, "LogoAssetId");
    }

    /// <summary>
    /// design-look: the writer is given the platform's own colour when the agent omits it (the brand kit stands in,
    /// exactly as it does for a card), so a look comes out in the product's palette rather than a guess. The project
    /// must exist and be active; a look id is minted once; a look being RESHAPED must be a ready look of the same
    /// project — the Designer reads its composition from storage and shows it to the writer.
    /// </summary>
    private static async Task<string?> EnrichLookAsync(CloudEventRequest ce, string tenantId, IDataReader reader, AppSettings? settings)
    {
        var data = Payload(ce);
        if (data is null) return "The payload is not a JSON object.";
        var projectId = Text(data["ProjectId"])?.Trim().ToLowerInvariant();
        if (projectId is null || !Guid.TryParse(projectId, out _)) return "ProjectId must be the project's uuid.";
        var (ok, project) = await reader.TryGetProjectAsync(tenantId, projectId);
        if (!ok) return "The project store could not be read; try again.";
        if (project is null) return $"No project '{projectId}' for this tenant.";
        if (!project.IsActive) return "The project is archived; no look can be written for it.";

        var lookId = Text(data["CorrelationId"])?.Trim().ToLowerInvariant();
        if (!string.IsNullOrEmpty(lookId))
        {
            var (okExisting, existing) = await reader.TryGetLookAsync(tenantId, lookId);
            if (!okExisting) return "The look store could not be read; try again.";
            if (existing is not null)
                return $"Look '{lookId}' already exists (a look is written once, never edited): mint a NEW CorrelationId. To change this one, send BasedOn '{lookId}' with a brief saying what to change.";
        }

        var basedOn = Text(data["BasedOn"])?.Trim().ToLowerInvariant();
        if (!string.IsNullOrEmpty(basedOn))
        {
            var (okSource, source) = await reader.TryGetLookAsync(tenantId, basedOn);
            if (!okSource) return "The look store could not be read; try again.";
            if (source is null) return $"BasedOn '{basedOn}' is not a look of this tenant: list-looks projectId={projectId} shows this platform's own looks.";
            if (!string.Equals(source.ProjectId, projectId, StringComparison.OrdinalIgnoreCase))
                return $"BasedOn '{basedOn}' belongs to project '{source.ProjectId}', not '{projectId}': a look is reshaped inside its own project.";
            if (!string.Equals(source.Status, "ready", StringComparison.OrdinalIgnoreCase))
                return $"BasedOn '{basedOn}' is not ready, so there is nothing to reshape yet (get-look shows its state).";
            data["BasedOn"] = basedOn;
        }

        if (NotText(data, ["Accent"]) is { } notText) return notText;
        if (string.IsNullOrWhiteSpace(Text(data["Accent"])) && !string.IsNullOrWhiteSpace(project.Accent)) data["Accent"] = project.Accent;
        if (await StampKeysAndModelAsync(data, tenantId, reader, settings, FeatureModels.Design) is { } noKeys) return noKeys;
        ce.Data = data;
        return null;
    }

    /// <summary>set-brand: the logo must be a READY image asset of the project (an empty string clears it: nothing to check).</summary>
    /// <summary>
    /// archive-production names a production; the Composer closes it on its own stream. A video made before productions existed has
    /// no stream of its own (its composition is on the PROJECT's): the edge says so, and the project closes it. An unknown or already
    /// archived production is refused here with the fix, never queued.
    /// </summary>
    private static async Task<string?> EnrichArchiveAsync(CloudEventRequest ce, string tenantId, IDataReader reader)
    {
        var data = Payload(ce);
        if (data is null) return "The payload is not a JSON object.";
        var productionId = Text(data["CorrelationId"])?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(productionId)) return "CorrelationId (the production id) is required.";
        var (ok, production) = await reader.TryGetProductionAsync(tenantId, productionId);
        if (!ok) return "The production store could not be read; try again.";
        if (production is null) return $"No production '{productionId}' for this tenant: list-productions shows the ids.";
        if (string.Equals(production.Status, "archived", StringComparison.OrdinalIgnoreCase)) return $"Production '{productionId}' is already archived.";
        if (production.IsLegacy)
        {
            data["Legacy"] = new JsonObject { ["ProjectId"] = production.ProjectId };
            ce.Data = data;
        }
        return null;
    }

    /// <summary>Of <see cref="ProjectSchemas"/>, the ones that bring a file into the project: the Composer drops them on an archived project too.</summary>
    /// <summary>
    /// request-upload (2026-10-16, Sudio.Docs#118): the kind, the type and the size the Composer would silently drop, said here by
    /// name with the fix (UploadTypes). FileName, kept for every kind since then, is required only for a document.
    /// </summary>
    private static async Task<string?> CheckUploadAsync(CloudEventRequest ce, string tenantId, IDataReader reader, AppSettings? settings)
    {
        if (Payload(ce) is not { } data) return "The payload is not a JSON object.";
        var (ok, account) = await reader.TryGetUserProfileAsync(tenantId);
        if (!ok) return "The account could not be read; try again.";
        var bytes = data["Bytes"] is JsonValue b && b.TryGetValue<long>(out var n) ? n : 0;
        var kind = Text(data["Kind"])?.Trim().ToLowerInvariant();
        if (UploadTypes.Refusal(kind, Text(data["ContentType"]), bytes, Text(data["FileName"]), MaxFileBytes(settings, account)) is { } refused) return refused;
        return await NotDeclarableAsync(tenantId, Text(data["AssetId"])?.Trim().ToLowerInvariant(), kind!, "AssetId", reader);
    }

    /// <summary>
    /// An upload's AssetId (2026-10-16): of the declared kind, and either fresh or a pending upload (declared again for a fresh
    /// address). One that is ready, failed or not an upload would be dropped by the Composer and the asset left as it was.
    /// </summary>
    private static async Task<string?> NotDeclarableAsync(string tenantId, string? id, string kind, string label, IDataReader reader)
    {
        if (id is null || !id.StartsWith($"asset://{kind}/", StringComparison.Ordinal) || !Guid.TryParse(id[$"asset://{kind}/".Length..], out _))
            return $"{label} must be asset://{kind}/{{fresh uuid}}, with the same kind as Kind.";
        var (ok, existing) = await reader.TryGetAssetAsync(tenantId, id);
        if (!ok) return "The asset store could not be read; try again.";
        if (existing is not null && !(string.Equals(existing.Status, AssetStatus.Pending, StringComparison.OrdinalIgnoreCase) && string.Equals(existing.Source, "upload", StringComparison.OrdinalIgnoreCase)))
            return $"{label} {id} is already {existing.Status} in the library: mint a fresh uuid for a new file (only an upload still pending is declared again, for a fresh address).";
        return null;
    }

    /// <summary>The value of an uploads setting, or the studio's default when the features document in force has no uploads entry yet.</summary>
    private static int UploadsSetting(AppSettings? settings, Contracts.Model.Accounting.UserProfile? account, string name, int fallback) =>
        FeatureSettings.Find(settings, FeatureSettings.Uploads)?.SettingNamed(name) is null ? fallback : FeatureSettings.ValueOf(settings, account, FeatureSettings.Uploads, name);

    /// <summary>The largest one file may be for this account: its uploads maxFileMb, never above the platform's ceiling.</summary>
    private static long MaxFileBytes(AppSettings? settings, Contracts.Model.Accounting.UserProfile? account) =>
        Math.Min(UploadTypes.PlatformMaxBytes, UploadsSetting(settings, account, FeatureSettings.MaxFileMb, 500) * 1024L * 1024);

    /// <summary>
    /// request-uploads (2026-10-16, Sudio.Docs#118): no more files than the account's filesAtOnce; each one checked as request-upload
    /// checks one (kind, type, size, a document's name), its id of its own kind and distinct, its key free in the project and not
    /// taken twice in the batch. The first refusal names the file (Files[i] and its name) and the fix; nothing is declared until all
    /// pass. The descriptions are the person's words and pass as they are.
    /// </summary>
    private static async Task<string?> EnrichUploadsAsync(CloudEventRequest ce, string tenantId, IDataReader reader, AppSettings? settings)
    {
        if (Payload(ce) is not { } data) return "The payload is not a JSON object.";
        var projectId = Text(data["CorrelationId"])?.Trim();
        if (data["Files"] is not JsonArray files || files.Count == 0) return "Files must list at least one file: {AssetId, Kind, ContentType, Bytes, FileName}, with Name and Description when the person said what it is.";
        var (ok, account) = await reader.TryGetUserProfileAsync(tenantId);
        if (!ok) return "The account could not be read; try again.";
        var atOnce = UploadsSetting(settings, account, FeatureSettings.FilesAtOnce, 10);
        var most = FeatureSettings.Find(settings, FeatureSettings.Uploads)?.SettingNamed(FeatureSettings.FilesAtOnce)?.Maximum ?? 25;
        if (files.Count > atOnce)
            return $"TOO_MANY_FILES: {files.Count} files, and this account takes {atOnce} in one request-uploads (its uploads setting filesAtOnce). Send the rest in another request-uploads"
                + (atOnce < most ? $", or, when the person asks for more at once, set-feature-setting with Feature uploads, Name filesAtOnce and a Value up to {most}." : ": that is the most one request-uploads takes.");
        var maxBytes = MaxFileBytes(settings, account);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < files.Count; i++)
        {
            if (files[i] is not JsonObject file) return $"Files[{i}] must be an object: {{AssetId, Kind, ContentType, Bytes, FileName}}.";
            var name = Text(file["FileName"]);
            var label = $"Files[{i}]{(string.IsNullOrWhiteSpace(name) ? string.Empty : $" '{name}'")}";
            var kind = Text(file["Kind"])?.Trim().ToLowerInvariant();
            var bytes = file["Bytes"] is JsonValue b && b.TryGetValue<long>(out var n) ? n : 0;
            if (UploadTypes.Refusal(kind, Text(file["ContentType"]), bytes, name, maxBytes, label) is { } refused) return refused;
            var id = Text(file["AssetId"])?.Trim().ToLowerInvariant();
            if (await NotDeclarableAsync(tenantId, id, kind!, $"{label}: AssetId", reader) is { } notDeclarable) return notDeclarable;
            if (!ids.Add(id!)) return $"{label}: AssetId {id} is given twice; mint one id per file.";
            if (UploadTypes.IsBroken(Text(file["Description"])) || UploadTypes.IsBroken(Text(file["Name"])))
                return $"{label}: its Name or Description has a broken character (half of a pair); write it again.";
            file["AssetId"] = id!;
            file["Kind"] = kind;
            var key = Text(file["Key"])?.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(key)) continue;
            if (!keys.Add(key)) return $"{label}: the key '{key}' is given to two files; one asset per key in a project.";
            var page = await reader.TryGetAssetsAsync(tenantId, projectId, null, null, null, 2, null, key, null);
            if (!page.Success) return "The asset store could not be read; try again.";
            if (page.Assets.FirstOrDefault(a => a.PurgedAt is null && !string.Equals(a.Id, id, StringComparison.OrdinalIgnoreCase)) is { } holder)
                return $"{label}: the key '{key}' is held by {holder.Id}{(holder.Name is { Length: > 0 } held ? $" ('{held}')" : string.Empty)}: one asset per key in a project. Choose another key, or release it there first (describe-asset with Key '').";
            file["Key"] = key;
        }
        ce.Data = data;
        return null;
    }

    private static readonly IReadOnlySet<string> FileSchemas = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { UploadSchema, UploadsSchema, ImportSchema, "complete-upload" };

    /// <summary>
    /// One of <see cref="ProjectSchemas"/>: its CorrelationId must be a project of this account, read AS SENT: the Composer opens the
    /// project's stream and the projector keys its document by exactly that id, so the same id in another case is no project to
    /// either. A project this edge forwarded start-project for a moment ago is read a moment behind, so it is waited for, once, up
    /// to the settle budget, the way a render waits for what was forwarded before it; an id this edge never started is refused at
    /// once. A file brought into an archived project is refused as well: the Composer would drop it the same way. No CorrelationId:
    /// the schema says so.
    /// </summary>
    private static async Task<string?> CheckProjectAsync(string schemaName, CloudEventRequest ce, string tenantId, IDataReader reader, AppSettings? settings, CompositionExpectations? expectations)
    {
        var data = Payload(ce);
        if (data is null) return "The payload is not a JSON object.";
        var projectId = Text(data["CorrelationId"])?.Trim();
        if (string.IsNullOrEmpty(projectId)) return null;
        var (ok, project) = await SettledProjectAsync(tenantId, projectId, reader, settings, expectations);
        if (!ok) return "The project store could not be read; try again.";
        if (project is null)
            return $"CorrelationId '{projectId}' is no project of this account: it is the id of the project the command acts on (start-project's CorrelationId, in the same case), and list-projects shows the ids.";
        if (!project.IsActive && FileSchemas.Contains(schemaName))
            return $"Project '{projectId}' is archived: it takes no new files. Bring the file into an active project (list-projects shows them).";
        return null;
    }

    /// <summary>
    /// The project as the store holds it, read AS SENT; one this edge forwarded start-project for a moment ago is waited for, once, up
    /// to the settle budget (Sudio.Docs#113): the agent that just started a project names it in its next command.
    /// </summary>
    private static async Task<(bool Ok, ProjectDto? Project)> SettledProjectAsync(string tenantId, string projectId, IDataReader reader, AppSettings? settings, CompositionExpectations? expectations)
    {
        var (ok, project) = await reader.TryGetProjectAsync(tenantId, projectId);
        if (!ok) return (false, null);
        if (project is null && expectations?.ProjectExpected(tenantId, projectId) == true)
        {
            var rendering = settings?.Rendering ?? new RenderingSettings();
            var poll = Math.Max(1, rendering.SettlePollMs);
            var budget = Math.Max(0, rendering.SettleMs);
            for (var waited = 0; project is null && waited < budget; waited += poll)
            {
                await Task.Delay(Math.Min(poll, budget - waited));
                (ok, project) = await reader.TryGetProjectAsync(tenantId, projectId);
                if (!ok) return (false, null);
            }
        }
        expectations?.ProjectSettled(tenantId, projectId);
        return (true, project);
    }

    /// <summary>
    /// rename-project: the project must be this tenant's and open. A name the sanitiser would empty or refuse (only control
    /// characters, or past 120 characters once normalised) is refused HERE, because the aggregate would raise nothing and the
    /// caller would see a 202 and an unchanged name.
    /// </summary>
    private static async Task<string?> CheckRenameProjectAsync(CloudEventRequest ce, string tenantId, IDataReader reader)
    {
        var data = Payload(ce);
        if (data is null) return "The payload is not a JSON object.";
        var projectId = Text(data["CorrelationId"])?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(projectId)) return "CorrelationId (the project id) is required.";
        if (Unnamable(Text(data["Name"])) is { } why) return why;
        var (ok, project) = await reader.TryGetProjectAsync(tenantId, projectId);
        if (!ok) return "The project store could not be read; try again.";
        if (project is null) return $"No project '{projectId}' for this tenant: list-projects shows the ids.";
        if (!project.IsActive) return $"Project '{projectId}' is archived: it takes no more changes, the name included.";
        return null;
    }

    /// <summary>
    /// set-default-project (2026-10-15, Sudio.Docs#66): the project named must be this account's and active, read AS SENT (a project's id
    /// is case-exact). None clears the default and needs no read.
    /// </summary>
    private static async Task<string?> CheckDefaultProjectAsync(CloudEventRequest ce, string tenantId, IDataReader reader, AppSettings? settings, CompositionExpectations? expectations)
    {
        var data = Payload(ce);
        if (data is null) return "The payload is not a JSON object.";
        if (NotText(data, ["ProjectId"]) is { } notText) return notText;
        var projectId = Text(data["ProjectId"])?.Trim();
        if (string.IsNullOrEmpty(projectId)) return null;
        // The guided start's "New project, every time": start-project then this, a moment apart (the review of Sudio.Docs#66).
        var (ok, project) = await SettledProjectAsync(tenantId, projectId, reader, settings, expectations);
        if (!ok) return "The project store could not be read; try again.";
        if (project is null) return $"ProjectId '{projectId}' is no project of this account: list-projects shows the ids.";
        if (!project.IsActive) return $"Project '{projectId}' is archived: it cannot be the default. Choose an active project (list-projects), or send no ProjectId to clear the default.";
        return null;
    }

    /// <summary>rename-production: this tenant's, open, and a real production — the video a project carried before productions existed takes the PROJECT's name.</summary>
    private static async Task<string?> CheckRenameProductionAsync(CloudEventRequest ce, string tenantId, IDataReader reader)
    {
        var data = Payload(ce);
        if (data is null) return "The payload is not a JSON object.";
        var productionId = Text(data["CorrelationId"])?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(productionId)) return "CorrelationId (the production id) is required.";
        if (Unnamable(Text(data["Name"])) is { } why) return why;
        var (ok, production) = await reader.TryGetProductionAsync(tenantId, productionId);
        if (!ok) return "The production store could not be read; try again.";
        if (production is null) return $"No production '{productionId}' for this tenant: list-productions shows the ids.";
        if (string.Equals(production.Status, "archived", StringComparison.OrdinalIgnoreCase)) return $"Production '{productionId}' is archived: it takes no more changes, the name included.";
        if (production.IsLegacy) return $"Production '{productionId}' is the video this project carried before productions existed; it takes the project's name, so rename-project (CorrelationId = '{production.ProjectId}') renames it.";
        return null;
    }

    /// <summary>
    /// The one thing the schema cannot say: a name with nothing usable left in it. Length is the schema's job (1..120) and
    /// the Composer's sanitiser is the authority — this is not a second copy of it, only the case that would otherwise
    /// reach the aggregate, raise nothing, and leave the caller holding a 202 and an unchanged name.
    /// </summary>
    private static string? Unnamable(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "Name is required: the new name, in the person's words.";
        var usable = new string(name.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return usable.Length == 0 ? "Name is not usable: it is only control characters, so there would be nothing to call it." : null;
    }

    /// <summary>
    /// set-brand: a field the Composer would not keep is refused here by name, the whole command with it, as the schema says (2026-10-11:
    /// an http BaseUrl sent from the project page was answered 202, and the Composer, which drops an invalid kit whole, kept nothing).
    /// The rules are the Composer's own (Domain/Services/Brand.cs); the Accent's is the schema's pattern. Then the logo.
    /// </summary>
    private static async Task<string?> CheckBrandAsync(CloudEventRequest ce, string tenantId, IDataReader reader)
    {
        var data = Payload(ce);
        if (data is null) return "The payload is not a JSON object.";
        if (BrandFieldRefusal(data) is { } refused) return refused;
        // An archived project keeps its kit: the Composer would drop the change without a word, so it is said here (2026-10-11).
        var brandProject = Text(data["CorrelationId"])?.Trim().ToLowerInvariant();
        if (brandProject is { Length: > 0 })
        {
            var (okProject, project) = await reader.TryGetProjectAsync(tenantId, brandProject);
            if (!okProject) return "The project store could not be read; try again.";
            if (project is { IsActive: false }) return $"Project '{brandProject}' is archived: its brand kit stays as it was.";
        }
        // The logo by its MODULE KEY (2026-10-16, Sudio.Docs#26), as choose-footage and place-card take one: the project's image
        // holding the key becomes LogoAssetId and the key leaves the wire. The project is the command's own, so no variant applies.
        if (data["LogoKey"] is not null)
        {
            var logoKey = Text(data["LogoKey"])?.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(logoKey)) return "LogoKey must be a module key ([a-z0-9-], describe-asset), or leave it out and give LogoAssetId.";
            var (refusal, held) = await ResolveKeyAsync(tenantId, brandProject, logoKey, "image", reader);
            if (refusal is not null) return refusal;
            var named = Text(data["LogoAssetId"])?.Trim().ToLowerInvariant();
            if (named is { Length: > 0 } && !string.Equals(named, held, StringComparison.Ordinal)) return $"LogoAssetId '{named}' and LogoKey '{logoKey}' name different assets (the key is held by {held}): give one or the other.";
            data["LogoAssetId"] = held;
            data.Remove("LogoKey");
            ce.Data = data;
        }
        var logoId = Text(data["LogoAssetId"])?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(logoId)) return null;
        var projectId = Text(data["CorrelationId"])?.Trim().ToLowerInvariant();
        return await CheckLogoAsync(logoId, projectId, tenantId, reader, "LogoAssetId");
    }

    private static string? BrandFieldRefusal(JsonObject data)
    {
        // A field left out is kept and a blank one clears it: only a value given is checked, as the Composer cleans it.
        static bool Given(JsonObject d, string name, out string raw) => !string.IsNullOrWhiteSpace(raw = Text(d[name]) ?? string.Empty);
        const string Unchanged = "nothing in the brand kit was changed.";
        if (Given(data, "BaseUrl", out var url) && (BrandText(url, 2048) is not { } clean || !Uri.TryCreate(clean, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(uri.UserInfo)))
            return $"BaseUrl must be the site's https address, like https://acme.example: {Unchanged}";
        if (Given(data, "Accent", out var accent) && !BrandAccent().IsMatch(accent.Trim().ToLowerInvariant()))
            return $"Accent must be written #rrggbb, like #f1ad0e: {Unchanged}";
        if (Given(data, "Tagline", out var tagline) && BrandText(tagline, 120) is null) return $"Tagline must be readable text of at most 120 characters: {Unchanged}";
        if (Given(data, "Address", out var address) && BrandText(address, 200, multiline: true) is null) return $"Address must be readable text of at most 200 characters: {Unchanged}";
        if (Given(data, "Telephone", out var telephone) && (BrandText(telephone, 40) is not { } phone || !BrandTelephone().IsMatch(phone)))
            return $"Telephone must start with a digit, or + and a digit, then 4 to 39 more digits, spaces or ( ) - / . : {Unchanged}";
        if (Given(data, "Email", out var email) && (BrandText(email, 120) is not { } mail || !BrandEmail().IsMatch(mail)))
            return $"Email must be an address like hello@acme.example: {Unchanged}";
        return null;
    }

    /// <summary>A brand text as the Composer keeps it (its InputText.Sanitise): NFC, no byte order mark or control character (tab and newlines kept on a multiline field), trimmed; null when nothing readable is left, it is too long, or it holds a lone surrogate.</summary>
    private static string? BrandText(string raw, int maxLength, bool multiline = false)
    {
        var text = raw.Normalize(System.Text.NormalizationForm.FormC);
        var kept = new System.Text.StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 >= text.Length || !char.IsLowSurrogate(text[i + 1])) return null;
                kept.Append(c).Append(text[++i]);
                continue;
            }
            if (char.IsLowSurrogate(c)) return null;
            if (c == '\uFEFF') continue;
            if (char.IsControl(c))
            {
                if (multiline && c is '\t' or '\n' or '\r') kept.Append(c);
                continue;
            }
            kept.Append(c);
        }
        var result = kept.ToString().Trim();
        return result.Length == 0 || result.Length > maxLength ? null : result;
    }

    [System.Text.RegularExpressions.GeneratedRegex("^#[0-9a-f]{6}$")]
    private static partial System.Text.RegularExpressions.Regex BrandAccent();

    [System.Text.RegularExpressions.GeneratedRegex(@"^\+?[0-9][0-9 ().\-/]{4,39}$")]
    private static partial System.Text.RegularExpressions.Regex BrandTelephone();

    [System.Text.RegularExpressions.GeneratedRegex(@"^[^@\s]+@[^@\s]+\.[^@\s]+$")]
    private static partial System.Text.RegularExpressions.Regex BrandEmail();

    private static async Task<string?> CheckLogoAsync(string logoId, string? projectId, string tenantId, IDataReader reader, string field)
    {
        var (ok, asset) = await reader.TryGetAssetAsync(tenantId, logoId);
        if (!ok) return "The asset store could not be read; try again.";
        if (asset is null) return $"No image '{logoId}' for this tenant: import-asset (Kind image) the logo into the project first, or omit {field}.";
        if (!string.Equals(asset.Kind, "image", StringComparison.OrdinalIgnoreCase) || !string.Equals(asset.ProjectId, projectId, StringComparison.OrdinalIgnoreCase)) return $"{field} must be an image asset of this project (import-asset Kind image into the same project), or omit it.";
        if (!string.Equals(asset.Status, "ready", StringComparison.OrdinalIgnoreCase)) return $"The logo image is not ready yet (or failed): wait for get-asset to say ready, import it again, or omit {field}.";
        return null;
    }

    /// <summary>
    /// A composition command that names its module by KEY (2026-09-18): choose-footage's CaptureKey,
    /// place-card's Key, and since 2026-10-16 choose-intro's IntroKey and change-music's MusicKey. The production says which project; the key is resolved to the one asset of that project holding
    /// it, checked to be of the kind the command takes, stamped as the id the component knows, and the key leaves the wire.
    /// Without a key the command passes untouched, as it always did: the id is the component's and the render edge's to check.
    /// </summary>
    private static async Task<string?> EnrichKeyedAsync(CloudEventRequest ce, string tenantId, IDataReader reader, string idField, string keyField, string kind)
    {
        var data = Payload(ce);
        if (data is null) return "The payload is not a JSON object.";
        if (data[keyField] is null) return null;
        var key = Text(data[keyField])?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(key)) return $"{keyField} must be a module key ([a-z0-9-], describe-asset), or leave it out and give {idField}.";
        var productionId = Text(data["CorrelationId"])?.Trim().ToLowerInvariant();
        if (productionId is null || !Guid.TryParse(productionId, out _)) return "CorrelationId must be the production's uuid (start-production's CorrelationId).";
        var (okProduction, production) = await reader.TryGetProductionAsync(tenantId, productionId);
        if (!okProduction) return "The production store could not be read; try again.";
        if (production is null) return $"No production '{productionId}' for this tenant: start-production inside the project first (list-productions shows the project's videos).";
        // A VARIANT substitutes its own modules by the same key (2026-09-18, #10): for a production made for an audience or in a
        // language, the asset keyed '{key}-{audience}' or '{key}-{language}' is preferred when one exists, and '{key}' is what
        // every other production gets. Naming the key once, on the source, is then enough: the variant finds its own.
        var (refusal, id) = await ResolveModuleAsync(tenantId, production, key, kind, reader);
        if (refusal is not null) return refusal;
        var given = Text(data[idField])?.Trim().ToLowerInvariant();
        if (given is { Length: > 0 } && !string.Equals(given, id, StringComparison.Ordinal)) return $"{idField} '{given}' and {keyField} '{key}' name different assets (the key is held by {id}): give one or the other.";
        data[idField] = id;
        data.Remove(keyField);
        ce.Data = data;
        return null;
    }

    /// <summary>The one asset of the project holding the key, of the kind asked for: its id, or the refusal that names what was found instead.</summary>
    private static Task<(string? Refusal, string Id)> ResolveKeyAsync(string tenantId, string? projectId, string key, string kind, IDataReader reader) =>
        ResolveKeyAsync(tenantId, projectId, key, [kind], kind, reader);

    /// <param name="kinds">The kinds the command takes here; <paramref name="what"/> is how the refusal names them ("a capture", "a capture, a clip or a render").</param>
    private static async Task<(string? Refusal, string Id)> ResolveKeyAsync(string tenantId, string? projectId, string key, IReadOnlyList<string> kinds, string what, IDataReader reader)
    {
        var page = await reader.TryGetAssetsAsync(tenantId, projectId, null, null, null, 2, null, key, null);
        if (!page.Success) return ("The asset store could not be read; try again.", string.Empty);
        var holder = page.Assets.FirstOrDefault(a => a.PurgedAt is null);
        if (holder is null) return (await NoSuchKeyAsync(tenantId, projectId, key, kinds, what, reader), string.Empty);
        if (!kinds.Contains(holder.Kind, StringComparer.OrdinalIgnoreCase))
            return ($"The key '{key}' is held by {holder.Id}{(holder.Name is { Length: > 0 } n ? $" ('{n}')" : string.Empty)}, a {holder.Kind}, not a {what}: key the {what} you mean, or give its id.", string.Empty);
        return (null, holder.Id);
    }

    /// <summary>
    /// A key no asset of the project holds (2026-10-16, Sudio.Docs#119): the director guessed 'piano-leggero', then
    /// 'music-piano-leggero', then 'images-for-promo', each time told "describe-asset gives one". The refusal now says what the project
    /// has of that kind, by id, name and key, or that it has none and the file is the person's to give - or, for music, Sudio's library's (list-music, 2026-10-16).
    /// </summary>
    private static async Task<string> NoSuchKeyAsync(string tenantId, string? projectId, string key, IReadOnlyList<string> kinds, string what, IDataReader reader)
    {
        var held = new List<AssetDto>();
        foreach (var kind in kinds)
        {
            var page = await reader.TryGetAssetsAsync(tenantId, projectId, null, kind, null, 8, null, null, null);
            if (!page.Success) return "The asset store could not be read; try again.";
            held.AddRange(page.Assets.Where(a => a.PurgedAt is null && !string.Equals(a.Status, "failed", StringComparison.OrdinalIgnoreCase)));
        }
        if (held.Count == 0)
            return kinds.Contains("audio")
                ? $"No asset of this project holds the key '{key}', and the project has no {what} at all. Music comes from Sudio's library - the list-music QUERY (GET /queries/list-music), not a command: import-asset a track's url, Kind audio, then change-music - "
                  + $"or from a file the person gives (request-uploads with Kind audio); offer them those, and do not guess another key."
                : $"No asset of this project holds the key '{key}', and the project has no {what} at all. Sudio keeps no library of {what}: "
                  + $"the {what} is a file the person gives. Tell them so and ask for it (request-uploads with Kind {kinds[0]}); do not guess another key.";
        var listed = string.Join("; ", held.Take(8).Select(a => $"{a.Id}{(a.Name is { Length: > 0 } n ? $" '{n}'" : string.Empty)}{(a.ModuleKey is { Length: > 0 } k ? $" (key {k})" : string.Empty)}{(a.Description is { Length: > 0 } d ? $": {(d.Length > 60 ? d[..60] + "…" : d)}" : string.Empty)}"));
        return $"No asset of this project holds the key '{key}'. The project's {what} assets: {listed}. Use one of these by its id (or its key), or ask the person which they mean; do not guess another key.";
    }

    /// <summary>The module for THIS production: the key suffixed with its audience, then its language, then the key itself — the first one an asset of the project holds (unpurged). A slug of the audience/language is what a key can carry.</summary>
    private static async Task<(string? Refusal, string Id)> ResolveModuleAsync(string tenantId, ProductionDto production, string key, string kind, IDataReader reader)
    {
        var candidates = new[] { Slug(production.Audience), Slug(production.Language) }
            .Where(s => s is { Length: > 0 }).Select(s => $"{key}-{s}").Distinct().ToList();
        foreach (var candidate in candidates)
        {
            var page = await reader.TryGetAssetsAsync(tenantId, production.ProjectId, null, null, null, 2, null, candidate, null);
            if (!page.Success) return ("The asset store could not be read; try again.", string.Empty);
            if (page.Assets.Any(a => a.PurgedAt is null)) return await ResolveKeyAsync(tenantId, production.ProjectId, candidate, kind, reader);
        }
        return await ResolveKeyAsync(tenantId, production.ProjectId, key, kind, reader);
    }

    private static string? Slug(string? text) => string.IsNullOrWhiteSpace(text) ? null
        : System.Text.RegularExpressions.Regex.Replace(text.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-') is { Length: > 0 } s ? s : null;

    /// <summary>What a scene may be cut from besides the script's own capture (2026-09-18): any ready video of the project with a length.</summary>
    /// <summary>What a scene may show (2026-10-16, Sudio.Docs#120: a picture too, held for the scene's length rather than cut from a stretch).</summary>
    private static readonly string[] SceneSourceKinds = ["capture", "clip", "render", "image"];
    private const string SceneSourceWords = "capture, clip, render or picture";
    /// <summary>The longest a picture is held: two minutes on one still is a slide nobody is watching.</summary>
    private const int MaxHoldMs = 120_000;

    /// <summary>
    /// describe-asset (2026-09-18): the asset is this tenant's, this project's and not purged; a Key given must be free —
    /// held by no OTHER asset of the project, whichever kind (the aggregate sees only what it described; the read model sees
    /// every asset) — and a holder is named so the agent can release or re-key it. Nothing is copied: the Composer merges.
    /// </summary>
    private static async Task<string?> EnrichDescribeAsync(CloudEventRequest ce, string tenantId, IDataReader reader)
    {
        var data = Payload(ce);
        if (data is null) return "The payload is not a JSON object.";
        var projectId = Text(data["CorrelationId"])?.Trim().ToLowerInvariant();
        var assetId = Text(data["AssetId"])?.Trim().ToLowerInvariant();
        if (projectId is null || !Guid.TryParse(projectId, out _)) return "CorrelationId must be the project id (the library the asset is in).";
        if (assetId is null || !assetId.StartsWith("asset://", StringComparison.Ordinal)) return "AssetId must be asset://{kind}/{uuid}: an asset of this project (list-assets).";
        var (okAsset, asset) = await reader.TryGetAssetAsync(tenantId, assetId);
        if (!okAsset) return "The asset store could not be read; try again.";
        if (asset is null) return $"No asset '{assetId}' for this tenant: list-assets shows what this project holds (a 404 in the first second after it was made is the projection catching up).";
        if (!string.Equals(asset.ProjectId, projectId, StringComparison.OrdinalIgnoreCase)) return $"Asset '{assetId}' belongs to project '{asset.ProjectId}', not '{projectId}': CorrelationId must be its project.";
        if (asset.PurgedAt is not null) return $"Asset '{assetId}' has been removed from storage: there is nothing left to describe.";
        if (UploadTypes.IsBroken(Text(data["Description"])) || UploadTypes.IsBroken(Text(data["Name"])))
            return "Name or Description has a broken character (half of a pair): write it again; nothing was changed.";
        var key = Text(data["Key"])?.Trim().ToLowerInvariant();
        if (!string.IsNullOrEmpty(key))
        {
            var page = await reader.TryGetAssetsAsync(tenantId, projectId, null, null, null, 2, null, key, null);
            if (!page.Success) return "The asset store could not be read; try again.";
            var holder = page.Assets.FirstOrDefault(a => a.PurgedAt is null && !string.Equals(a.Id, assetId, StringComparison.OrdinalIgnoreCase));
            if (holder is not null) return $"The key '{key}' is held by {holder.Id}{(holder.Name is { Length: > 0 } n ? $" ('{n}')" : string.Empty)}: one asset per key in a project. Release it there first (describe-asset with Key ''), re-key that one, or choose another key.";
            data["Key"] = key;
        }
        data["CorrelationId"] = projectId; data["AssetId"] = assetId;
        ce.Data = data;
        return null;
    }

    /// <summary>
    /// attach-captions (2026-09-18): a subtitle track declared for a render the person BROUGHT IN. The render must be this
    /// tenant's, this project's, adopted (source upload — a cut Synion rendered has its words already, and only an adopted
    /// render's storage key is the Composer's to write beside), READY, not purged, and without a track yet (one per render:
    /// the aggregate is silent on a second, so the edge says so). The captions id must be fresh. The Composer mints the URL
    /// under the render's own .srt key and checks the bytes on complete-upload; nothing else is copied.
    /// </summary>
    private static async Task<string?> EnrichAttachAsync(CloudEventRequest ce, string tenantId, IDataReader reader)
    {
        var data = Payload(ce);
        if (data is null) return "The payload is not a JSON object.";
        var projectId = Text(data["CorrelationId"])?.Trim().ToLowerInvariant();
        var renderId = Text(data["ForAssetId"])?.Trim().ToLowerInvariant();
        var assetId = Text(data["AssetId"])?.Trim().ToLowerInvariant();
        var contentType = Text(data["ContentType"])?.Trim().ToLowerInvariant();
        if (projectId is null || !Guid.TryParse(projectId, out _)) return "CorrelationId must be the project id (the library the render and its track live in).";
        if (renderId is null || !renderId.StartsWith("asset://render/", StringComparison.Ordinal)) return "ForAssetId must be asset://render/{uuid}: the render these captions belong to.";
        if (assetId is null || !assetId.StartsWith("asset://captions/", StringComparison.Ordinal)) return "AssetId must be asset://captions/{fresh uuid}: the track's own record in the library.";
        if (!string.Equals(contentType, CaptionsContentType, StringComparison.Ordinal) && !string.Equals(contentType, WebVttContentType, StringComparison.Ordinal))
            return $"ContentType must be {CaptionsContentType} (a .srt) or {WebVttContentType} (a .vtt): exactly what the PUT will carry.";
        var (okRender, render) = await reader.TryGetAssetAsync(tenantId, renderId);
        if (!okRender) return "The asset store could not be read; try again.";
        if (render is null) return $"No render '{renderId}' for this tenant: list-assets kind=render shows the project's videos.";
        if (!string.Equals(render.ProjectId, projectId, StringComparison.OrdinalIgnoreCase)) return $"Render '{renderId}' belongs to project '{render.ProjectId}', not '{projectId}': CorrelationId must be its project.";
        if (!string.Equals(render.Kind, "render", StringComparison.OrdinalIgnoreCase)) return $"'{renderId}' is not a render: captions belong to a finished video (adopt-render).";
        if (!string.Equals(render.Source, "upload", StringComparison.OrdinalIgnoreCase)) return "That render was cut by Sudio and its subtitle track was written from the script (captionsUrl on get-asset): a track is attached only to a video brought in with adopt-render.";
        if (render.PurgedAt is not null) return $"Render '{renderId}' has been removed from storage: nothing to attach a track to.";
        if (!string.Equals(render.Status, "ready", StringComparison.OrdinalIgnoreCase)) return $"Render '{renderId}' is not ready yet (or failed): complete-upload its bytes first, then attach the track.";
        if (render.CaptionsBytes is > 0) return $"Render '{renderId}' already has a subtitle track (captionsUrl on get-asset): one per render. To change it, adopt the video again under a fresh render id and attach the new track to that.";
        var (okDerived, derived) = await reader.TryGetDerivedAsync(tenantId, renderId, 20);
        if (!okDerived) return "The asset store could not be read; try again.";
        var pending = derived.FirstOrDefault(d => string.Equals(d.Kind, "captions", StringComparison.OrdinalIgnoreCase) && d.PurgedAt is null && !string.Equals(d.Status, "failed", StringComparison.OrdinalIgnoreCase) && !string.Equals(d.Id, assetId, StringComparison.OrdinalIgnoreCase));
        if (pending is not null) return $"Render '{renderId}' already has a track declared ('{pending.Id}', {pending.Status}): PUT to that one's uploadUrl and complete-upload it, or remove-asset it first.";
        var (okAsset, existing) = await reader.TryGetAssetAsync(tenantId, assetId);
        if (!okAsset) return "The asset store could not be read; try again.";
        if (existing is not null && !string.Equals(existing.ProjectId, projectId, StringComparison.OrdinalIgnoreCase)) return $"AssetId '{assetId}' is already taken in another project: mint a fresh uuid.";
        if (existing is not null && string.Equals(existing.Status, "ready", StringComparison.OrdinalIgnoreCase)) return $"AssetId '{assetId}' is already a finished track of this project: mint a fresh uuid.";
        data["CorrelationId"] = projectId; data["ForAssetId"] = renderId; data["AssetId"] = assetId; data["ContentType"] = contentType;
        ce.Data = data;
        return null;
    }

    /// <summary>
    /// adopt-render (2026-09-16): a finished video declared as a PRODUCTION's render. The production must be this tenant's, this
    /// project's, open, and — as for any render — briefed. The asset id must be fresh, the type one the lane takes. The Composer
    /// mints the URL and checks the bytes on complete-upload; nothing else is copied.
    /// </summary>
    /// <summary>
    /// request-upload / import-asset with the caller's OWN recorder's steps (2026-09-18). The shape is the
    /// schema's; what a schema cannot say is said here in words — steps belong to a recording, and they come in the order of
    /// the video — because the aggregate raises nothing for a list it will not take, and the caller would see a 202 and no asset.
    /// </summary>
    private static string? CheckImportedSteps(CloudEventRequest ce)
    {
        var data = Payload(ce);
        if (data is null) return "The payload is not a JSON object.";
        if (data["Steps"] is not JsonArray steps || steps.Count == 0) return null;
        if (!string.Equals(Text(data["Kind"])?.Trim(), "capture", StringComparison.OrdinalIgnoreCase))
            return "Steps belong to a recording: they are taken on Kind capture only, so a recording you bring in works like one Sudio recorded. Leave Steps out for an image, audio, a clip or a file.";
        var last = 0;
        for (var i = 0; i < steps.Count; i++)
        {
            if (steps[i] is not JsonObject step) return $"Step {i + 1} is not an object.";
            if (NotWhole(step, ["AtMs"], "a whole number of milliseconds from the start of the video", $"Step {i + 1}'s ") is { } notTime) return notTime;
            if (Whole(step["AtMs"]) is not { } at) return $"Step {i + 1} has no AtMs: when it happened, in milliseconds from the start of the video — a step without its moment cannot be marked or cut to.";
            if (at < last) return $"Step {i + 1} happens at {at} ms, before step {i} at {last} ms: steps come in the order of the video.";
            last = at;
        }
        return null;
    }

    /// <summary>
    /// attach-asset (2026-09-18): a supporting asset in a NAMED ROLE the render understands — the watermark the
    /// first. A module KEY stands in for the id, resolved the way choose-footage's is (a variant prefers '{key}-{audience}', then
    /// '{key}-{language}'). The asset must be a READY image of the production's own project: the Composer reads no asset, so an
    /// image of another project, a clip, or a file that was removed would be recorded and then refuse every render.
    /// </summary>
    private static async Task<string?> EnrichAttachAssetAsync(CloudEventRequest ce, string tenantId, IDataReader reader)
    {
        if (await EnrichKeyedAsync(ce, tenantId, reader, "AssetId", "Key", "image") is { } keyRefusal) return keyRefusal;
        var data = Payload(ce);
        if (data is null) return "The payload is not a JSON object.";
        if (NotText(data, ["Role", "AssetId", "Corner"]) is { } notText) return notText;
        var role = Text(data["Role"])?.Trim().ToLowerInvariant();
        if (!string.Equals(role, WatermarkRole, StringComparison.Ordinal))
            return $"Role must be {WatermarkRole}: the one role the render has a behaviour for today (an image drawn over the footage in a corner). An asset that only BELONGS with a video is a tag — describe-asset Tags; the music bed, the intro and the cards have commands of their own (change-music, choose-intro, place-card).";
        var productionId = Text(data["CorrelationId"])?.Trim().ToLowerInvariant();
        if (productionId is null || !Guid.TryParse(productionId, out _)) return "CorrelationId must be the production's uuid (start-production's CorrelationId).";
        var (okProduction, production) = await reader.TryGetProductionAsync(tenantId, productionId);
        if (!okProduction) return "The production store could not be read; try again.";
        if (production is null) return $"No production '{productionId}' for this tenant: start-production inside the project first (list-productions shows the project's videos).";
        if (string.Equals(production.Status, "archived", StringComparison.OrdinalIgnoreCase)) return "This production is archived: it takes no more changes. start-production with BasedOn naming it makes another like it, watermark included.";
        var assetId = Text(data["AssetId"])?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(assetId)) return "AssetId (or Key, its module key) is required: the image the watermark draws.";
        var (ok, asset) = await reader.TryGetAssetAsync(tenantId, assetId);
        if (!ok) return "The asset store could not be read; try again.";
        if (WatermarkRefusal(asset, assetId, production.ProjectId) is { } refusal) return $"{refusal} Bring the image in with add-a-capture or import-an-asset (Kind image), then attach it.";
        data["Role"] = role;
        data["AssetId"] = assetId;
        ce.Data = data;
        return null;
    }

    /// <summary>Why an asset cannot be a production's watermark, or null when it can: a READY image of the production's own project whose file is still there.</summary>
    private static string? WatermarkRefusal(AssetDto? asset, string assetId, string? projectId)
    {
        if (asset is null) return $"No image '{assetId}' for this tenant.";
        if (!string.Equals(asset.Kind, "image", StringComparison.OrdinalIgnoreCase)) return $"A watermark is an IMAGE (png with transparency reads best): '{assetId}' is a {asset.Kind}.";
        if (!string.Equals(asset.ProjectId, projectId, StringComparison.OrdinalIgnoreCase)) return $"The image '{assetId}' belongs to another project: a production draws only on assets of its own project.";
        if (asset.PurgedAt is not null) return $"The image '{assetId}' has been removed (its file is gone).";
        if (!string.Equals(asset.Status, "ready", StringComparison.OrdinalIgnoreCase)) return $"The image '{assetId}' is not ready yet (or failed): wait for get-asset to say ready.";
        return null;
    }

    /// <summary>
    /// proof-marks (2026-09-18): the proof sheet of a recording's marks. The recording must be a READY capture of the project whose
    /// frame is known, with at least one step that recorded a box — those are the marks a render can draw, and the sheet shows
    /// each where and when the render would. `Capture` and `Accent` are ALWAYS overwritten: a caller never hands the Renderer a
    /// box of its own making.
    /// </summary>
    private static async Task<string?> EnrichProofAsync(CloudEventRequest ce, string tenantId, IDataReader reader)
    {
        var data = Payload(ce);
        if (data is null) return "The payload is not a JSON object.";
        if (NotText(data, ["ProjectId", "CaptureId", "CaptureKey"]) is { } notText) return notText;
        var projectId = Text(data["ProjectId"])?.Trim().ToLowerInvariant();
        if (projectId is null || !Guid.TryParse(projectId, out _)) return "ProjectId must be the project's uuid: the library the recording belongs to.";
        var captureId = Text(data["CaptureId"])?.Trim().ToLowerInvariant();
        if (data["CaptureKey"] is not null)
        {
            var key = Text(data["CaptureKey"])?.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(key)) return "CaptureKey must be a module key ([a-z0-9-], describe-asset), or leave it out and give CaptureId.";
            var (keyRefusal, resolved) = await ResolveKeyAsync(tenantId, projectId, key, "capture", reader);
            if (keyRefusal is not null) return keyRefusal;
            if (captureId is { Length: > 0 } && !string.Equals(captureId, resolved, StringComparison.Ordinal)) return $"CaptureId '{captureId}' and CaptureKey '{key}' name different assets (the key is held by {resolved}): give one or the other.";
            captureId = resolved;
            data.Remove("CaptureKey");
        }
        if (string.IsNullOrEmpty(captureId)) return "CaptureId (or CaptureKey) is required: the recording whose marks are proven.";
        var (ok, capture) = await reader.TryGetAssetAsync(tenantId, captureId);
        if (!ok) return "The asset store could not be read; try again.";
        if (capture is null) return $"No capture '{captureId}' for this tenant: list-assets kind=capture shows the project's recordings.";
        if (!string.Equals(capture.Kind, "capture", StringComparison.OrdinalIgnoreCase)) return $"A proof sheet is cut from a RECORDING: '{captureId}' is a {capture.Kind}.";
        if (!string.Equals(capture.ProjectId, projectId, StringComparison.OrdinalIgnoreCase)) return "The capture belongs to another project.";
        if (capture.PurgedAt is not null) return "The recording has been removed (its file is gone): there is nothing to cut the sheet from.";
        if (!string.Equals(capture.Status, "ready", StringComparison.OrdinalIgnoreCase)) return "The capture is not ready yet (or failed): the sheet is cut from finished footage.";
        if (capture.Width is not > 0 || capture.Height is not > 0) return "This recording's frame is not known (it was brought in before uploads were measured): a box cannot be mapped without it. Upload it again and ask then.";
        var marks = (capture.Steps ?? []).Where(s => s.Box is { Width: > 0, Height: > 0 } && s.AtMs is >= 0).OrderBy(s => s.AtMs).ToList();
        if (marks.Count == 0)
            return "No step of this recording kept a box, so there is no highlight to prove: a Sudio recording keeps one for every click and type step (record-walkthrough), and a recording you bring keeps the ones in its Steps (request-upload kind capture, each with a Box).";
        var (okProject, project) = await reader.TryGetProjectAsync(tenantId, projectId);
        if (!okProject) return "The project store could not be read; try again.";
        data["CaptureId"] = captureId;
        data["ProjectId"] = projectId;
        data["Capture"] = new JsonObject
        {
            ["Width"] = capture.Width, ["Height"] = capture.Height,
            ["Marks"] = new JsonArray(marks.Select(s => (JsonNode)new JsonObject { ["Index"] = s.Index, ["Kind"] = s.Kind, ["AtMs"] = s.AtMs, ["X"] = s.Box!.X, ["Y"] = s.Box.Y, ["Width"] = s.Box.Width, ["Height"] = s.Box.Height }).ToArray())
        };
        data["Accent"] = string.IsNullOrWhiteSpace(project?.Accent) ? null : project.Accent;
        ce.Data = data;
        return null;
    }

    /// <summary>
    /// choose-poster (2026-10-16, Sudio.Docs#9): the render is this tenant's, ready and not removed, and the moment is inside it —
    /// from 0 to half a second before its end, since its length is rounded to the second and a still past the real end cannot be
    /// cut. The Renderer reads nothing, so the edge fills in what make-poster carries: the project, the production, the video, its length.
    /// </summary>
    private static async Task<string?> EnrichChoosePosterAsync(CloudEventRequest ce, string tenantId, IDataReader reader)
    {
        var data = Payload(ce);
        if (data is null) return "The payload is not a JSON object.";
        var id = Text(data["CorrelationId"])?.Trim().ToLowerInvariant();
        if (id is null || !Guid.TryParse(id, out _)) return "CorrelationId must be the render's uuid: the part after asset://render/ (get-production's render action names the newest ready one; list-assets kind=render status=ready productionId=… lists them all).";
        var renderId = $"asset://render/{id}";
        var (ok, render) = await reader.TryGetAssetAsync(tenantId, renderId);
        if (!ok) return "The asset store could not be read; try again.";
        if (render is null || !string.Equals(render.Kind, "render", StringComparison.OrdinalIgnoreCase)) return $"No render '{renderId}' for this tenant: list-assets kind=render shows the project's videos.";
        if (render.PurgedAt is not null) return $"Render '{renderId}' has been removed from storage: there is no video to cut a poster from. Choose the poster of a render that is still there (list-assets kind=render status=ready), or render the production again.";
        if (!string.Equals(render.Status, "ready", StringComparison.OrdinalIgnoreCase)) return $"Render '{renderId}' is {render.Status}: its poster is cut from the finished video. Read get-asset until it is ready (a failed one is rendered again), then choose.";
        if (data["AtSeconds"] is not JsonValue v || !v.TryGetValue<double>(out var at) || !double.IsFinite(at)) return "AtSeconds must be a number: the moment the poster shows, in seconds from the start of the video.";
        if (render.DurationSeconds is not > 0) return $"Render '{renderId}' has no known length, so a moment inside it cannot be checked: it was never measured. Render the production again (or, for a video brought in, adopt-render the file again) and choose the new one's poster.";
        var last = render.DurationSeconds.Value - 0.5;
        if (at < 0 || at > last) return $"AtSeconds {at.ToString(System.Globalization.CultureInfo.InvariantCulture)} is not inside the video: choose a moment from 0 to {last.ToString(System.Globalization.CultureInfo.InvariantCulture)} (the render is {render.DurationSeconds} s long; its last half second is kept clear).";
        data["CorrelationId"] = id;
        data["ProjectId"] = render.ProjectId;
        data["ProductionId"] = render.ProductionId;
        data["RenderAssetId"] = renderId;
        data["StorageKey"] = render.StorageKey;
        data["DurationSeconds"] = render.DurationSeconds;
        ce.Data = data;
        return null;
    }

    private static async Task<string?> EnrichAdoptAsync(CloudEventRequest ce, string tenantId, IDataReader reader)
    {
        var data = Payload(ce);
        if (data is null) return "The payload is not a JSON object.";
        var projectId = Text(data["CorrelationId"])?.Trim().ToLowerInvariant();
        var productionId = Text(data["ProductionId"])?.Trim().ToLowerInvariant();
        var assetId = Text(data["AssetId"])?.Trim().ToLowerInvariant();
        var contentType = Text(data["ContentType"])?.Trim().ToLowerInvariant();
        if (projectId is null || !Guid.TryParse(projectId, out _)) return "CorrelationId must be the project id (the library the video joins).";
        if (productionId is null || !Guid.TryParse(productionId, out _)) return "ProductionId must be the production's uuid (start-production's CorrelationId): the video this file IS.";
        if (assetId is null || !assetId.StartsWith("asset://render/", StringComparison.Ordinal)) return "AssetId must be asset://render/{fresh uuid}: this file becomes the production's render. To bring a recording in as FOOTAGE to cut, use request-upload kind capture instead.";
        if (contentType is null || !RenderContentTypes.Contains(contentType)) return $"ContentType must be one of {string.Join(", ", RenderContentTypes)}: exactly what the PUT will carry.";
        var (okProduction, production) = await reader.TryGetProductionAsync(tenantId, productionId);
        if (!okProduction) return "The production store could not be read; try again.";
        if (production is null) return $"No production '{productionId}' for this tenant: start-production inside the project first (list-productions shows the project's videos).";
        if (!string.Equals(production.ProjectId, projectId, StringComparison.OrdinalIgnoreCase)) return $"Production '{productionId}' belongs to project '{production.ProjectId}', not '{projectId}': CorrelationId must be its project.";
        if (string.Equals(production.Status, "archived", StringComparison.OrdinalIgnoreCase)) return $"Production '{productionId}' is archived: it takes no more renders. Start a new production (start-production) for this video.";
        if (production.Brief is null)
            return "This production has no brief yet: record-brief (CorrelationId = the production id) with the person's Request in their words, your Summary (what the video is, who made it and how, the choices) and the Decisions so far. Nothing renders — made or brought in — without a brief: it is what the person and anyone they share the project with read on the production page.";
        var (okAsset, existing) = await reader.TryGetAssetAsync(tenantId, assetId);
        if (!okAsset) return "The asset store could not be read; try again.";
        if (existing is not null && !string.Equals(existing.ProjectId, projectId, StringComparison.OrdinalIgnoreCase)) return $"AssetId '{assetId}' is already taken in another project: mint a fresh uuid.";
        // The same id again is the Composer's redelivery case (the first URL stands); an id of a finished render is refused so a video is never overwritten.
        if (existing is not null && string.Equals(existing.Status, "ready", StringComparison.OrdinalIgnoreCase)) return $"AssetId '{assetId}' is already a finished render of this project: mint a fresh uuid for a new video.";
        data["CorrelationId"] = projectId; data["ProductionId"] = productionId; data["AssetId"] = assetId; data["ContentType"] = contentType;
        ce.Data = data;
        return null;
    }

    /// <summary>
    /// record-walkthrough (2026-09-16): a step that UPLOADS a file names a library file; the recording's browser has no disk,
    /// so the studio hands the bytes over itself. Every upload step's file must be a READY asset of kind file in this project;
    /// `Files` is always overwritten here, so a caller can never put a storage key of its own on the wire.
    /// rehearse-walkthrough (2026-10-04) comes through here too, unchanged: a rehearsal walks the recording's own steps, so what
    /// would be refused or filled in for the recording is refused or filled in for its rehearsal. Nothing here is the video's. A rehearsal
    /// for a production's board (Sudio.Docs#51) is held to what its board will need (<see cref="CheckRehearsalBoardAsync"/>).
    /// </summary>
    private static async Task<string?> EnrichWalkthroughAsync(CloudEventRequest ce, string tenantId, IDataReader reader, bool rehearsal = false, AppSettings? settings = null,
        CompositionExpectations? expectations = null)
    {
        var data = Payload(ce);
        if (data is null) return "The payload is not a JSON object.";
        if (data["Steps"] is not JsonArray steps) return "Steps must be an array of the walkthrough's steps.";
        var projectId = Text(data["ProjectId"])?.Trim().ToLowerInvariant();
        if (projectId is null) return "ProjectId is required.";
        // The production the recording is for (Sudio.Docs#140): one of THIS project's, still open, written back as the Composer keys
        // it, since its process manager goes on from the recording with commands on that production.
        if (NotText(data, ["ProductionId"]) is { } notTextProduction) return notTextProduction;
        ProductionDto? forProduction = null;
        if (Str(data, "ProductionId") is { Length: > 0 } asked)
        {
            if (!Guid.TryParse(asked, out _)) return "ProductionId must be the production's uuid (start-production's CorrelationId; list-productions shows them), or left out to record for the project's library.";
            // As sent, never re-cased: a production is keyed as it was started.
            var (okProduction, production) = await reader.TryGetProductionAsync(tenantId, asked);
            if (!okProduction) return "The production store could not be read; try again.";
            if (production is null) return $"No production '{asked}' for this tenant: list-productions shows the ids, or leave ProductionId out to record for the project's library.";
            if (!string.Equals(production.ProjectId, projectId, StringComparison.OrdinalIgnoreCase))
                return $"Production '{asked}' is a video of project '{production.ProjectId}', not of '{projectId}': record on its own project, or leave ProductionId out.";
            if (string.Equals(production.Status, "archived", StringComparison.OrdinalIgnoreCase)) return $"Production '{asked}' is archived: start a new production for a new video, or leave ProductionId out.";
            if (production.IsLegacy) return $"Production '{asked}' is the project's video from before productions: leave ProductionId out and choose-footage the recording yourself once it is ready.";
            data["ProductionId"] = production.Id;
            forProduction = production;
        }
        if (rehearsal && await CheckRehearsalBoardAsync(data, steps, forProduction, tenantId, reader, settings, expectations) is { } noBoard) return noBoard;
        var files = new JsonArray();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < steps.Count; i++)
        {
            if (steps[i] is not JsonObject step) continue;
            if (NotText(step, ["Kind", "FileAssetId", "Label", "Near"], $"Step {i + 1}'s ") is { } notText) return notText;
            var kind = Text(step["Kind"])?.Trim().ToLowerInvariant();
            var fileId = Text(step["FileAssetId"])?.Trim().ToLowerInvariant();
            // A type step must be able to FIND its field. Neither given, the aggregate drops the whole script and the caller
            // sees a 202 and no recording, so it is refused here with the fix instead.
            if (string.Equals(kind, "type", StringComparison.Ordinal)
                && string.IsNullOrWhiteSpace(Text(step["Label"]))
                && string.IsNullOrWhiteSpace(Text(step["Near"])))
                return $"Step {i + 1} types text but says nothing about WHERE: give Label (the field's label, placeholder or accessible name) or, when the site names the box in none of those ways, Near (the visible text it sits beside).";
            // The same for every other step the aggregate cannot walk (2026-10-05: a wait given Seconds and no Text was accepted
            // and dropped, and the director polled for a rehearsal that never came). Each is refused by its number, with the fix.
            var blankText = string.IsNullOrWhiteSpace(Text(step["Text"]));
            if (kind == "navigate" && string.IsNullOrWhiteSpace(Text(step["Url"])))
                return $"Step {i + 1} is a navigate with no Url: give the public https address to open.";
            if (kind == "click" && blankText)
                return $"Step {i + 1} is a click with no Text: give the visible text of what is clicked, copied from the page (a rehearsal's clickable lists what a page offers).";
            if (kind == "wait" && blankText)
                return $"Step {i + 1} is a wait with no Text: a wait waits for a text to appear on the page. To hold still for some seconds instead, use Kind pause with Seconds.";
            if (kind == "type" && blankText)
                return $"Step {i + 1} types nothing: give Text, what is typed into the field.";
            if (kind is not null and not "type" && !string.IsNullOrEmpty(Text(step["Near"])))
                return $"Step {i + 1} is a '{kind}' step but gives Near: only a type step finds its field beside a text.";
            if (kind is not null and not "upload" && !string.IsNullOrEmpty(Text(step["Confirm"])))
                return $"Step {i + 1} is a '{kind}' step but gives Confirm: only an upload step has a dialog to confirm.";
            if (kind == "scroll" && step["Pixels"] is JsonValue px && px.TryGetValue<double>(out var pixels) && pixels == 0)
                return $"Step {i + 1} scrolls by 0 pixels: give Pixels other than 0 (positive is down), or leave it out for the default.";
            if (!string.Equals(kind, "upload", StringComparison.Ordinal))
            {
                if (!string.IsNullOrEmpty(fileId)) return $"Step {i + 1} is a '{kind}' step but names a FileAssetId: only an upload step hands a file to the site.";
                continue;
            }
            if (string.IsNullOrEmpty(fileId))
                return $"Step {i + 1} is an upload step with no FileAssetId: name the library file to hand over. Put the sample in this project first with request-upload (Kind file), PUT it, complete-upload, then record.";
            step["FileAssetId"] = fileId;
            if (!seen.Add(fileId)) continue;
            var (ok, asset) = await reader.TryGetAssetAsync(tenantId, fileId);
            if (!ok) return "The asset store could not be read; try again.";
            if (asset is null) return $"Step {i + 1} names file '{fileId}', which this tenant has no asset for: request-upload with Kind file, PUT the bytes, complete-upload, then record.";
            if (!string.Equals(asset.Kind, "file", StringComparison.OrdinalIgnoreCase))
                return $"Step {i + 1} names '{fileId}', which is a {asset.Kind}: only an asset uploaded with Kind file can be handed to a site's file chooser.";
            if (!string.Equals(asset.ProjectId, projectId, StringComparison.OrdinalIgnoreCase))
                return $"Step {i + 1}'s file belongs to project '{asset.ProjectId}', not '{projectId}': upload it to the project you are recording for.";
            if (asset.PurgedAt is not null) return $"Step {i + 1}'s file has been removed (its bytes are gone): upload it again (request-upload Kind file).";
            if (!string.Equals(asset.Status, "ready", StringComparison.OrdinalIgnoreCase))
                return $"Step {i + 1}'s file is not ready yet (status {asset.Status}): complete-upload and wait for get-asset to say ready before recording.";
            if (string.IsNullOrWhiteSpace(asset.StorageKey)) return $"Step {i + 1}'s file has no bytes in the library yet.";
            files.Add(new JsonObject
            {
                ["AssetId"] = fileId,
                ["StorageKey"] = asset.StorageKey,
                ["ContentType"] = asset.ContentType,
                ["FileName"] = AssetFileName.Declared(asset.FileName, asset.Kind, asset.Id, asset.ContentType)
            });
        }
        data["Files"] = files;   // always ours: a caller never puts a storage key on the wire
        ce.Data = data;
        return null;
    }

    /// <summary>
    /// submit-script's FilmId (2026-10-19, Synion.Docs#61 slice 2): the film's script written from the film, one scene per clip its
    /// production's cut keeps (choose-clips; every shot clip otherwise), in panel order, each the whole clip, titled by its panel and
    /// saying its panel's words unchanged. The film must be its production's newest, the one cut-film cuts. FilmId leaves the wire.
    /// </summary>
    private static async Task<string?> FilmScenesOf(JsonObject data, string? captureId, string projectId, string tenantId, IDataReader reader)
    {
        if (captureId is not null) return "FilmId writes the script of a film's clips, which is cut from no recording: leave CaptureId out.";
        if (data["Scenes"] is not null) return "FilmId writes the scenes from the film itself (one per clip its production's cut keeps, each saying its panel's words): leave Scenes out, and revise-scene afterwards to change what a scene says.";
        var filmId = Text(data["FilmId"])?.Trim().ToLowerInvariant();
        if (filmId is null || !Guid.TryParse(filmId, out _)) return "FilmId must be the film's uuid: get-production film.id.";
        var (okFilm, film) = await reader.TryGetAssetAsync(tenantId, Films.AssetIdOf(filmId));
        if (!okFilm) return "The asset store could not be read; try again.";
        if (film is not { Film: not null } || !Films.Is(film) || film.PurgedAt is not null) return $"No film '{filmId}' for this tenant: get-production film names a production's newest film.";
        if (!string.Equals(film.ProjectId, projectId, StringComparison.OrdinalIgnoreCase)) return $"Film '{filmId}' belongs to another project: ProjectId is the film's project.";
        if (film.ProductionId is not { Length: > 0 } productionId) return $"Film '{filmId}' belongs to no production.";
        var (okProduction, production) = await reader.TryGetProductionAsync(tenantId, productionId);
        if (!okProduction) return "The production store could not be read; try again.";
        if (production is null) return $"Film '{filmId}' belongs to no production.";
        var films = await reader.TryGetAssetsAsync(tenantId, production.ProjectId, production.Id, Films.Kind, null, 1, null, null, null);
        if (!films.Success) return "The asset store could not be read; try again.";
        if (films.Assets.FirstOrDefault(f => f.PurgedAt is null) is not { } newest || !string.Equals(newest.CorrelationId, film.CorrelationId, StringComparison.OrdinalIgnoreCase))
            return $"Film '{filmId}' is not its production's newest film: cut-film cuts the newest, so write the script of that one (get-production film.id).";
        if (string.Equals(film.Status, "pending", StringComparison.OrdinalIgnoreCase)) return $"FILM_SHOOTING: film '{filmId}' is being shot now: wait for it to finish (get-asset), then write its script.";
        var kept = Films.KeptIn(film, production);
        if (kept.Count == 0) return $"NO_CLIPS: film '{filmId}' has no shot clip its production's cut keeps, so there is nothing to voice: shoot the missing clips (shoot-film with BasedOnFilmId), or choose-clips.";
        if (kept.All(c => string.IsNullOrWhiteSpace(c.Words)))
            return $"NO_WORDS: no clip film '{filmId}' keeps has words to say (its panels had none), so FilmId has nothing to voice. Write the script with Scenes yourself: each scene's SourceAssetId a kept clip (get-asset on the film: clips[].assetId), InMs 0, OutMs its durationMs, and the Narration the person wants said over it.";
        data["Scenes"] = new JsonArray(kept.Select(c => (JsonNode)new JsonObject
        {
            ["Title"] = $"Panel {c.Index + 1}",
            ["SourceAssetId"] = c.AssetId!.Trim().ToLowerInvariant(),
            ["InMs"] = 0,
            ["OutMs"] = (int)Math.Min(int.MaxValue, c.DurationMs!.Value),
            ["Narration"] = c.Words?.Trim() ?? string.Empty
        }).ToArray());
        data.Remove("FilmId");
        return null;
    }

    /// <summary>
    /// submit-script (2026-09-16): the director's own finished script. The capture must be a ready capture of the project (steps
    /// are NOT required: a brought-in recording has none); the scenes are checked here with the reason spelled out, the same
    /// rules the ScreenWriter applies silently; the capture's length and steps are stamped as for draft-script, no keys.
    /// A scene may be cut from a RECORDING OF ITS OWN (2026-09-18), as the drafted script has been able to since 2026-09-17:
    /// each distinct one is checked once, the way render-production checks them, and the order and the length are per recording.
    /// </summary>
    private static async Task<string?> EnrichSubmitAsync(CloudEventRequest ce, string tenantId, IDataReader reader)
    {
        var data = Payload(ce);
        if (data is null) return "The payload is not a JSON object.";
        var projectId = Text(data["ProjectId"])?.Trim().ToLowerInvariant();
        if (projectId is null || !Guid.TryParse(projectId, out _)) return "ProjectId must be the project's uuid.";
        // The script's capture may be named by its module KEY (2026-09-18, #6b): resolved here to the holder, the key leaves the wire.
        if (data["CaptureKey"] is not null)
        {
            var captureKey = Text(data["CaptureKey"])?.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(captureKey)) return "CaptureKey must be a module key ([a-z0-9-], describe-asset), or leave it out and give CaptureId.";
            var (refusal, resolved) = await ResolveKeyAsync(tenantId, projectId, captureKey, "capture", reader);
            if (refusal is not null) return refusal;
            var given = Text(data["CaptureId"])?.Trim().ToLowerInvariant();
            if (given is { Length: > 0 } && !string.Equals(given, resolved, StringComparison.Ordinal)) return $"CaptureId '{given}' and CaptureKey '{captureKey}' name different recordings (the key is held by {resolved}): give one or the other.";
            data["CaptureId"] = resolved;
            data.Remove("CaptureKey");
        }
        // A script of pictures and clips (2026-10-16, Sudio.Docs#120) is written for NO recording: every scene names what it shows.
        if (NotText(data, ["CaptureId"], string.Empty) is { } captureNotText) return captureNotText;
        var captureId = Text(data["CaptureId"])?.Trim().ToLowerInvariant();
        if (captureId is { Length: 0 }) captureId = null;
        // Said empty (null or "") is said not at all: the schema reads only a recording's id there.
        if (captureId is null) { data.Remove("CaptureId"); data.Remove("CaptureKey"); }
        AssetDto? asset = null;
        if (captureId is not null)
        {
            var (ok, read) = await reader.TryGetAssetAsync(tenantId, captureId);
            if (!ok) return "The asset store could not be read; try again.";
            asset = read;
            if (asset is null) return $"No capture '{captureId}' for this tenant: list-assets kind=capture shows the project's recordings (request-upload kind capture brings one in).";
            if (!string.Equals(asset.Kind, "capture", StringComparison.OrdinalIgnoreCase)) return "CaptureId must name a capture asset: the footage the scenes' timings refer to. A script of pictures and clips leaves CaptureId out and names each scene's SourceAssetId.";
            if (!string.Equals(asset.ProjectId, projectId, StringComparison.OrdinalIgnoreCase)) return "The capture belongs to another project.";
            if (!string.Equals(asset.Status, "ready", StringComparison.OrdinalIgnoreCase)) return "The capture is not ready yet (or failed): a script is written for finished footage.";
        }
        // A FILM'S SCRIPT (2026-10-19, Synion.Docs#61 slice 2): FilmId writes the scenes from the film itself, one per clip its
        // production's cut keeps, in panel order, each the whole clip saying its panel's words unchanged. Checked below like any scenes.
        if (data["FilmId"] is not null && await FilmScenesOf(data, captureId, projectId, tenantId, reader) is { } notFilm) return notFilm;
        if (data["Scenes"] is not JsonArray scenes || scenes.Count == 0) return "Scenes must be a non-empty array: each scene {Title?, InMs, OutMs, Narration, EmphasisStep?} in playing order, or {SourceAssetId, HoldMs} for a picture.";
        if (scenes.Count > MaxScenes) return $"{scenes.Count} scenes is too many: a script holds up to {MaxScenes} (merge the shortest).";
        var steps = asset?.Steps ?? [];
        var durationMs = asset?.DurationSeconds is { } d && d > 0 ? (d + 1) * 1000 : (int?)null;
        // The pictures the scenes show: held for their scene, never cut (2026-10-16).
        var stills = new HashSet<string>(StringComparer.Ordinal);
        // THE RECORDINGS THE SCENES NAME: each distinct one read ONCE however many scenes name it, and checked against the same
        // three things as the script's own — this project's, a capture, ready. A scene naming the script's OWN capture is not
        // another recording: it is folded back to the plain case here, so the aggregate does not count it as a second timeline.
        var sourceMs = new Dictionary<string, (int? LimitMs, int Seconds)>(StringComparer.Ordinal);
        // Each other recording's STEPS, read in the same pass (2026-09-18): a scene marks steps of the recording it is cut from.
        var sourceSteps = new Dictionary<string, List<AssetStepDto>>(StringComparer.Ordinal);
        for (var i = 0; i < scenes.Count; i++)
        {
            if (scenes[i] is not JsonObject s) return $"Scene {i + 1} is not an object.";
            // A scene is the CALLER'S object and the schema has not seen it yet, so each field is read by its kind here:
            // "0" where 0 belongs would throw out of GetValue<T> and reach the agent as a 500 instead of the reason.
            if (NotText(s, ["Title", "Narration", "Caption", "Role", "Module", "CaptureId", "CaptureKey", "SourceAssetId", "SourceKey"], $"Scene {i + 1}'s ") is { } notText) return notText;
            if (NotWhole(s, ["InMs", "OutMs", "HoldMs"], "a whole number of milliseconds", $"Scene {i + 1}'s ") is { } notTime) return notTime;
            if (NotWhole(s, ["EmphasisStep"], "the index of one of the capture's steps", $"Scene {i + 1}'s ") is { } notStep) return notStep;
            if (s["EmphasisSteps"] is { } listed && (listed is not JsonArray indexes || indexes.Any(n => Whole(n) is null)))
                return $"Scene {i + 1}'s EmphasisSteps must be a list of step indexes (whole numbers), e.g. [2, 3, 4]: get-asset on the recording lists its steps.";
            // The asset a scene is cut from (2026-09-18, #4b) is SourceAssetId / SourceKey on the wire — a capture, a clip or a
            // render — with CaptureId / CaptureKey the older way of saying a recording, still exact. The ScreenWriter knows one
            // field for it, CaptureId: whatever was said lands there, and the other names leave the wire.
            var sourceGiven = Text(s["SourceAssetId"])?.Trim().ToLowerInvariant() ?? Text(s["CaptureId"])?.Trim().ToLowerInvariant();
            var sourceKey = Text(s["SourceKey"])?.Trim().ToLowerInvariant() ?? Text(s["CaptureKey"])?.Trim().ToLowerInvariant();
            if (s["SourceKey"] is not null || s["CaptureKey"] is not null)
            {
                if (string.IsNullOrEmpty(sourceKey)) return $"Scene {i + 1}'s SourceKey must be a module key ([a-z0-9-]), or leave it out.";
                var (keyRefusal, resolved) = await ResolveKeyAsync(tenantId, projectId, sourceKey, SceneSourceKinds, SceneSourceWords, reader);
                if (keyRefusal is not null) return $"Scene {i + 1}: {keyRefusal}";
                if (sourceGiven is { Length: > 0 } && !string.Equals(sourceGiven, resolved, StringComparison.Ordinal)) return $"Scene {i + 1}'s SourceAssetId and SourceKey name different assets (the key is held by {resolved}): give one or the other.";
                sourceGiven = resolved;
            }
            s.Remove("SourceAssetId"); s.Remove("SourceKey"); s.Remove("CaptureKey"); s.Remove("CaptureId");
            if (sourceGiven is not { Length: > 0 } from) continue;
            if (string.Equals(from, captureId, StringComparison.Ordinal)) continue;
            s["CaptureId"] = from;
            if (sourceMs.ContainsKey(from)) continue;
            var (okSource, clip) = await reader.TryGetAssetAsync(tenantId, from);
            if (!okSource) return "The asset store could not be read; try again.";
            if (clip is null || !SceneSourceKinds.Contains(clip.Kind, StringComparer.OrdinalIgnoreCase)) return $"Scene {i + 1} is cut from '{from}', which is not a {SceneSourceWords} of this tenant: list-assets shows the project's recordings, clips, renders and pictures.";
            if (!string.Equals(clip.ProjectId, projectId, StringComparison.OrdinalIgnoreCase)) return $"Scene {i + 1} is cut from '{from}', which belongs to another project: a script draws only on assets of its own project.";
            if (!string.Equals(clip.Status, "ready", StringComparison.OrdinalIgnoreCase)) return $"Scene {i + 1} is cut from '{from}', which is not ready yet (or failed): a script is written for finished video.";
            // A whole extra second is forgiven, as it is for the script's own capture: durations are recorded in whole seconds.
            sourceMs[from] = clip.DurationSeconds is { } secs && secs > 0 ? ((secs + 1) * 1000, secs) : (null, 0);
            sourceSteps[from] = clip.Steps ?? [];
            if (string.Equals(clip.Kind, "image", StringComparison.OrdinalIgnoreCase)) stills.Add(from);
        }
        // In order and never overlapping WITHIN A RECORDING: a scene cut from another one starting at 0:00 is the next clip,
        // not an overlap — the rule Scripts.Normalise applies in the ScreenWriter. One recording, which is the usual script,
        // reads exactly as it always did.
        var lastOut = new Dictionary<string, (int OutMs, int Scene)>(StringComparer.Ordinal);
        for (var i = 0; i < scenes.Count; i++)
        {
            var s = (JsonObject)scenes[i]!;
            var from = Text(s["CaptureId"]);
            var key = from ?? string.Empty;
            if (from is null && captureId is null) return $"Scene {i + 1} names nothing to show: a script with no recording names every scene's SourceAssetId (a picture held for HoldMs, or a clip, recording or render cut with InMs and OutMs). list-assets shows the project's.";
            // A PICTURE is HELD (2026-10-16, Sudio.Docs#120): HoldMs is how long it stays alone on screen, transitions coming on top.
            var still = from is not null && stills.Contains(from);
            if (s["HoldMs"] is not null)
            {
                if (!still) return $"Scene {i + 1} gives HoldMs, which is for a picture: a recording, clip or render is cut with InMs and OutMs.";
                if (s["InMs"] is not null && Whole(s["InMs"]) != 0 || s["OutMs"] is not null) return $"Scene {i + 1} gives HoldMs and InMs/OutMs: a picture is held for HoldMs alone, so leave InMs and OutMs out.";
                var hold = Whole(s["HoldMs"])!.Value;
                if (hold < MinSceneMs || hold > MaxHoldMs) return $"Scene {i + 1}'s HoldMs is {hold}: a picture is held between {MinSceneMs} and {MaxHoldMs} ms.";
                s["InMs"] = 0; s["OutMs"] = hold; s.Remove("HoldMs");
            }
            else if (still && s["OutMs"] is null) return $"Scene {i + 1} shows the picture '{from}': say how long it stays with HoldMs (e.g. 3000).";
            var inMs = Whole(s["InMs"]) ?? -1;
            var narration = Text(s["Narration"])?.Trim();
            var recording = from is null ? "the capture" : still ? $"the picture '{from}'" : $"the recording '{from}'";
            // WHICH HALF OF A WALKTHROUGH MODULE THIS SCENE IS (2026-09-22). A role needs a key and a key needs a role; the rest of
            // the pair — one of each, the Action straight after its Explanation, both from the same recording — is checked once
            // every scene is read, because it is about scenes next to each other and not about this one.
            var role = Text(s["Role"])?.Trim().ToLowerInvariant();
            var module = Text(s["Module"])?.Trim().ToLowerInvariant();
            if (role is { Length: > 0 } && !Roles.Contains(role)) return $"Scene {i + 1}'s Role is '{role}': a scene is the \"explanation\" half of a module (a still frame with the words and the highlight) or its \"action\" half (the click itself), or leave Role out for a plain scene.";
            if (role is { Length: 0 }) role = null;
            if (module is { Length: 0 }) module = null;
            if (role is not null && module is null) return $"Scene {i + 1} is the {role} of a module but names no Module: both halves share one key (\"expense-category\"), which is what a re-recorded step substitutes by.";
            if (role is null && module is not null) return $"Scene {i + 1} names Module '{module}' but no Role: say whether it is the \"explanation\" or the \"action\" half, or leave Module out.";
            if (still && role is not null) return $"Scene {i + 1} shows a picture: it is held, not the {role} half of a module. Leave Role and Module out.";
            if (module is not null && !ModuleKeyPattern().IsMatch(module)) return $"Scene {i + 1}'s Module must be a key of lower-case letters, digits and hyphens (2–40), e.g. \"expense-category\".";
            // An EXPLANATION is ONE STILL FRAME at InMs: the studio sets its out point, because what it plays is not what it stays.
            if (role == RoleExplanation)
            {
                if (s["OutMs"] is not null && Whole(s["OutMs"]) is { } said && said != inMs + StillMs)
                    return $"Scene {i + 1} is an Explanation: it is one still frame at InMs and the studio holds it for as long as the voice runs, so leave OutMs out.";
                s["OutMs"] = inMs + StillMs;
            }
            var outMs = Whole(s["OutMs"]) ?? -1;
            if (inMs < 0 || outMs <= inMs) return $"Scene {i + 1}: OutMs ({outMs}) must be after InMs ({inMs}), both in milliseconds from the start of {recording}.";
            if (outMs - inMs < MinSceneMs) return $"Scene {i + 1} is {outMs - inMs} ms long: a scene plays for at least {MinSceneMs} ms (merge it with its neighbour, or give it more of {recording}).";
            if (still && outMs - inMs > MaxHoldMs) return $"Scene {i + 1} holds a picture for {outMs - inMs} ms: up to {MaxHoldMs}.";
            if (!still && lastOut.TryGetValue(key, out var previous) && inMs < previous.OutMs) return $"Scene {i + 1} starts at {inMs} ms of {recording}, before scene {previous.Scene} ends at {previous.OutMs} ms of the same one: the scenes of one recording play in order and never overlap.";
            var (max, seconds) = from is null ? (durationMs, asset?.DurationSeconds ?? 0) : still ? (null, 0) : sourceMs[from];
            if (max is not null && outMs > max) return $"Scene {i + 1} ends at {outMs} ms, past the {seconds} seconds of {recording}: a scene cannot outlast the footage it is cut from.";
            // An ACTION is language-neutral: no words, no caption, no voice of its own — all three belong to its Explanation, which
            // is what makes translating a walkthrough cost only the explanations and leave every action clip untouched.
            var caption = Text(s["Caption"])?.Trim();
            if (role == RoleAction)
            {
                if (!string.IsNullOrWhiteSpace(narration)) return $"Scene {i + 1} is the Action of module '{module}': it is language-neutral and carries no words — put them on its Explanation, the scene before it.";
                if (!string.IsNullOrWhiteSpace(caption) || !string.IsNullOrWhiteSpace(Text(s["Voice"])) || !string.IsNullOrWhiteSpace(Text(s["Profile"])))
                    return $"Scene {i + 1} is the Action of module '{module}': it draws no caption and speaks with no voice — both belong to its Explanation.";
                s.Remove("Narration"); s.Remove("Caption");
            }
            else
            {
                // A picture, or any scene of a script with no recording, may go without words (2026-10-16): it is silent and the music plays.
                if (string.IsNullOrWhiteSpace(narration) && !still && captureId is not null) return $"Scene {i + 1} has no Narration: every scene of a recording needs its words (up to 600 characters), except the Action half of a module. A picture may go without.";
                if (string.IsNullOrWhiteSpace(narration)) s.Remove("Narration");
                else if (narration.Length > 600) return $"Scene {i + 1}'s Narration is {narration.Length} characters: up to 600 fit a scene (about 2.5 words a second of footage).";
                if (s["Caption"] is not null && string.IsNullOrWhiteSpace(caption)) return $"Scene {i + 1}'s Caption is empty: leave it out and the caption is the narration.";
                if ((caption?.Length ?? 0) > CaptionMaxLength) return $"Scene {i + 1}'s Caption is {caption!.Length} characters: up to {CaptionMaxLength}, like the narration it stands in for.";
            }
            if ((Text(s["Title"])?.Length ?? 0) > 80) return $"Scene {i + 1}'s Title is over 80 characters.";
            // THE STEPS A SCENE MARKS (2026-09-18) are steps of the recording THE SCENE IS CUT FROM — the script's own, or the one
            // it names — and a scene may mark several (EmphasisSteps; the single EmphasisStep is the list of one it always was).
            // Before this only a scene of the script's own capture could mark one, and only one: lighting five cards of a second
            // recording in turn took a whole extra production rendered as a module.
            var asked = s["EmphasisSteps"] is JsonArray several ? several.Select(n => Whole(n)!.Value).Distinct().ToList() : Whole(s["EmphasisStep"]) is { } one ? [one] : new List<int>();
            if (asked.Count > MaxEmphasisPerScene) return $"Scene {i + 1} marks {asked.Count} steps: a scene marks up to {MaxEmphasisPerScene} (split the scene — each mark is on screen for a beat).";
            var theirs = from is null ? steps : sourceSteps.GetValueOrDefault(from) ?? [];
            // An EXPLANATION highlights the controls its ACTION operates, so its marks are checked against the ACTION's window —
            // its own is a single frame, in which nothing at all could happen — and it needs no room to lead into a click, because
            // the click happens in the scene after it.
            var markTo = outMs;
            if (role == RoleExplanation && i + 1 < scenes.Count && scenes[i + 1] is JsonObject after
                && string.Equals(Text(after["Role"])?.Trim().ToLowerInvariant(), RoleAction, StringComparison.Ordinal)
                && string.Equals(Text(after["Module"])?.Trim().ToLowerInvariant(), module, StringComparison.Ordinal))
                markTo = Whole(after["OutMs"]) ?? outMs;
            foreach (var index in asked)
            {
                if (theirs.Count == 0) return $"Scene {i + 1} names EmphasisStep {index}, but {recording} has no steps (a recording brought in without its recorder's Steps, a clip or a render has none): omit EmphasisStep, or bring the recording in again with request-upload Steps.";
                var marked = theirs.FirstOrDefault(st => st.Index == index && st.Kind is "click" or "type");
                if (marked is null) return $"Scene {i + 1} names EmphasisStep {index}, which is not a click or type step of {recording}: get-asset on it lists its steps.";
                if (marked.AtMs is { } at && (at < inMs || at > markTo)) return role == RoleExplanation
                    ? $"Scene {i + 1} is the Explanation of module '{module}' and highlights step {index}, which happens at {at} ms of {recording} — outside its Action ({inMs}–{markTo} ms). An Explanation highlights what its Action operates: mark a step the Action makes, or widen the Action."
                    : $"Scene {i + 1} marks step {index}, which happens at {at} ms of {recording} — outside the scene ({inMs}–{outMs} ms), so the mark would never be on screen: widen the scene to include it, or mark a step that happens inside it.";
                // The mark LEADS INTO the click for a second and ends AT it (the click is what moves the page), so a step at its scene's very
                // start has no room for one and the Renderer draws none. Said here, with the fix, rather than found on the finished video.
                // An EXPLANATION is exempt: its highlight is not a mark leading into a click, it is what the viewer is being told about.
                if (role != RoleExplanation && marked.AtMs is { } when && when - inMs < MinMarkLeadMs) return $"Scene {i + 1} marks step {index}, which happens {when - inMs} ms into the scene: the mark leads INTO the click and ends at it, so it needs room before the step. Begin the scene about a second before {when} ms (InMs {Math.Max(0, when - 1000)} or earlier), or leave this step unmarked.";
            }
            // A still occupies an INSTANT of its recording, so it does not move that recording's clock on: an Explanation and the
            // Action it opens both begin on the same frame, which is what "from the same UI state" means.
            if (role != RoleExplanation && !still) lastOut[key] = (outMs, i + 1);
        }
        if (ModuleRefusal(scenes) is { } pairRefusal) return pairRefusal;
        data.Remove("Capture");
        if (asset is not null) data["Capture"] = new JsonObject
        {
            ["DurationSeconds"] = asset.DurationSeconds ?? 0,
            ["Steps"] = new JsonArray(steps.Select(st => (JsonNode)new JsonObject
            {
                ["Index"] = st.Index, ["Kind"] = st.Kind, ["Text"] = st.Text, ["Label"] = st.Label, ["Url"] = st.Url, ["AtMs"] = st.AtMs,
                ["PageTitle"] = st.PageTitle, ["PageUrl"] = st.PageUrl, ["Headings"] = st.Headings is null ? null : new JsonArray(st.Headings.Select(h => (JsonNode)h).ToArray())
            }).ToArray())
        };
        // The other recordings' steps travel the way the first one's do (and the way draft-script's AlsoFrom always did): the
        // component reads no asset. ALWAYS overwritten, so a caller can never hand the ScreenWriter steps of its own making.
        data.Remove("Sources");
        var withSteps = sourceSteps.Where(kv => kv.Value.Count > 0).ToList();
        if (withSteps.Count > 0)
            data["Sources"] = new JsonArray(withSteps.Select(kv => (JsonNode)new JsonObject
            {
                ["CaptureId"] = kv.Key,
                ["Capture"] = new JsonObject
                {
                    ["DurationSeconds"] = sourceMs[kv.Key].Seconds,
                    ["Steps"] = new JsonArray(kv.Value.Select(st => (JsonNode)new JsonObject { ["Index"] = st.Index, ["Kind"] = st.Kind, ["Text"] = st.Text, ["Label"] = st.Label, ["AtMs"] = st.AtMs }).ToArray())
                }
            }).ToArray());
        ce.Data = data;
        return null;
    }

    /// <summary>draft-script carries the capture the writer reads (steps with page context, duration), copied from the Capturer's asset document. Fail-closed: not a ready capture of that project = refused here.</summary>
    /// <summary>The most pieces of what is said the writer is shown, and the longest each may be: a long call is written from its first part.</summary>
    public const int MaxSaidPieces = 200;
    public const int MaxSaidChars = 300;

    private static async Task<string?> EnrichScriptAsync(CloudEventRequest ce, string tenantId, IDataReader reader, AppSettings? settings, IStoredDocuments? documents = null)
    {
        var data = Payload(ce);
        if (data is null) return "The payload is not a JSON object.";
        var projectId = Text(data["ProjectId"])?.Trim().ToLowerInvariant();
        var captureId = Text(data["CaptureId"])?.Trim().ToLowerInvariant();
        if (projectId is null || captureId is null) return "ProjectId and CaptureId are required.";
        var (ok, asset) = await reader.TryGetAssetAsync(tenantId, captureId);
        if (!ok) return "The asset store could not be read; try again.";
        if (asset is null) return $"No capture '{captureId}' for this tenant.";
        if (!string.Equals(asset.Kind, "capture", StringComparison.OrdinalIgnoreCase)) return "CaptureId must name a capture asset.";
        if (!string.Equals(asset.ProjectId, projectId, StringComparison.OrdinalIgnoreCase)) return "The capture belongs to another project.";
        if (!string.Equals(asset.Status, "ready", StringComparison.OrdinalIgnoreCase)) return "The capture is not ready yet (or failed): the writer needs finished footage.";
        // WHAT IS SAID IN IT (2026-10-16, Sudio.Docs#30 slice 2): a transcript of this recording, read here and handed over, because the
        // writer reads no asset. With it a recording needs no steps: a spoken demo is written from what is said.
        if (data["TranscriptAssetId"] is not null)
        {
            if (await SaidAsync(data, tenantId, projectId, captureId, reader, documents) is { } unsaid) return unsaid;
        }
        else data.Remove("Transcript");
        var said = data["Transcript"] is not null;
        if ((asset.Steps is null || asset.Steps.Count == 0) && !said)
            return "The capture carries no steps to write from: record-walkthrough records them, and request-upload kind capture takes the Steps your own recorder took. A recording with a voice can be written from what is said instead: transcribe-asset it, then give TranscriptAssetId.";
        if ((asset.Steps is null || asset.Steps.Count == 0) && string.Equals(Text(data["Pattern"]), "modules", StringComparison.OrdinalIgnoreCase))
            return "Modules are written from recorded steps (the clicks and the typing), and this recording has none: leave Pattern out to write scenes from what is said.";
        data["Capture"] = StepsOf(asset);

        // MORE RECORDINGS TO WRITE ACROSS (2026-09-17): each checked exactly as the first is, and stamped with its own steps,
        // because the writer cannot read an asset and the aggregate cannot either.
        if (data["AlsoFrom"] is JsonArray more)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal) { captureId };
            foreach (var entry in more)
            {
                if (entry is not JsonObject one) return "AlsoFrom must be a list of { CaptureId }.";
                var id = Text(one["CaptureId"])?.Trim().ToLowerInvariant();
                if (string.IsNullOrEmpty(id)) return "Every entry of AlsoFrom needs a CaptureId.";
                if (!seen.Add(id)) return $"AlsoFrom names '{id}' twice (or it is already CaptureId): each recording is offered the writer once.";
                var (okMore, also) = await reader.TryGetAssetAsync(tenantId, id);
                if (!okMore) return "The asset store could not be read; try again.";
                if (also is null) return $"No capture '{id}' for this tenant.";
                if (!string.Equals(also.Kind, "capture", StringComparison.OrdinalIgnoreCase)) return $"AlsoFrom '{id}' must name a capture asset.";
                if (!string.Equals(also.ProjectId, projectId, StringComparison.OrdinalIgnoreCase)) return $"The capture '{id}' belongs to another project.";
                if (!string.Equals(also.Status, "ready", StringComparison.OrdinalIgnoreCase)) return $"The capture '{id}' is not ready yet (or failed): the writer needs finished footage.";
                if (also.Steps is null || also.Steps.Count == 0) return $"The capture '{id}' carries no recorded steps to write from.";
                one["CaptureId"] = id;
                one["Capture"] = StepsOf(also);
            }
        }
        if (await StampKeysAndModelAsync(data, tenantId, reader, settings, FeatureModels.Writing) is { } noKeys) return noKeys;
        ce.Data = data;
        return null;
    }

    /// <summary>
    /// The transcript named by TranscriptAssetId, checked and read (2026-10-16, Sudio.Docs#30): a READY transcript of THIS recording, its timed
    /// pieces handed over as Transcript {AssetId, Segments}, at most <see cref="MaxSaidPieces"/>, each at most <see cref="MaxSaidChars"/>. The
    /// words are DATA spoken by whoever was recorded, and the writer is told so.
    /// </summary>
    private static async Task<string?> SaidAsync(JsonObject data, string tenantId, string projectId, string captureId, IDataReader reader, IStoredDocuments? documents)
    {
        var id = Text(data["TranscriptAssetId"])?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(id)) return "TranscriptAssetId must be a transcript's asset id (asset://transcript/{id}), or leave it out.";
        var (ok, transcript) = await reader.TryGetAssetAsync(tenantId, id);
        if (!ok) return "The asset store could not be read; try again.";
        if (transcript is null || !string.Equals(transcript.Kind, "transcript", StringComparison.OrdinalIgnoreCase)) return $"No transcript '{id}' for this tenant: transcribe-asset the recording first (list-assets kind=transcript shows the project's).";
        if (!string.Equals(transcript.ProjectId, projectId, StringComparison.OrdinalIgnoreCase)) return "The transcript belongs to another project.";
        if (!string.Equals(transcript.SourceAssetId, captureId, StringComparison.OrdinalIgnoreCase))
            return $"The transcript '{id}' is of another recording ({transcript.SourceAssetId}): a script is written from the words of the recording it is cut from. transcribe-asset {captureId}, or write for the recording the transcript is of.";
        if (!string.Equals(transcript.Status, "ready", StringComparison.OrdinalIgnoreCase) || transcript.PurgedAt is not null)
            return "The transcript is not ready yet (or failed, or was removed): wait for get-asset to say ready.";
        if (documents is null || string.IsNullOrEmpty(transcript.StorageKey)) return "The transcript's words could not be read here; try again.";
        var text = await documents.ReadTextAsync(transcript.StorageKey, 8_000_000, CancellationToken.None);
        if (text is null) return "The transcript's words could not be read; try again.";
        JsonArray pieces;
        try
        {
            var doc = JsonNode.Parse(text) as JsonObject;
            var segments = doc?.FirstOrDefault(kv => string.Equals(kv.Key, "segments", StringComparison.OrdinalIgnoreCase)).Value as JsonArray;
            pieces = new JsonArray((segments ?? []).OfType<JsonObject>()
                .Select(s => (Start: Whole(Member(s, "startMs")), End: Whole(Member(s, "endMs")), Words: Text(Member(s, "text"))?.Trim()))
                .Where(s => s.Start is >= 0 && s.End >= s.Start && !string.IsNullOrEmpty(s.Words))
                .Take(MaxSaidPieces)
                .Select(s => (JsonNode)new JsonObject { ["StartMs"] = s.Start, ["EndMs"] = s.End, ["Text"] = Bounded(s.Words!) })
                .ToArray());
        }
        catch (System.Text.Json.JsonException) { return "The transcript's words could not be read; try again."; }
        if (pieces.Count == 0) return "The transcript has no timed words to write from.";
        data["TranscriptAssetId"] = id;
        data["Transcript"] = new JsonObject { ["AssetId"] = id, ["Segments"] = pieces };
        return null;

        static JsonNode? Member(JsonObject o, string name) => o.FirstOrDefault(kv => string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase)).Value;
        // Cut on a character, never inside one: half an emoji is no text at all.
        static string Bounded(string words) => words.Length <= MaxSaidChars ? words : words[..(char.IsHighSurrogate(words[MaxSaidChars - 1]) ? MaxSaidChars - 1 : MaxSaidChars)];
    }

    /// <summary>A capture's recorded steps as the writer is given them: the component reads no asset, so the edge hands them over. None, for a recording written from what is said.</summary>
    private static JsonObject StepsOf(Contracts.Model.Composing.AssetDto asset) => new()
    {
        ["DurationSeconds"] = asset.DurationSeconds ?? Math.Max(1, ((asset.Steps ?? []).Select(s => s.AtMs ?? 0).DefaultIfEmpty(0).Max() + 1000) / 1000),
        ["Steps"] = new JsonArray((asset.Steps ?? []).Select(s => (JsonNode)new JsonObject
        {
            ["Index"] = s.Index, ["Kind"] = s.Kind, ["Text"] = s.Text, ["Label"] = s.Label, ["Url"] = s.Url, ["AtMs"] = s.AtMs,
            ["PageTitle"] = s.PageTitle, ["PageUrl"] = s.PageUrl, ["Headings"] = s.Headings is null ? null : new JsonArray(s.Headings.Select(h => (JsonNode)h).ToArray())
        }).ToArray())
    };

    /// <summary>narrate-script carries the script the voice reads (language, tone, every scene's words), copied from the ScreenWriter's script document. Fail-closed: not a ready script of that project = refused here.</summary>
    /// <summary>
    /// remove-asset: fills in the storage key and the size the aggregate records — the component may not read the read
    /// model for itself — and refuses while anything still points at the asset. The refusal names WHAT holds it and
    /// what to do, because "in use" without the video's name is a dead end.
    /// </summary>
    private static async Task<string?> EnrichRemoveAsync(CloudEventRequest ce, string tenantId, IDataReader reader)
    {
        var data = Payload(ce);
        if (data is null) return "The payload is not a JSON object.";
        var projectId = Text(data["CorrelationId"])?.Trim().ToLowerInvariant();
        var assetId = Text(data["AssetId"])?.Trim().ToLowerInvariant();
        if (projectId is null || assetId is null) return "CorrelationId (the project) and AssetId are required.";

        var (okAsset, asset) = await reader.TryGetAssetAsync(tenantId, assetId);
        if (!okAsset) return "The asset store could not be read; try again.";
        if (asset is null) return $"No asset '{assetId}' for this tenant. list-assets shows what this project holds.";
        if (!string.Equals(asset.ProjectId, projectId, StringComparison.OrdinalIgnoreCase))
            return $"That asset belongs to project '{asset.ProjectId}': send remove-asset with THAT project as CorrelationId.";
        if (asset.PurgedAt is not null) return "That asset's bytes are already gone; it stays listed as the record of what was made.";
        // A storyboard (2026-10-04) has no file of its own: its pictures are its drawn panels, each an image asset made from it. Removed on
        // its own (2026-10-23, Sudio.Docs#42), its record goes and its pictures with it.
        if (Storyboards.Is(asset)) return await EnrichRemoveStoryboardAsync(data, ce, asset, tenantId, reader);
        // A rehearsal (2026-10-04) has no file either: what it kept is one still per step, each an image asset of its own.
        if (string.Equals(asset.Kind, Assets.RehearsalKind, StringComparison.OrdinalIgnoreCase))
            return "A rehearsal has no file of its own to remove: what it kept is one still per step, each an image asset (its steps' frameAssetId), kept and reclaimed like any image of the library (get-asset on one says when it goes); to be rid of one sooner, remove-asset that image.";
        if (string.IsNullOrWhiteSpace(asset.StorageKey)) return "That asset has no file to remove yet (it never finished): there is nothing to reclaim.";
        // A drawn panel's picture goes with its storyboard, never alone: the board would show a ready panel with no picture.
        if (Storyboards.IsPanelImage(asset))
        {
            var (okBoard, board) = await reader.TryGetAssetAsync(tenantId, asset.SourceAssetId!.Trim().ToLowerInvariant());
            if (!okBoard) return "The asset store could not be read; try again.";
            if (Storyboards.Is(board) && board!.PurgedAt is null)
            {
                var panel = board.Storyboard?.Panels.FirstOrDefault(p => Same(p.AssetId, asset.Id) || Same(p.StorageKey, asset.StorageKey));
                return $"That image is {(panel is null ? "a drawn panel" : $"panel {panel.Index}")} of storyboard '{board.Id}'{(string.IsNullOrWhiteSpace(board.Name) ? "" : $" ({board.Name})")}: a panel's picture goes with its storyboard. {Storyboards.NotRemovedAlone}";
            }
        }

        var (okProject, project) = await reader.TryGetProjectAsync(tenantId, projectId);
        if (!okProject) return "The project store could not be read; try again.";
        if (project is null) return $"No project '{projectId}' for this tenant.";
        if (string.Equals(project.LogoAssetId, assetId, StringComparison.OrdinalIgnoreCase))
            return "That asset is this project's LOGO: every card of every video draws it. set-brand with another logo first, then remove this one.";

        var (okProds, productions) = await reader.TryGetProductionsAsync(tenantId, projectId, 200);
        if (!okProds) return "The production store could not be read; try again.";
        var takeId = asset.Narration?.NarrationId;
        foreach (var p in productions.Where(p => !string.Equals(p.Status, "archived", StringComparison.OrdinalIgnoreCase)))
        {
            var holds =
                Same(p.FootageAssetId, assetId) ? "is the footage it is cut from (choose-footage another capture, or archive-production)" :
                Same(p.IntroAssetId, assetId) ? "is the intro card it opens on (drop-intro, choose another, or archive-production)" :
                Same(p.MusicAssetId, assetId) ? "is the music bed under it (drop-music, or archive-production)" :
                p.Attachments.FirstOrDefault(a => Same(a.AssetId, assetId)) is { } held ? $"is its {held.Role} (detach-asset Role {held.Role}, attach another, or archive-production)" :
                takeId is not null && Same(p.NarrationId, takeId) ? "belongs to the narration take it is voiced with (drop-narration, choose another take, or archive-production)" :
                null;
            if (holds is not null)
                return $"Production '{p.Id}'{(string.IsNullOrWhiteSpace(p.Name) ? "" : $" ({p.Name})")} still uses it: that asset {holds}.";
        }

        // What the component may not read for itself, exactly as the other enrichers supply it — and assigned BACK,
        // because Payload() hands out a copy unless the request is already holding a JsonObject.
        data["StorageKey"] = asset.StorageKey;
        data["Bytes"] = asset.Bytes;
        data["Reason"] = "removed";
        var (noDerived, derived) = await DerivedOfAsync(tenantId, assetId, reader);
        if (noDerived is not null) return noDerived;
        if (derived.Count > 0) data["Derived"] = derived;
        ce.Data = data;
        return null;
    }

    /// <summary>
    /// remove-asset of a storyboard (2026-10-23, Sudio.Docs#42): the board's record is purged (it has no file of its own) and its pictures
    /// go with it as Derived, each drawn panel's and the cast sheet it drew, but for a picture another board of the production still shows
    /// (a version following its cast sheet) and the person's own picture of the cast; a sheet it followed that an earlier, removed board
    /// drew goes with the last board that shows it. Nothing made FROM it goes (its keyframes, their film stand on their own). Refused while
    /// a board of the production is being drawn (its own pictures still coming, or another taking pictures from it) or, for keyframes, while
    /// their film is shot. A picture with no asset of its own on record is left to the projector, which dates it for the janitor.
    /// </summary>
    private static async Task<string?> EnrichRemoveStoryboardAsync(JsonObject data, CloudEventRequest ce, AssetDto board, string tenantId, IDataReader reader)
    {
        if (string.Equals(board.Status, "pending", StringComparison.OrdinalIgnoreCase))
            return $"STORYBOARD_DRAWING: storyboard '{board.Id}' is being drawn now, and its pictures are still coming: wait until get-asset says it is ready or failed, then remove it.";
        var (ok, boards) = string.IsNullOrWhiteSpace(board.ProductionId) || string.IsNullOrWhiteSpace(board.ProjectId)
            ? (true, [])
            : await Storyboards.BoardsAsync(reader, tenantId, board.ProjectId, board.ProductionId, _ => false);
        if (!ok) return "The asset store could not be read; try again.";
        // A version or keyframes being made may be taking their pictures from this board right now.
        if (boards.FirstOrDefault(b => !Same(b.Id, board.Id) && string.Equals(b.Status, "pending", StringComparison.OrdinalIgnoreCase)) is { } drawing)
            return $"STORYBOARD_DRAWING: storyboard '{drawing.Id}' of this production is being drawn now and may take its pictures from this one: wait until get-asset says it is ready or failed, then remove this one.";
        if (Storyboards.IsKeyframes(board))
        {
            var films = await reader.TryGetAssetsAsync(tenantId, board.ProjectId!, board.ProductionId!, Films.Kind, null, 1, null, null, null);
            if (!films.Success) return "The asset store could not be read; try again.";
            if (films.Assets.FirstOrDefault() is { PurgedAt: null } shooting && string.Equals(shooting.Status, "pending", StringComparison.OrdinalIgnoreCase))
                return $"FILM_SHOOTING: the film '{shooting.Id}' is being shot from these keyframes now: wait until it is shot (or stop-film), then remove them.";
        }
        var shown = boards.Where(b => !Same(b.Id, board.Id))
            .SelectMany(b => (b.Storyboard?.Panels ?? []).Select(p => p.StorageKey).Append(b.Storyboard?.CastSheet?.StorageKey)).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var pictures = (board.Storyboard?.Panels ?? []).Select(p => (p.AssetId, p.StorageKey, p.Bytes));
        if (board.Storyboard?.CastSheet is { } sheet)
        {
            if (!string.Equals(sheet.Status, "given", StringComparison.OrdinalIgnoreCase)) pictures = pictures.Append((sheet.AssetId, sheet.StorageKey, sheet.Bytes));
            // A sheet it followed that a board drew (never the person's own picture): it goes with the last board that shows it, once the board
            // that drew it is removed too.
            else if (sheet.AssetId is { Length: > 0 } followed)
            {
                var (okPicture, picture) = await reader.TryGetAssetAsync(tenantId, followed.Trim().ToLowerInvariant());
                if (!okPicture) return "The asset store could not be read; try again.";
                if (Storyboards.IsPanelImage(picture) && picture!.PurgedAt is null && !boards.Any(b => Same(b.Id, picture.SourceAssetId)))
                    pictures = pictures.Append((picture.Id, picture.StorageKey, picture.Bytes));
            }
        }
        var derived = new JsonArray();
        foreach (var (id, key, bytes) in pictures.DistinctBy(p => p.StorageKey))
            if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(key) && !shown.Contains(key))
                derived.Add(new JsonObject { ["AssetId"] = id.Trim().ToLowerInvariant(), ["StorageKey"] = key, ["Bytes"] = Math.Max(0, bytes ?? 0) });
        data["StorageKey"] = "";
        data["Bytes"] = 0;
        data["Reason"] = "removed";
        if (derived.Count > 0) data["Derived"] = derived; else data.Remove("Derived");
        ce.Data = data;
        return null;
    }

    /// <summary>
    /// The janitor's purge-asset (2026-09-16): nothing of the janitor's own is checked here — the Composer guards the purge —
    /// but what was made FROM the asset (its transcripts) is put on the command as Derived, so it goes in the same act.
    /// The tenant is the command's: the janitor sends on the platform route for any tenant.
    /// </summary>
    private static async Task<string?> EnrichPurgeAsync(CloudEventRequest ce, IDataReader reader)
    {
        var data = Payload(ce);
        if (data is null) return "The payload is not a JSON object.";
        var tenant = Str(data, "TenantId");
        var assetId = Str(data, "AssetId")?.ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(tenant) || string.IsNullOrWhiteSpace(assetId)) return null; // the schema says what is missing
        var (noDerived, derived) = await DerivedOfAsync(tenant, assetId, reader);
        if (noDerived is not null) return noDerived;
        if (derived.Count == 0) return null;
        data["Derived"] = derived;
        ce.Data = data;
        return null;
    }

    /// <summary>
    /// What goes with an asset when its bytes go: everything READY and unpurged that was made FROM it (bytes in storage under
    /// a key) — its transcripts, and the subtitle track attached to a brought-in render (2026-09-18). A pending one has no
    /// bytes yet and is left to the projector's backstop, which dates it at the purge; a failed one has nothing to remove.
    /// The store not answering is a refusal — a purge that silently forgot the transcript would leave bytes nobody can
    /// reach and a document that says they are there.
    /// </summary>
    private static async Task<(string? Refusal, JsonArray Derived)> DerivedOfAsync(string tenantId, string assetId, IDataReader reader)
    {
        var (ok, transcripts) = await reader.TryGetDerivedAsync(tenantId, assetId, 50);
        if (!ok) return ("The asset store could not be read; try again.", []);
        var rows = transcripts
            .Where(t => t.PurgedAt is null && !string.IsNullOrWhiteSpace(t.StorageKey) && string.Equals(t.Status, "ready", StringComparison.OrdinalIgnoreCase))
            .Select(t => (JsonNode)new JsonObject { ["AssetId"] = t.Id, ["StorageKey"] = t.StorageKey, ["Bytes"] = t.Bytes })
            .ToArray();
        return (null, new JsonArray(rows));
    }

    /// <summary>
    /// transcribe-asset (2026-09-16): the asset is this tenant's, in this project, READY, unpurged, of a kind that carries
    /// sound, within the ceiling; NOT already transcribed (the same minutes are never paid twice); under the day's cap.
    /// Then Source {StorageKey, ContentType, DurationSeconds} is copied from its document (the component may not read the
    /// read model) and the account's own provider key is stamped, as on narrate-script.
    /// </summary>
    private static async Task<string?> EnrichTranscribeAsync(CloudEventRequest ce, string tenantId, IDataReader reader, AppSettings? settings)
    {
        var data = Payload(ce);
        if (data is null) return "The payload is not a JSON object.";
        var bounds = settings?.Transcribing ?? new TranscribingSettings();
        var transcriptId = Str(data, "CorrelationId")?.ToLowerInvariant();
        if (transcriptId is null || !Guid.TryParse(transcriptId, out _)) return "CorrelationId must be a fresh UUID you mint: it becomes the transcript id, and the transcript asset is asset://transcript/{CorrelationId}.";
        var projectId = Str(data, "ProjectId")?.ToLowerInvariant();
        if (projectId is null || !Guid.TryParse(projectId, out _)) return "ProjectId must be the project's uuid (the asset's projectId on list-assets).";
        var assetId = Str(data, "AssetId")?.ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(assetId)) return "AssetId is required: a READY capture, audio or render of the project (list-assets).";
        var kind = assetId.StartsWith("asset://", StringComparison.Ordinal) ? assetId["asset://".Length..].Split('/')[0] : string.Empty;
        if (!TranscribableKinds.Contains(kind)) return $"That asset is of kind '{(kind.Length > 0 ? kind : "?")}': only a capture, an audio or a render carries speech to transcribe. An image or a card has nothing to hear; a narration's words are already on list-assets (narration.text).";
        var language = Str(data, "Language");
        if (!string.IsNullOrWhiteSpace(language) && !LanguageTag().IsMatch(language)) return "Language must be a short language tag: en, it, en-GB. Omit it to have the language detected.";

        var (okAsset, asset) = await reader.TryGetAssetAsync(tenantId, assetId);
        if (!okAsset) return "The asset store could not be read; try again.";
        if (asset is null) return $"No asset '{assetId}' for this tenant. list-assets shows what this project holds.";
        if (!string.Equals(asset.ProjectId, projectId, StringComparison.OrdinalIgnoreCase))
            return $"That asset belongs to project '{asset.ProjectId}': send transcribe-asset with THAT ProjectId.";
        if (asset.PurgedAt is not null) return "That asset's bytes are gone (purgedAt): there is nothing left to hear.";
        if (!string.Equals(asset.Status, "ready", StringComparison.OrdinalIgnoreCase))
            return $"That asset is {asset.Status}: only a READY asset can be transcribed (wait for get-asset to say ready; a failed one has no file).";
        if (string.IsNullOrWhiteSpace(asset.StorageKey)) return "That asset has no file to hear yet.";
        // A render whose words are ALREADY WRITTEN beside it (2026-09-18) — the .srt the Renderer wrote
        // from the script, or a track the person attached — is transcribed by READING them: the source is the track, the
        // Generator never cuts audio or calls a provider, nothing is billed. So the checks that keep the bill sane — sound,
        // the ceiling, the day's cap, the account's key — do not apply to it; "already transcribed" still does.
        var written = string.Equals(asset.Kind, "render", StringComparison.OrdinalIgnoreCase) && asset.CaptionsBytes is > 0;
        // Measured when the bytes landed (2026-09-18): a file with no audio stream is refused here, free, instead of the
        // Generator downloading it to find the same thing out (NO_AUDIO). Null = not measured: the Generator still checks.
        if (!written && asset.HasAudio == false) return "That asset carries no audio stream (measured when its bytes landed): there is nothing to transcribe, and nothing is billed. A silent screen recording has no words of its own; narrate-script gives it a voice.";
        if (!written && asset.DurationSeconds is { } seconds && seconds > bounds.MaxMinutes * 60)
            return $"That asset plays {Math.Ceiling(seconds / 60.0):0} minutes; the studio transcribes up to {bounds.MaxMinutes} minutes in one asset. Cut it, or choose the render that carries the words.";

        var (okOwn, own) = await reader.TryGetAssetAsync(tenantId, $"asset://transcript/{transcriptId}");
        if (!okOwn) return "The asset store could not be read; try again.";
        if (own is not null) return $"A transcript '{transcriptId}' already exists: a transcript is made once under its id. Mint a fresh UUID, or read the existing one with get-asset.";
        var (okExisting, existing) = await reader.TryGetTranscriptsAsync(tenantId, assetId, null, 20);
        if (!okExisting) return "The asset store could not be read; try again.";
        var live = existing.FirstOrDefault(t => t.PurgedAt is null && (string.Equals(t.Status, "ready", StringComparison.OrdinalIgnoreCase) || string.Equals(t.Status, "pending", StringComparison.OrdinalIgnoreCase)));
        if (live is not null)
            return $"That asset already has a transcript: {live.Id} ({live.Status}). Read it with get-asset — the same minutes are never paid twice. To transcribe it again, remove-asset that transcript first.";
        if (!written)
        {
            var (okRecent, recent) = await reader.TryGetTranscriptsAsync(tenantId, null, DateTime.UtcNow.AddDays(-1), 200);
            if (!okRecent) return "The asset store could not be read; try again.";
            if (recent.Length >= bounds.MaxPerDay)
                return $"This account has asked for {bounds.MaxPerDay} transcripts in the last 24 hours: try again later. Each one is billed by the minute.";
        }

        data["CorrelationId"] = transcriptId;
        data["ProjectId"] = projectId;
        data["AssetId"] = assetId;
        if (string.IsNullOrWhiteSpace(language)) data.Remove("Language"); else data["Language"] = language.ToLowerInvariant();
        data["Source"] = written
            ? new JsonObject { ["StorageKey"] = asset.StorageKey + ".srt", ["ContentType"] = CaptionsContentType, ["DurationSeconds"] = asset.DurationSeconds }
            : new JsonObject { ["StorageKey"] = asset.StorageKey, ["ContentType"] = asset.ContentType, ["DurationSeconds"] = asset.DurationSeconds };
        // Read from the track: no provider, so no key and no model. Heard: the transcription feature's stamp (2026-10-07, Synion.Docs#1).
        data.Remove(ModelProviderKeysField); data.Remove(ModelField);
        if (!written && await StampKeysAndModelAsync(data, tenantId, reader, settings, FeatureModels.Transcription) is { } noKeys) return noKeys;
        ce.Data = data;
        return null;
    }

    [System.Text.RegularExpressions.GeneratedRegex("^[A-Za-z]{2,3}(-[A-Za-z0-9]{2,8})*$")]
    private static partial System.Text.RegularExpressions.Regex LanguageTag();

    /// <summary>A walkthrough module's stable key: the slug shape an asset's key has, so a re-recorded step substitutes by name.</summary>
    [System.Text.RegularExpressions.GeneratedRegex("^[a-z0-9][a-z0-9-]{1,39}$")]
    private static partial System.Text.RegularExpressions.Regex ModuleKeyPattern();

    /// <summary>
    /// THE MODULE RULES, once every scene is read (2026-09-22): one Explanation and one Action per key, the Action straight after
    /// its Explanation and cut from the same recording, and no half module. Said in words with the scene numbers, because a pair
    /// that does not hold is a script the agent must fix, not a render that quietly comes out wrong.
    /// </summary>
    private static string? ModuleRefusal(JsonArray scenes)
    {
        var halves = new List<(int Scene, string Role, string Module, string? Source, int InMs)>();
        for (var i = 0; i < scenes.Count; i++)
        {
            if (scenes[i] is not JsonObject s) continue;
            var role = Text(s["Role"])?.Trim().ToLowerInvariant();
            if (role is not { Length: > 0 }) continue;
            halves.Add((i, role, Text(s["Module"])?.Trim().ToLowerInvariant() ?? string.Empty, Text(s["CaptureId"]), Whole(s["InMs"]) ?? -1));
        }
        foreach (var g in halves.GroupBy(h => h.Module, StringComparer.Ordinal))
        {
            var ex = g.Where(h => h.Role == RoleExplanation).ToList();
            var ac = g.Where(h => h.Role == RoleAction).ToList();
            if (ex.Count > 1) return $"Module '{g.Key}' has {ex.Count} Explanations (scenes {string.Join(", ", ex.Select(h => h.Scene + 1))}): a module is ONE explanation and ONE action. Give the others their own keys.";
            if (ac.Count > 1) return $"Module '{g.Key}' has {ac.Count} Actions (scenes {string.Join(", ", ac.Select(h => h.Scene + 1))}): a module is ONE explanation and ONE action. Give the others their own keys.";
            // A module is BOTH halves or it is not a module: a lone explanation is a still frame nothing follows, and a lone
            // action is a click nobody was told about. Either one is a plain scene the caller meant to write differently.
            if (ac.Count == 0) return $"Scene {ex[0].Scene + 1} is the Explanation of module '{g.Key}', which has no Action: a module is a still frame with the words AND the click it opens. Add the action straight after it (Role \"action\", the same InMs, its own OutMs, no words), or drop Role and Module and leave it a plain scene.";
            if (ex.Count == 0) return $"Scene {ac[0].Scene + 1} is the Action of module '{g.Key}', which has no Explanation: an action is the second half of a module, and the first half carries its words. Add the explanation before it, or make this a plain scene.";
            if (ac[0].Scene != ex[0].Scene + 1) return $"Module '{g.Key}': its Action is scene {ac[0].Scene + 1} and its Explanation scene {ex[0].Scene + 1}. The action follows its explanation immediately - nothing plays between being told what to do and seeing it done.";
            if (!string.Equals(ac[0].Source, ex[0].Source, StringComparison.Ordinal)) return $"Module '{g.Key}': its Explanation and its Action are cut from different recordings. Both halves show the SAME screen - the still is the frame the action opens on.";
            // The still IS the frame the action opens on, which is what "from the same UI state" means: two in-points are two
            // different moments, and the cut would jump between them.
            if (ac[0].InMs != ex[0].InMs) return $"Module '{g.Key}': its Explanation begins at {ex[0].InMs} ms and its Action at {ac[0].InMs} ms. Both halves begin on the SAME frame - the still is the frame the action opens on - so give them the same InMs.";
        }
        return null;
    }

    /// <summary>A scene the voice reads: one whose narration is not blank. The module pattern's action clip has none and is never voiced.</summary>
    private static bool HasWords(Contracts.Model.Writing.SceneDto s) => !string.IsNullOrWhiteSpace(s.Narration);

    private static bool Same(string? a, string? b) =>
        !string.IsNullOrWhiteSpace(a) && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>set-voice-profile: the provider must be one the studio speaks through and every knob one it takes, within bounds — said by name here, because the aggregate refuses the whole profile in silence.</summary>
    private static string? CheckVoiceProfile(CloudEventRequest ce)
    {
        var data = Payload(ce);
        if (data is null) return "The payload is not a JSON object.";
        var tokens = SpeechProviders.Tokens(data["Settings"], out var shape);
        if (shape is not null) return shape;
        return SpeechProviders.Refusal(Text(data["Provider"])?.Trim().ToLowerInvariant(), tokens);
    }

    private static async Task<string?> EnrichNarrationAsync(CloudEventRequest ce, string tenantId, IDataReader reader, AppSettings? settings)
    {
        var data = Payload(ce);
        if (data is null) return "The payload is not a JSON object.";
        var projectId = Text(data["ProjectId"])?.Trim().ToLowerInvariant();
        var scriptId = Text(data["ScriptId"])?.Trim().ToLowerInvariant();
        if (projectId is null || scriptId is null) return "ProjectId and ScriptId are required.";
        var takeVoice = Text(data["Voice"])?.Trim().ToLowerInvariant();
        var takeProfile = Text(data["Profile"])?.Trim().ToLowerInvariant();
        var productionId = Text(data["ProductionId"])?.Trim().ToLowerInvariant();
        // The take's own Synion voice is a fact this edge already holds: answer it before reading any store, so an agent is told which
        // voices exist without first having to hold a script that is ready. (With a profile the name is a label, resolved per scene below.)
        if (string.IsNullOrEmpty(takeProfile) && !string.IsNullOrEmpty(takeVoice) && !Voices.Offers(settings?.Voices, takeVoice)) return Voices.Unknown(settings?.Voices, takeVoice);
        data.Remove("VoiceProfile");   // always ours: a caller never puts provider settings on the wire
        // The account is read ONCE here: for the voice hierarchy (profiles, the default) and for the provider keys alike.
        var (okAccount, account) = await reader.TryGetUserProfileAsync(tenantId);
        if (!okAccount) return "The account store could not be read; try again.";
        ProductionDto? production = null;
        if (!string.IsNullOrEmpty(productionId))
        {
            var (okProduction, p) = await reader.TryGetProductionAsync(tenantId, productionId);
            if (!okProduction) return "The production store could not be read; try again.";
            if (p is null || !string.Equals(p.ProjectId, projectId, StringComparison.OrdinalIgnoreCase)) return $"No production '{productionId}' in project '{projectId}' for this tenant: ProductionId is the production this take is for (list-productions), or leave it out.";
            production = p;
        }
        var (ok, script) = await reader.TryGetScriptAsync(tenantId, scriptId);
        if (!ok) return "The script store could not be read; try again.";
        if (script is null) return $"No script '{scriptId}' for this tenant.";
        if (!string.Equals(script.ProjectId, projectId, StringComparison.OrdinalIgnoreCase)) return "The script belongs to another project.";
        if (!string.Equals(script.Status, "ready", StringComparison.OrdinalIgnoreCase)) return "The script is not ready yet (or failed): the voice needs finished words.";
        if (script.Scenes.Count == 0) return "The script has no scenes to voice.";

        // THE VOICE HIERARCHY (owner, 2026-09-22): scene > take > production > account > the studio's — resolved per scene, refused by level.
        var resolved = new Dictionary<int, ResolvedVoice>();
        foreach (var scene in script.Scenes.Where(c => !string.IsNullOrWhiteSpace(c.Narration)).OrderBy(c => c.Index))
        {
            var r = VoiceResolver.Resolve(scene, takeProfile, takeVoice, production, account);
            if (VoiceResolver.Refusal(scene.Index, r, account, settings) is { } why) return why;
            resolved[scene.Index] = r;
        }
        // The take's own profile, whole, as slice B stamped it (the Generator's default for a scene that says nothing finer).
        if (!string.IsNullOrEmpty(takeProfile) && account?.VoiceProfiles.GetValueOrDefault(takeProfile) is { } takeProfileDto)
            data["VoiceProfile"] = ProfileJson(takeProfileDto);

        // Spend nothing twice: every worded scene gets its audio identity — of the voice IT speaks with — and the
        // ones the project already has READY under that identity get the copy to make. ALWAYS ours.
        // The model the account runs the voice on (2026-10-07, Synion.Docs#1): part of each scene's identity, and stamped as Model.
        var voiceFeature = FeatureCatalogue.Find(settings, FeatureModels.Voice);
        var speechModel = voiceFeature is null ? null : FeatureModels.Effective(voiceFeature, account).Model;
        var (planned, plan) = await NarrationPlanner.PlanAsync(tenantId, script, c => resolved[c.Index], reader, settings, speechModel);
        if (!planned) return "The asset store could not be read; try again.";
        var byIndex = plan.ToDictionary(p => p.Index);
        data["Script"] = new JsonObject
        {
            ["Language"] = string.IsNullOrWhiteSpace(script.Language) ? "en" : script.Language,
            ["Tone"] = string.IsNullOrWhiteSpace(script.Tone) ? null : script.Tone,
            ["Scenes"] = new JsonArray(script.Scenes.OrderBy(c => c.Index).Select(c =>
            {
                var scene = new JsonObject { ["Index"] = c.Index, ["Narration"] = c.Narration };
                if (byIndex.TryGetValue(c.Index, out var p))
                {
                    scene["AudioHash"] = p.AudioHash;
                    if (p.Reuse is { } r) scene["Reuse"] = new JsonObject { ["AssetId"] = r.Id, ["StorageKey"] = r.StorageKey, ["ContentType"] = r.ContentType, ["Bytes"] = r.Bytes, ["DurationMs"] = r.Narration!.DurationMs };
                    // The voice this scene speaks with, resolved: a profile whole, or a Synion name — the Generator asks no level of it.
                    if (p.Voice.Profile is { } vp) scene["VoiceProfile"] = ProfileJson(vp); else scene["Voice"] = p.Voice.Voice;
                }
                return (JsonNode)scene;
            }).ToArray())
        };
        StampFeature(data, account, voiceFeature);
        ce.Data = data;
        return null;
    }

    /// <summary>
    /// ONE SENTENCE IN ONE VOICE (2026-09-22). The same resolution a take gets, with the command's own
    /// Profile/Voice as the finest grain that says anything, and the same identity, so the sentence heard here is COPIED rather than
    /// bought if the script later speaks it. The one difference from a take: a DRAFT profile is allowed, because hearing a draft is
    /// how a person decides to approve it.
    /// </summary>
    private static async Task<string?> EnrichPreviewAsync(CloudEventRequest ce, string tenantId, IDataReader reader, AppSettings? settings)
    {
        var data = Payload(ce);
        if (data is null) return "The payload is not a JSON object.";
        var projectId = Text(data["ProjectId"])?.Trim().ToLowerInvariant();
        if (projectId is null) return "ProjectId is required: a preview belongs to a project, and its audio is kept there.";
        if (NotText(data, ["Text", "Language", "Tone", "Voice", "Profile"]) is { } notText) return notText;
        var text = Text(data["Text"])?.Trim();
        if (string.IsNullOrWhiteSpace(text)) return "Text is required: the sentence to hear.";
        if (text.Length > PreviewMaxLength) return $"That Text is {text.Length} characters: a preview is ONE sentence (up to {PreviewMaxLength}) — narrate-script is how a whole script is spoken.";
        var askedVoice = Text(data["Voice"])?.Trim().ToLowerInvariant();
        var askedProfile = Text(data["Profile"])?.Trim().ToLowerInvariant();
        if (!string.IsNullOrEmpty(askedVoice) && !string.IsNullOrEmpty(askedProfile)) return "Say ONE of Voice (a Sudio voice name) or Profile (one of the organisation's voice profiles): both at once says two things at the same level.";
        if (string.IsNullOrEmpty(askedProfile) && !string.IsNullOrEmpty(askedVoice) && !Voices.Offers(settings?.Voices, askedVoice)) return Voices.Unknown(settings?.Voices, askedVoice);
        data.Remove("VoiceProfile"); data.Remove("AudioHash"); data.Remove("Reuse");   // always ours

        var (okProject, project) = await reader.TryGetProjectAsync(tenantId, projectId);
        if (!okProject) return "The project store could not be read; try again.";
        if (project is null) return $"No project '{projectId}' for this tenant: list-projects shows yours.";
        if (string.Equals(project.Status, "archived", StringComparison.OrdinalIgnoreCase)) return "That project is archived: start-project (or unarchive it) before asking for a voice.";
        var (okAccount, account) = await reader.TryGetUserProfileAsync(tenantId);
        if (!okAccount) return "The account store could not be read; try again.";

        // The hierarchy, with the command's own say as the finest grain: preview > account's default > the studio's. A DRAFT
        // profile is allowed HERE and nowhere else — hearing it is how the person decides whether to approve it.
        var voice = VoiceResolver.Resolve(new Contracts.Model.Writing.SceneDto(), askedProfile, askedVoice, null, account);
        if (VoiceResolver.Refuse(0, voice, account, settings, allowDraft: true) is { } refusal) return refusal.Message;

        var language = Text(data["Language"])?.Trim().ToLowerInvariant() is { Length: > 0 } l ? l : "en";
        var tone = Text(data["Tone"])?.Trim();
        var voiceFeature = FeatureCatalogue.Find(settings, FeatureModels.Voice);
        var speechModel = voiceFeature is null ? null : FeatureModels.Effective(voiceFeature, account).Model;
        var hash = voice.Profile is { } p ? AudioIdentity.ForProfile(p, language, text, speechModel) : AudioIdentity.ForSynionVoice(voice.Voice ?? "neutral", language, tone, text, speechModel);
        var (okHeard, heard) = await reader.TryGetNarrationsByHashAsync(tenantId, [hash]);
        if (!okHeard) return "The asset store could not be read; try again.";
        // The same speech the tenant already holds, and can actually copy: bytes, a key, a measured length.
        var copy = heard.Where(a => !string.IsNullOrWhiteSpace(a.StorageKey) && a.Bytes > 0 && a.Narration is { DurationMs: > 0 }).OrderByDescending(a => a.CreatedAt).FirstOrDefault();

        data["Text"] = text;
        data["Language"] = language;
        if (string.IsNullOrWhiteSpace(tone)) data.Remove("Tone"); else data["Tone"] = tone;
        if (voice.IsProfile) { data["Profile"] = voice.ProfileKey; data.Remove("Voice"); if (voice.Profile is { } vp) data["VoiceProfile"] = ProfileJson(vp); }
        else { data["Voice"] = voice.Voice; data.Remove("Profile"); }
        data["AudioHash"] = hash;
        if (copy is { } r) data["Reuse"] = new JsonObject { ["AssetId"] = r.Id, ["StorageKey"] = r.StorageKey, ["ContentType"] = r.ContentType, ["Bytes"] = r.Bytes, ["DurationMs"] = r.Narration!.DurationMs };
        StampFeature(data, account, voiceFeature);
        ce.Data = data;
        return null;
    }

    private static JsonObject ProfileJson(Contracts.Model.Accounting.VoiceProfileDto profile) => new()
    {
        ["Key"] = profile.Key, ["Name"] = profile.Name, ["Provider"] = SpeechProviders.Find(profile.Provider)?.Id ?? profile.Provider, ["VoiceId"] = profile.VoiceId, ["ModelId"] = profile.ModelId, ["OutputFormat"] = profile.OutputFormat,
        ["Settings"] = new JsonObject(profile.Settings.Select(kv => KeyValuePair.Create<string, JsonNode?>(kv.Key, JsonValue.Create(kv.Value))))
    };
}
