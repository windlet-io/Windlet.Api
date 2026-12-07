namespace Windlet.Contracts.Model.Platform;

/// <summary>
/// A platform setting an administrator set (Windlet.Ui#47), as the read model holds it: its name, its value as text,
/// who set it (the command's sender, Windlet.Ui#48) and when. A setting no administrator has set has none, and holds its catalogue default
/// (<c>Windlet.Services.Platform.PlatformSettings</c>).
/// </summary>
public sealed class PlatformSetting
{
    public required string Name { get; init; }
    public required string Value { get; init; }
    public string? SenderId { get; init; }
    public string? SenderKind { get; init; }
    public DateTime? SetAt { get; init; }
}
