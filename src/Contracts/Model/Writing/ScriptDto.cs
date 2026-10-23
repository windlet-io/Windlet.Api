namespace Contracts.Model.Writing;

/// <summary>The script read model (docType Script), one document per script (id = the agent-minted CorrelationId) in {tenantId}-{ScriptsIndex}. Written by Synion.ScreenWriter.</summary>
public class ScriptDto
{
    public string Id { get; set; } = string.Empty;
    public string DocType { get; set; } = "Script";
    public string TenantId { get; set; } = string.Empty;
    public string ProjectId { get; set; } = string.Empty;
    public string CaptureId { get; set; } = string.Empty;
    /// <summary>The transcript the writer read beside the steps (draft-script TranscriptAssetId, 2026-10-16, Sudio.Docs#30); null = written from steps alone.</summary>
    public string? SourceAssetId { get; set; }
    public string Intent { get; set; } = string.Empty;
    public string Language { get; set; } = "en";
    public string Tone { get; set; } = string.Empty;
    /// <summary>pending | ready | failed</summary>
    public string Status { get; set; } = "pending";
    /// <summary>FLAT read model: the scenes are stored as a JSON string; the typed view parses it (the setter serves tests and pre-rule documents).</summary>
    public string? ScenesJson { get; set; }
    private List<SceneDto>? _scenes;
    [System.Text.Json.Serialization.JsonIgnore]
    public List<SceneDto> Scenes { get => _scenes ??= Composing.Flat.Parse<List<SceneDto>>(ScenesJson) ?? []; set => _scenes = value; }
    /// <summary>The productions that ever chose this script (the projector's list, never cleared): a revise-scene moves the revision of each one still on it.</summary>
    public string? ChosenByJson { get; set; }
    private List<string>? _chosenBy;
    [System.Text.Json.Serialization.JsonIgnore]
    public List<string> ChosenBy { get => _chosenBy ??= Composing.Flat.Parse<List<string>>(ChosenByJson) ?? []; set => _chosenBy = value; }
    public string? LastError { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? ReadyAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    /// <summary>What the person waits for (Synion.Docs#83, slice C): draft-script's handling, as the Synchroniser folds it, FLAT. Null on a script from before it, or handed over finished.</summary>
    public string? HandlingJson { get; set; }
    private Composing.AssetHandlingDto? _handling;
    [System.Text.Json.Serialization.JsonIgnore]
    public Composing.AssetHandlingDto? Handling { get => _handling ??= Composing.Flat.Parse<Composing.AssetHandlingDto>(HandlingJson); set => _handling = value; }
    /// <summary>The newest voice take of this script (narrate-script, Sudio.Docs#115): its NarrationId and its handling, FLAT, apart from the writer's.</summary>
    public string? TakeId { get; set; }
    public string? TakeHandlingJson { get; set; }
    private Composing.AssetHandlingDto? _take;
    [System.Text.Json.Serialization.JsonIgnore]
    public Composing.AssetHandlingDto? TakeHandling { get => _take ??= Composing.Flat.Parse<Composing.AssetHandlingDto>(TakeHandlingJson); set => _take = value; }
}

public class SceneDto
{
    public int Index { get; set; }
    public string Title { get; set; } = string.Empty;
    public int InMs { get; set; }
    public int OutMs { get; set; }
    public string Narration { get; set; } = string.Empty;
    public int? EmphasisStep { get; set; }
    /// <summary>Every step the scene marks (2026-09-18), when it marks more than one — steps of the recording the scene is cut from; null otherwise. EmphasisStep is the first.</summary>
    public List<int>? EmphasisSteps { get; set; }
    /// <summary>The recording this scene is cut from when it is not the script's own CaptureId (2026-09-17); null = the script's capture.</summary>
    public string? CaptureId { get; set; }
    public int WordBudget { get; set; }
    /// <summary>The scene's own voice (2026-09-22): a Synion voice name, or a profile's key in Profile; null = the scene does not say.</summary>
    public string? Voice { get; set; }
    public string? Profile { get; set; }
    /// <summary>The words the render DRAWS when they differ from the words the voice READS (2026-09-22); null = the caption is the narration. Never part of the audio's identity.</summary>
    public string? Caption { get; set; }
    /// <summary>Which half of a walkthrough MODULE this scene is (2026-09-22): "explanation" (a still, the words, the highlight) | "action" (the click, silent); null = a plain scene.</summary>
    public string? Role { get; set; }
    /// <summary>The module's stable key, shared by its two halves: what a re-recorded step substitutes by and what a variant keeps.</summary>
    public string? Module { get; set; }
}
