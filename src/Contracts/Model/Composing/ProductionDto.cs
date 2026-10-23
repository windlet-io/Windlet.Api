namespace Contracts.Model.Composing;

/// <summary>
/// The production read model (docType Production): ONE VIDEO inside a project (the platform), one document per production
/// (id = the agent-minted CorrelationId of start-production) in the tenant's platform index. It carries the composition the
/// render is cut from; the assets it names live in the PROJECT's library. Written by Synion.Synchroniser from Synion.Composer's
/// `Producing` stream; this API family only reads it.
/// </summary>
/// <summary>One card of a production's cut: which clip, and the junction it is spliced into.</summary>
/// <summary>One supporting asset of a production and the role the render gives it (attach-asset, 2026-09-18): the watermark the first.</summary>
public class AttachmentDto
{
    public string Role { get; set; } = string.Empty;
    public string AssetId { get; set; } = string.Empty;
    public string Corner { get; set; } = string.Empty;
    public double Scale { get; set; }
    public double Opacity { get; set; }
}

public class PlacedCardDto
{
    public string AssetId { get; set; } = string.Empty;
    /// <summary>start | end | before-scene | after-scene.</summary>
    public string At { get; set; } = string.Empty;
    public int? SceneIndex { get; set; }
    /// <summary>The opening card carries the voice (2026-09-17): the first sentence starts under it. False on every card placed before that.</summary>
    public bool VoiceFromStart { get; set; }
}

/// <summary>One steering moment of a production's brief.</summary>
public class BriefDecisionDto
{
    public DateTime At { get; set; }
    public string Text { get; set; } = string.Empty;
}

/// <summary>
/// A production's brief (record-brief, 2026-09-16): the person's request in their words, the agent's recap as it stands,
/// and the steering decisions. Every text is DATA written by an agent: quoted on the pages, never interpreted.
/// </summary>
public class BriefDto
{
    public string Request { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
    public DateTime RecordedAt { get; set; }
    public List<BriefDecisionDto> Decisions { get; set; } = [];
    /// <summary>The video's target length in seconds (BriefRecordedV2, Sudio.Docs#127); null when none was asked.</summary>
    public int? TargetSeconds { get; set; }
}

/// <summary>A scene's own transition (set-transitions Scenes): the one it arrives on, and for how long; DurationMs 0 on a cut.</summary>
public class SceneTransitionDto
{
    public int Index { get; set; }
    public string Transition { get; set; } = string.Empty;
    public int DurationMs { get; set; }
}

/// <summary>A scene's own motion (set-motion Scenes): "none" holds that picture still whatever the production says.</summary>
public class SceneMotionDto
{
    public int Index { get; set; }
    public string Motion { get; set; } = string.Empty;
}

public class ProductionDto
{
    public string Id { get; set; } = string.Empty;
    public string DocType { get; set; } = "Production";
    /// <summary>The stream the document is folded from. A video made before productions existed (2026-09-09) is folded from its PROJECT's stream under an id the projector derives: then this is the project id, not the production id.</summary>
    public string? CorrelationId { get; set; }
    /// <summary>True for the project's own video from before productions: commands about it go to the project (the edge says so).</summary>
    public bool IsLegacy => !string.IsNullOrWhiteSpace(CorrelationId) && !string.Equals(CorrelationId, Id, StringComparison.OrdinalIgnoreCase);
    public string TenantId { get; set; } = string.Empty;
    public string ProjectId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Purpose { get; set; } = "other";
    /// <summary>draft while composed | rendered once a READY render exists | archived (archive-production, or the project's archive closes it).</summary>
    public string Status { get; set; } = "draft";
    public DateTime StartedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public DateTime? ArchivedAt { get; set; }
    public string? FootageAssetId { get; set; }
    /// <summary>When the footage was last chosen (2026-10-22, Sudio.Docs#140); null on productions folded before.</summary>
    public DateTime? FootageChosenAt { get; set; }
    public string? MusicAssetId { get; set; }
    public string Preset { get; set; } = "clean";
    /// <summary>The production's own voice (2026-09-22, choose-voice): a profile's key, or a Synion voice name; both null = not said (the account's default, then the studio's).</summary>
    public string? VoiceProfile { get; set; }
    public string? Voice { get; set; }
    /// <summary>The script whose scenes cut the render (choose-script) and the narration take that voices it (choose-narration): plain uuids or null.</summary>
    public string? ScriptId { get; set; }
    public string? NarrationId { get; set; }
    /// <summary>The card clip (asset://clip/...) that opens the render (choose-intro), or null.</summary>
    public string? IntroAssetId { get; set; }
    /// <summary>The film whose clips the cut keeps (choose-clips, 2026-10-08) and those clips' indexes, as flat JSON; both null = never chosen.</summary>
    public string? CutFilmId { get; set; }
    public string? CutClipsJson { get; set; }
    private List<int>? _cutClips;
    /// <summary>The parsed choice; empty when none was made (every clip of the newest film).</summary>
    public IReadOnlyList<int> CutClips { get => _cutClips ??= Flat.Parse<List<int>>(CutClipsJson) ?? []; set => _cutClips = value.ToList(); }
    /// <summary>Every card this video carries and where (place-card, 2026-09-11), in playing order, as flat JSON.</summary>
    public string? PlacementsJson { get; set; }
    private List<PlacedCardDto>? _placements;
    /// <summary>The parsed placements; empty when the cut carries no cards.</summary>
    public IReadOnlyList<PlacedCardDto> Placements { get => _placements ??= Flat.Parse<List<PlacedCardDto>>(PlacementsJson) ?? []; set => _placements = value.ToList(); }
    /// <summary>The supporting assets in a named role (attach-asset, 2026-09-18), one per role, as flat JSON.</summary>
    public string? AttachmentsJson { get; set; }
    private List<AttachmentDto>? _attachments;
    /// <summary>The parsed attachments; empty when the production has none.</summary>
    public IReadOnlyList<AttachmentDto> Attachments { get => _attachments ??= Flat.Parse<List<AttachmentDto>>(AttachmentsJson) ?? []; set => _attachments = value.ToList(); }
    /// <summary>True when the composition changed after the newest ready render, so that render is a cut of something else (2026-09-11).</summary>
    public bool RendersStale { get; set; }
    /// <summary>The revision of what a render of this production would be cut from (2026-09-25): moved on by every composition change and every revise-scene of its chosen script. A render records the one it was cut from. Null on a document projected before revisions.</summary>
    public int? Revision { get; set; }
    /// <summary>What the render draws OVER the footage (set-overlays, 2026-09-11): the scene's words, and a mark on the element its emphasisStep clicked.</summary>
    public bool Captions { get; set; }
    public bool Emphasis { get; set; }
    /// <summary>
    /// How scenes are joined (set-transitions, 2026-10-16, Sudio.Docs#120): the production's transition and its length, null = never set
    /// (the cut's own short crossfade), and each scene's own, by index, as flat JSON: the transition a scene ARRIVES on.
    /// </summary>
    public string? Transition { get; set; }
    public int? TransitionMs { get; set; }
    public string? SceneTransitionsJson { get; set; }
    private List<SceneTransitionDto>? _sceneTransitions;
    public IReadOnlyList<SceneTransitionDto> SceneTransitions { get => _sceneTransitions ??= Flat.Parse<List<SceneTransitionDto>>(SceneTransitionsJson) ?? []; set => _sceneTransitions = value.ToList(); }
    /// <summary>How a picture moves while it is held (set-motion, 2026-10-16): the production's, null = never set (it stays still), and each scene's own.</summary>
    public string? Motion { get; set; }
    public string? SceneMotionsJson { get; set; }
    private List<SceneMotionDto>? _sceneMotions;
    public IReadOnlyList<SceneMotionDto> SceneMotions { get => _sceneMotions ??= Flat.Parse<List<SceneMotionDto>>(SceneMotionsJson) ?? []; set => _sceneMotions = value.ToList(); }
    /// <summary>The brief (record-brief, 2026-09-16) as flat JSON; null until recorded — and the edge refuses a render until it is.</summary>
    public string? BriefJson { get; set; }
    private BriefDto? _brief;
    /// <summary>The parsed brief, or null when none was recorded (or the JSON does not parse).</summary>
    public BriefDto? Brief { get => _brief ??= Flat.Parse<BriefDto>(BriefJson); set => _brief = value; }
    /// <summary>The production this one varies (start-production.BasedOn, 2026-09-16), or null.</summary>
    public string? BasedOn { get; set; }
    /// <summary>What the video varies (start-production.Variant, 2026-09-18): the language of its words, the audience, the client. Null = not said.</summary>
    public string? Language { get; set; }
    public string? Audience { get; set; }
    public string? Client { get; set; }
}
