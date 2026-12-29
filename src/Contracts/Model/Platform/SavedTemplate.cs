namespace Windlet.Contracts.Model.Platform;

/// <summary>One of an account's own training templates (windlet-io/Windlet.Ui#24): its name and the template as one JSON object, as the edge wrote it.</summary>
public sealed class SavedTemplate
{
    public required string Name { get; init; }
    public required string Json { get; init; }
    public DateTime? SavedAt { get; init; }
}
