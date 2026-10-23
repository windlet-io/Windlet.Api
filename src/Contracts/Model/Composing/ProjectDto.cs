namespace Contracts.Model.Composing;

/// <summary>The project read model (docType Project): the PLATFORM an agent makes videos about, one document per project (id = the agent-minted CorrelationId) in the tenant's platform index. It carries the brand kit (set-brand); the videos are productions (<see cref="ProductionDto"/>), the assets its library. Written by Synion.Synchroniser from Synion.Composer's events; this API family only reads it.</summary>
public class ProjectDto
{
    public string Id { get; set; } = string.Empty;
    public string DocType { get; set; } = "Project";
    public string TenantId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Purpose { get; set; } = "other";
    /// <summary>active | archived. Documents written before 2026-09-09 read "draft": the readers treat it as active.</summary>
    public string Status { get; set; } = "active";
    public bool IsActive => Status is "active" or "draft";
    public DateTime StartedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public DateTime? ArchivedAt { get; set; }
    // The brand kit (set-brand): what every production of the platform shares. Null = not set.
    public string? BaseUrl { get; set; }
    public string? Accent { get; set; }
    public string? LogoAssetId { get; set; }
    public string? Tagline { get; set; }
    public string? Address { get; set; }
    public string? Telephone { get; set; }
    public string? Email { get; set; }
    // A project made before productions existed (2026-09-09) shows its one video as a production of its own: the Synchroniser
    // projects it under a UUID derived from the project id, so nothing here tells an old project from a new one.
}

/// <summary>The asset read model (docType Asset), one document per asset (id = asset://kind/uuid) in {tenantId}-{AssetsIndex}. Written by whichever component produced the asset.</summary>
public class AssetDto
{
    /// <summary>Who started it (Synion.Docs#98): the process manager names them on every step it takes for it, even after a restart.</summary>
    public string? SenderId { get; set; }
    public string? SenderKind { get; set; }
    public string Id { get; set; } = string.Empty;
    public string DocType { get; set; } = "Asset";
    /// <summary>
    /// The stream the asset was folded from. On a FRAME kept from a recording this is its capture's uuid, which is the
    /// only link back to the recording it belongs to — and so the only way to judge whether the frame is still wanted.
    /// </summary>
    public string? CorrelationId { get; set; }
    public string TenantId { get; set; } = string.Empty;
    public string? ProjectId { get; set; }
    /// <summary>Renders: the production the render is of (null on renders made before productions existed).</summary>
    public string? ProductionId { get; set; }
    /// <summary>
    /// Captures (2026-10-22, Sudio.Docs#140): the production the recording was asked for, or null. The capture stays the project's library.
    /// Rehearsals (Sudio.Docs#51): the production whose storyboard is drawn from the rehearsal (<see cref="Board"/>).
    /// </summary>
    public string? ForProductionId { get; set; }
    /// <summary>Rehearsals (Sudio.Docs#51): FLAT read model, the board to draw from the walk once it is rehearsed, as the agent wrote it. Null on a rehearsal that only looks at pages.</summary>
    public string? BoardJson { get; set; }
    private AssetBoardDto? _board;
    [System.Text.Json.Serialization.JsonIgnore]
    public AssetBoardDto? Board { get => _board ??= Flat.Parse<AssetBoardDto>(BoardJson); set => _board = value; }
    /// <summary>Storyboards (Sudio.Docs#92): when the person wanted the film of the board; the film lane carries it on for a day from then. Null = not wanted.</summary>
    public DateTime? FilmWantedAt { get; set; }
    public string Kind { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;
    /// <summary>pending | ready | failed</summary>
    public string Status { get; set; } = "pending";
    public string? ContentType { get; set; }
    public long Bytes { get; set; }
    public string StorageKey { get; set; } = string.Empty;
    /// <summary>The one-shot signed PUT URL — present only while pending and unexpired; NEVER served once ready.</summary>
    public string? UploadUrl { get; set; }
    public DateTime? UploadUrlExpiresAt { get; set; }
    public string? SourceUrl { get; set; }
    public int? DurationSeconds { get; set; }
    public int? Width { get; set; }
    public int? Height { get; set; }
    /// <summary>Uploads and imports (2026-09-18): whether the bytes carry an audio stream, measured by the Composer when they landed. Null = not measured (an older asset, a file, a header the prober could not read).</summary>
    public bool? HasAudio { get; set; }
    /// <summary>Captures: the newest READY proof sheet of this recording's marks (proof-marks, 2026-09-18) — an image asset made from it. Null until one is made.</summary>
    public string? ProofAssetId { get; set; }
    /// <summary>Uploaded recordings that brought their own recorder's steps (2026-09-18, #9): how many fell past the measured end and were dropped when the bytes landed. Null = none dropped, or no steps were brought.</summary>
    public int? StepsDropped { get; set; }
    /// <summary>What the asset is to the people who use it (describe-asset, 2026-09-18): a name, tags to find it by, the language of its words, the audience, and the stable module key unique within the project. Null = never described.</summary>
    public string? Name { get; set; }
    public string[]? Tags { get; set; }
    public string? Language { get; set; }
    public string? Audience { get; set; }
    /// <summary>What it shows or is for, in the person's words (describe-asset, 2026-10-16).</summary>
    public string? Description { get; set; }
    public string? ModuleKey { get; set; }

    /// <summary>Cards (kind clip): the look the card was set in — also inside <see cref="Card"/>.</summary>
    public string? Look { get; set; }
    /// <summary>FLAT read model: the card's whole recipe as JSON; the typed view parses it.</summary>
    public string? CardJson { get; set; }
    /// <summary>Renders: the size of the subtitle track stored beside the video under {storageKey}.srt; 0 or null = the cut had no words (2026-09-11).</summary>
    public long? CaptionsBytes { get; set; }
    /// <summary>Renders: the key of the still a video link's preview and the players show (PosterMadeV1, 2026-10-01); null until one is made.</summary>
    public string? PosterStorageKey { get; set; }
    /// <summary>Renders: the moment the poster shows, in milliseconds (1 s when made, the person's when chosen with choose-poster, 2026-10-16).</summary>
    public int? PosterAtMs { get; set; }
    private CardDto? _card;
    /// <summary>
    /// Cards (kind clip): what the card was MADE FROM (look and words). A rendered card is otherwise a black box —
    /// an agent could not tell two cards apart, offer the choice, or vary one field (2026-09-11).
    /// </summary>
    public CardDto? Card { get => _card ??= Flat.Parse<CardDto>(CardJson); set => _card = value; }
    public string? LastError { get; set; }
    /// <summary>Set by the janitor once the bytes are gone (after ExpiresAt): the asset stays listed, no downloadUrl is minted for it.</summary>
    public DateTime? PurgedAt { get; set; }
    /// <summary>Renders: the video host's id and page once the render was published (publish-to-youtube).</summary>
    public string? ExternalId { get; set; }
    public string? ExternalUrl { get; set; }
    /// <summary>Transcripts (kind transcript, 2026-09-16): the asset whose words these are — its parent. The transcript goes when the parent goes (Derived on the purge).</summary>
    public string? SourceAssetId { get; set; }
    /// <summary>Assets of kind file (2026-09-16): the name the person gave the sample — shown in the recorded site's chooser, and the name a download is saved under.</summary>
    public string? FileName { get; set; }
    /// <summary>FLAT read model: the transcript's facts as JSON (language, durationMs, segments, characters — never the words, which are the download).</summary>
    public string? TranscriptJson { get; set; }
    private AssetTranscriptDto? _transcript;
    [System.Text.Json.Serialization.JsonIgnore]
    public AssetTranscriptDto? Transcript { get => _transcript ??= Flat.Parse<AssetTranscriptDto>(TranscriptJson); set => _transcript = value; }
    /// <summary>
    /// Storyboards (kind storyboard, 2026-10-04): FLAT read model — the board's facts as JSON (title, provider, model, style,
    /// supervised, drawn, failed, and every panel with its words, state, storage key and measured size). The asset has no
    /// storage key of its own: its pictures are stored panel by panel, and the typed view says where.
    /// </summary>
    public string? StoryboardJson { get; set; }
    /// <summary>A storyboard that drew no panel (2026-10-09): a change of words, a move or a removal, every picture copied; null otherwise.</summary>
    public bool? DrawsNothing { get; set; }
    private AssetStoryboardDto? _storyboard;
    [System.Text.Json.Serialization.JsonIgnore]
    public AssetStoryboardDto? Storyboard { get => _storyboard ??= Flat.Parse<AssetStoryboardDto>(StoryboardJson); set => _storyboard = value; }
    /// <summary>
    /// What the person waits for (2026-10-08, Synion.Docs#83): FLAT read model — the handling of the command that made the asset, as JSON:
    /// its steps in order, when a check last read it still going, and how long the rest is likely to take. Null on an asset from before it.
    /// </summary>
    public string? HandlingJson { get; set; }
    /// <summary>A production's film (2026-10-08, Synion.Docs#60), as the Synchroniser folds it: its clips in order. Null on every other kind.</summary>
    public string? FilmJson { get; set; }
    private AssetFilmDto? _film;
    [System.Text.Json.Serialization.JsonIgnore]
    public AssetFilmDto? Film { get => _film ??= Flat.Parse<AssetFilmDto>(FilmJson); set => _film = value; }
    private AssetHandlingDto? _handling;
    [System.Text.Json.Serialization.JsonIgnore]
    public AssetHandlingDto? Handling { get => _handling ??= Flat.Parse<AssetHandlingDto>(HandlingJson); set => _handling = value; }
    /// <summary>
    /// The read model is FLAT (the Synchroniser's rule: no nested objects in an Elasticsearch document): a capture's steps and a
    /// narration's facts are stored as JSON strings. The typed views below parse them once; the setters exist for tests and for
    /// documents written before the rule, which carried the objects inline.
    /// </summary>
    public string? StepsJson { get; set; }
    public string? NarrationJson { get; set; }

    private List<AssetStepDto>? _steps;
    private AssetNarrationDto? _narration;
    /// <summary>Captures recorded by Synion.Capturer: the script, and once ready each step's time (atMs) and element box. A rehearsal (kind rehearsal, 2026-10-04) keeps the same steps with no video.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public List<AssetStepDto>? Steps { get => _steps ??= Flat.Parse<List<AssetStepDto>>(StepsJson); set => _steps = value; }
    /// <summary>Narrations produced by Synion.Generator: which script and scene, the words spoken, the exact length.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public AssetNarrationDto? Narration { get => _narration ??= Flat.Parse<AssetNarrationDto>(NarrationJson); set => _narration = value; }
    /// <summary>Narrations: the audio's identity hash, FLAT so a take can look for the same speech already made (2026-09-22).</summary>
    public string? AudioHash { get; set; }
    /// <summary>
    /// Narrations: this one is a VOICE PREVIEW (2026-09-22, preview-voice) — one sentence asked of a voice before a script was
    /// bought, belonging to no script. A narration in every other way, so a take that speaks those words copies it.
    /// </summary>
    public bool? Preview { get; set; }
    /// <summary>Renders (Synion.Renderer): the script and narration take the cut was made from, and how many scenes; null for a silent whole-footage render.</summary>
    public string? ScriptId { get; set; }
    public string? NarrationId { get; set; }
    public int? SceneCount { get; set; }
    /// <summary>Renders: what the cut was cut from: the capture, or since 2026-10-08 the film (asset://film/{id}) of a film's cut.</summary>
    public string? FootageAssetId { get; set; }
    /// <summary>Renders: the production's revision the cut was made from (2026-09-25); null on a render requested before revisions, or one brought in as-is.</summary>
    public int? Revision { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? ReadyAt { get; set; }
    public DateTime? ExpiresAt { get; set; }
}

/// <summary>The recipe behind a rendered intro card: design-card's own inputs, served back so they can be varied.</summary>
public class CardDto
{
    public string Look { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string? Subtitle { get; set; }
    public string? Kicker { get; set; }
    public string? Brand { get; set; }
    public string? Accent { get; set; }
    public string? LogoAssetId { get; set; }
    /// <summary>What the card adjusted away from the look's own decisions; null when it adjusted nothing (2026-09-11).</summary>
    public CardOptionsDto? Options { get; set; }
}

/// <summary>
/// The adjustments one card was made with. Only what was OVERRIDDEN is here — a null field means the look's own
/// decision stood. That distinction is the point: BasedOn copies what was chosen and leaves the rest to the look,
/// so a variation never freezes a default it never meant to pick.
/// </summary>
public class CardOptionsDto
{
    public string? LogoPosition { get; set; }
    public double? LogoScale { get; set; }
    public string? TextAlign { get; set; }
    public double? TextScale { get; set; }
    public int? DurationSeconds { get; set; }
}

/// <summary>The board a rehearsal is for (Sudio.Docs#51): its title, style, cast, the person's request, and per step (1 = the first) its panel's words.</summary>
public class AssetBoardDto
{
    public string Title { get; set; } = string.Empty;
    public AssetBoardStyleDto? Style { get; set; }
    public string? Cast { get; set; }
    public string? Request { get; set; }
    public List<AssetBoardPanelDto> Panels { get; set; } = [];
}

public class AssetBoardStyleDto
{
    public string? Preset { get; set; }
    public string? Directions { get; set; }
    public List<string>? SampleAssetIds { get; set; }
}

public class AssetBoardPanelDto
{
    public int Step { get; set; }
    public string? Words { get; set; }
    public string? Camera { get; set; }
}

public class AssetStepDto
{
    public int Index { get; set; }
    public string Kind { get; set; } = string.Empty;
    public string? Text { get; set; }
    public string? Label { get; set; }
    public string? Url { get; set; }
    public int? AtMs { get; set; }
    public AssetBoxDto? Box { get; set; }
    public string? PageTitle { get; set; }
    public string? PageUrl { get; set; }
    public List<string>? Headings { get; set; }
    /// <summary>The texts of the links and buttons visible on the page after the step, as a click step would name them (2026-10-04). Null on a step taken before.</summary>
    public List<string>? Clickable { get; set; }
    public string? FrameAssetId { get; set; }
    /// <summary>upload steps (2026-09-16): the library file the studio handed to the site's chooser.</summary>
    public string? FileAssetId { get; set; }
}

public class AssetNarrationDto
{
    public string NarrationId { get; set; } = string.Empty;
    public string ScriptId { get; set; } = string.Empty;
    public int SceneIndex { get; set; }
    public string Voice { get; set; } = string.Empty;
    public string Language { get; set; } = "en";
    public string Text { get; set; } = string.Empty;
    /// <summary>The characters converted to voice — the provider's billing unit, recorded as spent.</summary>
    public int Characters { get; set; }
    public int? DurationMs { get; set; }
    /// <summary>Who spoke (2026-09-22): the provider, the organisation's profile key, the provider's voice id and model. Null on a Synion voice from before, or when the studio's own provider spoke.</summary>
    public string? Provider { get; set; }
    public string? Profile { get; set; }
    public string? VoiceId { get; set; }
    public string? Model { get; set; }
    /// <summary>The audio's IDENTITY: one hash over provider, language, words, voice, model, format and knobs. Two scenes with the same hash are the same speech — the second is a copy, not a purchase.</summary>
    public string? AudioHash { get; set; }
    /// <summary>The characters the provider was actually asked to convert: the scene's characters, or 0 when its audio was reused. Null on takes from before (then Characters were billed).</summary>
    public int? CharactersBilled { get; set; }
    /// <summary>The narration asset this scene's audio was copied from, when it was.</summary>
    public string? ReusedFrom { get; set; }
}

/// <summary>What a transcript is, without its words: the language heard, the audio minutes spent (the billing unit), the count of timed segments and of characters.</summary>
public class AssetTranscriptDto
{
    public string Language { get; set; } = "und";
    public int? DurationMs { get; set; }
    /// <summary>What the provider heard, and was paid for (2026-10-16, Sudio.Docs#30): the silences are not sent. Null = all of it (a transcript made before); 0 = read from a track.</summary>
    public int? HeardMs { get; set; }
    public int Segments { get; set; }
    public int Characters { get; set; }
}

/// <summary>
/// What a storyboard is (kind storyboard, 2026-10-04), as Synion.Synchroniser folds it from Synion.Generator's Storyboarding
/// events: its title, who draws it, the style it is drawn in, how many panels are drawn and failed, and every panel.
/// </summary>
public class AssetStoryboardDto
{
    /// <summary>When the person approved the board as a whole, and who (the sender's id); null when not approved (Sudio.Docs#127).</summary>
    public DateTime? ApprovedAt { get; set; }
    public string? ApprovedBy { get; set; }
    public string Title { get; set; } = string.Empty;
    public string? Provider { get; set; }
    public string? Model { get; set; }
    public StoryboardStyleDto? Style { get; set; }
    /// <summary>True when the board was drawn from a description with no site to look at (design-storyboard Imagined): no panel has a frame.</summary>
    public bool Imagined { get; set; }
    /// <summary>True when the person asked for the board in the realistic preset (Synion.Docs#59): drawn in pencil, its keyframes made from it once it is ready.</summary>
    public bool KeyframesWanted { get; set; }
    /// <summary>True when the person wants the film of the board (Sudio.Docs#92): its keyframes, the film and its cut follow by themselves (the film lane).</summary>
    public bool FilmWanted { get; set; }
    /// <summary>True while the storyboard process manager (storyboard-pm) checks the panels with the provider (the provider cannot tell Synion itself); false once the design finished.</summary>
    public bool Supervised { get; set; }
    public int Drawn { get; set; }
    public int Failed { get; set; }
    public List<StoryboardPanelDto> Panels { get; set; } = [];
    /// <summary>The recurring people, described once (2026-10-05, #52); null when the design named none.</summary>
    public string? Cast { get; set; }
    /// <summary>The cast drawn once as a sheet, or the picture the person brought instead; null when none.</summary>
    public StoryboardCastSheetDto? CastSheet { get; set; }
    /// <summary>The storyboard a film's keyframes were made from (2026-10-08, derive-keyframes), by its id; null on a board designed itself.</summary>
    public string? DerivedFrom { get; set; }
}

/// <summary>A film (2026-10-08, Synion.Docs#60): shot by the studio from a ready keyframe board, one clip per keyframe.</summary>
public class AssetFilmDto
{
    public string Title { get; set; } = string.Empty;
    public string? Provider { get; set; }
    public string? Model { get; set; }
    public string? Quality { get; set; }
    /// <summary>The keyframe board the clips start from, by its storyboard id.</summary>
    public string? DerivedFrom { get; set; }
    public bool Supervised { get; set; }
    public int Shot { get; set; }
    public int Failed { get; set; }
    public List<FilmClipDto> Clips { get; set; } = [];
    /// <summary>The earlier film this one shot the missing clips of (2026-10-08); null = a film of its own.</summary>
    public string? BasedOn { get; set; }
}

/// <summary>One clip of a film: its keyframe's words, the length asked, its state, and once shot its MP4 and clip asset.</summary>
public class FilmClipDto
{
    public int Index { get; set; }
    /// <summary>Copied from the earlier film, not shot by this one (2026-10-08).</summary>
    public bool Kept { get; set; }
    public string Shows { get; set; } = string.Empty;
    public string? Words { get; set; }
    public string? Camera { get; set; }
    public double Seconds { get; set; }
    public string Status { get; set; } = "pending";
    public string? StorageKey { get; set; }
    public string? ContentType { get; set; }
    public long? Bytes { get; set; }
    public int? Width { get; set; }
    public int? Height { get; set; }
    public long? DurationMs { get; set; }
    public string? Reason { get; set; }
    public string? AssetId { get; set; }
    public bool IsReady => Status == "ready";
}

/// <summary>
/// One command's handling as the person waits for it (2026-10-08, Synion.Docs#83), as Synion.Synchroniser folds it: running until its
/// ending event, every event it raised as a step, the latest check that read it still going, and the estimate read at the latest fact
/// from the finished runs of the same command and drawer.
/// </summary>
public class AssetHandlingDto
{
    public string Command { get; set; } = string.Empty;
    /// <summary>running | completed | failed.</summary>
    public string Status { get; set; } = "running";
    public DateTime StartedAt { get; set; }
    public DateTime? EndedAt { get; set; }
    public List<HandlingStepDto> Steps { get; set; } = [];
    public HandlingStillDto? Still { get; set; }
    public HandlingEstimateDto? Estimate { get; set; }
}

public class HandlingStepDto
{
    public string Event { get; set; } = string.Empty;
    public DateTime At { get; set; }
    public int? Index { get; set; }
}

public class HandlingStillDto
{
    public string Event { get; set; } = string.Empty;
    public DateTime At { get; set; }
}

/// <summary>Read at <see cref="At"/> from <see cref="Runs"/> finished runs: the whole times' middle and longest, and what is left (null and Longer once past every run it is like).</summary>
public class HandlingEstimateDto
{
    public DateTime At { get; set; }
    public int Runs { get; set; }
    public int TypicalSeconds { get; set; }
    public int UpToSeconds { get; set; }
    public int? RemainingSeconds { get; set; }
    public bool Longer { get; set; }
}

/// <summary>
/// The cast sheet (2026-10-05, #52): pending while drawn (the panels wait for it), ready once drawn (AssetId its image asset, made from
/// the board), given when the person brought it (AssetId their image), failed with the Generator's reason (the panels followed the
/// cast's words), purged once its picture was removed.
/// </summary>
public class StoryboardCastSheetDto
{
    public string Status { get; set; } = "pending";
    public string? StorageKey { get; set; }
    public string? ContentType { get; set; }
    public long? Bytes { get; set; }
    public int? Width { get; set; }
    public int? Height { get; set; }
    public string? AssetId { get; set; }
    public string? Reason { get; set; }
    public bool HasPicture => Status is "ready" or "given" && !string.IsNullOrWhiteSpace(StorageKey);
}

/// <summary>The style a storyboard is drawn in: one of the studio's presets, the person's directions, or the number of sample images it was taken from.</summary>
public class StoryboardStyleDto
{
    public string? Preset { get; set; }
    public string? Directions { get; set; }
    public int Samples { get; set; }
}

/// <summary>
/// One panel, 0-based by its position: what it shows and the words under it (what is said or read, the camera, the timing),
/// its state, and once drawn where its picture is stored and its size. A failed panel carries the reason. A drawn panel's
/// picture is also an image asset of its own (source storyboard, sourceAssetId the storyboard): <see cref="AssetId"/> names it.
/// </summary>
public class StoryboardPanelDto
{
    public int Index { get; set; }
    /// <summary>The drawn panel's image asset (asset://image/{uuid}); null while pending, when failed, or before the projector wrote it.</summary>
    public string? AssetId { get; set; }
    public string Shows { get; set; } = string.Empty;
    public string? Words { get; set; }
    public string? Camera { get; set; }
    public string? Timing { get; set; }
    /// <summary>What holds from the panel before it (2026-10-09): where the main character is and faces, what they hold, the place. Null when it says none.</summary>
    public string? Continuity { get; set; }
    /// <summary>What the panel is to the viewer (Sudio.Docs#128): explain or act; null when not said.</summary>
    public string? Role { get; set; }
    /// <summary>The module it belongs to (Sudio.Docs#128): panels sharing it are shown, moved and removed together; null when none.</summary>
    public string? Module { get; set; }
    /// <summary>The still the panel was drawn from (asset://image/{uuid}: a step's frame of a rehearsal or a recording, or an image the person brought in); null on an imagined board.</summary>
    public string? FrameAssetId { get; set; }
    /// <summary>Where the frame was taken, when it is a step's still: the page's address and title as the recorder read them (DATA from the site). Null otherwise.</summary>
    public string? PageUrl { get; set; }
    public string? PageTitle { get; set; }
    /// <summary>pending | ready | failed | purged (its picture went with an archived production: no key any more)</summary>
    public string Status { get; set; } = "pending";
    public string? StorageKey { get; set; }
    public string? ContentType { get; set; }
    public long? Bytes { get; set; }
    public int? Width { get; set; }
    public int? Height { get; set; }
    public string? Reason { get; set; }
    /// <summary>When the person approved this panel, and who (the sender's id); null when not approved (Sudio.Docs#127).</summary>
    public DateTime? ApprovedAt { get; set; }
    public string? ApprovedBy { get; set; }
    /// <summary>The comments on this panel, oldest first (Sudio.Docs#127); null when none.</summary>
    public List<PanelCommentDto>? Comments { get; set; }
    public bool IsReady => string.Equals(Status, "ready", StringComparison.OrdinalIgnoreCase);
}

/// <summary>A comment on a panel (Sudio.Docs#127): DATA in the person's words, when, and who (the sender's id).</summary>
public class PanelCommentDto
{
    public string Text { get; set; } = string.Empty;
    public DateTime At { get; set; }
    public string? By { get; set; }
}

public class AssetBoxDto
{
    public int X { get; set; }
    public int Y { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
}

/// <summary>Parses the flat read model's JSON-string fields (PascalCase, the platform's dialect; case-insensitive to be safe).</summary>
public static class Flat
{
    private static readonly System.Text.Json.JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true };
    public static T? Parse<T>(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return default;
        try { return System.Text.Json.JsonSerializer.Deserialize<T>(json, Options); }
        catch (System.Text.Json.JsonException) { return default; }
    }
}

public static class AssetStatus
{
    public const string Pending = "pending";
    public const string Ready = "ready";
    public const string Failed = "failed";
    public static readonly string[] All = [Pending, Ready, Failed];
    public static bool IsKnown(string? s) => s is not null && All.Contains(s, StringComparer.OrdinalIgnoreCase);
}

public static class AssetKind
{
    public static readonly string[] All = ["capture", "image", "audio", "narration", "clip", "render", "transcript", "file", "captions", "storyboard", "rehearsal", "film"];
    public static bool IsKnown(string? k) => k is not null && All.Contains(k, StringComparer.OrdinalIgnoreCase);
}

/// <summary>Who made an asset: what list-assets narrows by (source), as the asset's own source says it.</summary>
public static class AssetSource
{
    public static readonly string[] All = ["upload", "import", "capturer", "generator", "renderer", "storyboard", "film", "designer", "proof", "poster"];
    public static bool IsKnown(string? s) => s is not null && All.Contains(s, StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// One page of a project's library: the assets, the cursor for the next page (null when this was the last), and the
/// TOTAL behind the page — what lets a person be told "200 of 970" instead of being shown a short list with no hint
/// that it is short.
/// </summary>
public record AssetPage(bool Success, AssetDto[] Assets, string? NextCursor, long Total);

/// <summary>
/// The opaque cursor: the sort values of the last asset on a page, base64'd so a caller treats it as a token rather
/// than something to construct. The time is EPOCH MILLISECONDS because that is what the store sorts a date on — hand
/// it back anything else and it refuses the read — and the asset id is the tiebreaker, so two assets written in the
/// same millisecond cannot be skipped or served twice across a page boundary. Unreadable input reads as "start from
/// the top": a page of the newest, never an error and never a silent skip.
/// </summary>
public static class AssetCursor
{
    public static string Write(DateTime createdAt, string id) =>
        Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(
            $"{new DateTimeOffset(DateTime.SpecifyKind(createdAt, DateTimeKind.Utc)).ToUnixTimeMilliseconds()}|{id}"));

    public static (long CreatedAtMs, string Id)? Read(string? cursor)
    {
        if (string.IsNullOrWhiteSpace(cursor)) return null;
        try
        {
            var parts = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(cursor)).Split('|', 2);
            return parts.Length == 2 && long.TryParse(parts[0], out var ms) && parts[1].Length > 0 ? (ms, parts[1]) : null;
        }
        catch (FormatException) { return null; }
    }
}

/// <summary>
/// An asset nothing points at any more: the asset itself and the word for why it is unused — the take no video
/// voices, the recording none is cut from, the card none opens on, the frames of a recording in that state. The word
/// is for the record and the janitor's log; the rule that produced it lives in one place, not in the word.
/// </summary>
public record UnusedAsset(AssetDto Asset, string Reason);
