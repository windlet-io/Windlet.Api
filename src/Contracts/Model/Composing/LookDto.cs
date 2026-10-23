namespace Contracts.Model.Composing;

/// <summary>
/// A LOOK OF A PLATFORM'S OWN (design-look, 2026-09-12): a design system written for one project from a brief and
/// proved by the engine before any card may be set in it. Read model as Synion.Synchroniser projects it (DocType
/// Look, id = the look id, in the tenant's platform partition).
///
/// The studio's four looks are NOT documents — they are folders in the Designer's image, and list-looks serves them
/// from a static catalogue. These are the extra ones, so the two live side by side in that answer: an agent picks a
/// studio look by name and one of these by id, and design-card takes either.
/// </summary>
public class LookDto
{
    public string Id { get; set; } = string.Empty;
    public string DocType { get; set; } = "Look";
    public string TenantId { get; set; } = string.Empty;
    public string? ProjectId { get; set; }
    /// <summary>What the agent called it ("paper", "terminal"): a label for people, never an address — design-card names the id.</summary>
    public string? Name { get; set; }
    /// <summary>pending | ready | failed</summary>
    public string Status { get; set; } = "pending";
    /// <summary>The brand colour the look declares as its own accent.</summary>
    public string? Accent { get; set; }
    /// <summary>Where the composition's bytes live; the proof frame is beside it (see <see cref="Look"/>.PreviewKey).</summary>
    public string StorageKey { get; set; } = string.Empty;
    public long Bytes { get; set; }
    public string? LastError { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? ReadyAt { get; set; }
    public DateTime? UpdatedAt { get; set; }

    /// <summary>FLAT read model: what the look is, as JSON; the typed view parses it.</summary>
    public string? LookJson { get; set; }
    private LookFactsDto? _look;
    /// <summary>Why the look exists and what it became: the brief, the writer's headline, its own decisions, the frame that proves it.</summary>
    public LookFactsDto? Look { get => _look ??= Flat.Parse<LookFactsDto>(LookJson); set => _look = value; }
    /// <summary>What the person waits for (Synion.Docs#83, slice C): the command's handling, as the Synchroniser folds it, FLAT. Null on one from before it.</summary>
    public string? HandlingJson { get; set; }
    private AssetHandlingDto? _handling;
    [System.Text.Json.Serialization.JsonIgnore]
    public AssetHandlingDto? Handling { get => _handling ??= Flat.Parse<AssetHandlingDto>(HandlingJson); set => _handling = value; }
}

/// <summary>What a look is beside its name: the brief it answered, what the writer says it is, and what it decides for itself.</summary>
public class LookFactsDto
{
    public string Brief { get; set; } = string.Empty;
    public string? Headline { get; set; }
    /// <summary>The decisions this look makes for itself — what design-card's Options would be overriding.</summary>
    public string? Own { get; set; }
    public string? Accent { get; set; }
    /// <summary>The look this one reshapes.</summary>
    public string? BasedOn { get; set; }
    /// <summary>Where the proof frame lies ({storageKey}.png): list-looks and get-look serve it signed.</summary>
    public string? PreviewKey { get; set; }
    public string? Model { get; set; }
}
