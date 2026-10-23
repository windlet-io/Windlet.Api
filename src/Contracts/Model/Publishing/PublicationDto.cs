namespace Contracts.Model.Publishing;

/// <summary>
/// The publication read model (docType Publication): one render put on a video host, one document per publication (id = the
/// caller-minted CorrelationId of publish-to-youtube) in the tenant's platform index. Written by Synion.Synchroniser from
/// Synion.Publisher's `Publishing` stream; this API family only reads it. Carries no credential.
/// </summary>
public class PublicationDto
{
    public string Id { get; set; } = string.Empty;
    public string DocType { get; set; } = "Publication";
    public string TenantId { get; set; } = string.Empty;
    public string? ProjectId { get; set; }
    public string? ProductionId { get; set; }
    /// <summary>asset://render/{uuid}: the render published.</summary>
    public string? AssetId { get; set; }
    public string Destination { get; set; } = "youtube";
    public string? ChannelId { get; set; }
    /// <summary>The title, as DATA the caller wrote (the doc's Name).</summary>
    public string? Name { get; set; }
    public string? Description { get; set; }
    /// <summary>FLAT read model: a JSON array string; the typed view parses it.</summary>
    public string? TagsJson { get; set; }
    private List<string>? _tags;
    [System.Text.Json.Serialization.JsonIgnore]
    public List<string> Tags { get => _tags ??= Composing.Flat.Parse<List<string>>(TagsJson) ?? []; set => _tags = value; }
    public string? Privacy { get; set; }
    public string? CategoryId { get; set; }
    public DateTime? PublishAt { get; set; }
    /// <summary>pending | published | failed</summary>
    public string Status { get; set; } = "pending";
    public string? ExternalId { get; set; }
    public string? ExternalUrl { get; set; }
    public string? LastError { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public DateTime? ReadyAt { get; set; }
    /// <summary>What the person waits for (Synion.Docs#83, slice C): the command's handling, as the Synchroniser folds it, FLAT. Null on one from before it.</summary>
    public string? HandlingJson { get; set; }
    private Composing.AssetHandlingDto? _handling;
    [System.Text.Json.Serialization.JsonIgnore]
    public Composing.AssetHandlingDto? Handling { get => _handling ??= Composing.Flat.Parse<Composing.AssetHandlingDto>(HandlingJson); set => _handling = value; }
}
