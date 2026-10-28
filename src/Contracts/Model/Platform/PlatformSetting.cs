namespace Windlet.Contracts.Model.Platform;

/// <summary>
/// A platform setting an administrator set (behavioralstate/spec#148), as the read model holds it: its name, its value as text,
/// who set it and when. A setting no administrator has set has none, and holds its catalogue default
/// (<c>Windlet.Services.Platform.PlatformSettings</c>).
/// </summary>
public sealed class PlatformSetting
{
    public required string Name { get; init; }
    public required string Value { get; init; }
    public string? AdminId { get; init; }
    public DateTime? SetAt { get; init; }
}
