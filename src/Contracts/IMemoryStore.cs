namespace Windlet.Contracts;

/// <summary>
/// One memory of a workspace's issue (Windlet.Ui#277), as Windlet.Synchroniser folded Windlet.Memorising's facts: Status live, superseded,
/// forgotten or refused. A refusal names the MemoryId its remember sent, the Field and Command refused and the Reason told back, and holds
/// no content. Who wrote it is the sender the edge stamped and its key's label.
/// </summary>
public sealed record Memory(
    string MemoryId, string Status, string Issue, string? Project, string? Kind, string? Content, IReadOnlyList<string> Tags, IReadOnlyList<string> Change,
    string? Supersedes, string? SupersededBy, string? Reason, string? Field, string? Command, string? SenderId, string? SenderKind, string? SenderKeyLabel,
    DateTime RememberedAt, DateTime UpdatedAt, string Cursor);

/// <summary>What recall-memories filters on; null is any. <see cref="After"/> is the cursor of the last memory of the page before.</summary>
public sealed record MemoryFilter(IReadOnlyCollection<string> Statuses, string? Project, string? Issue, string? Kind, string? Tag, string? After);

/// <summary>A project memories were remembered under in a workspace: how many, and how many of them are live.</summary>
public sealed record MemoryProject(string Project, long Memories, long Live);

public interface IMemoryStore
{
    /// <summary>The projects a workspace's memories name, most memories first, at most <paramref name="limit"/>; refusals name none.</summary>
    Task<(bool Success, IReadOnlyList<MemoryProject> Projects)> TryProjectsAsync(string workspace, int limit);

    /// <summary>A workspace's memories, oldest first, at most <paramref name="limit"/>.</summary>
    Task<(bool Success, IReadOnlyList<Memory> Memories)> TryRecallAsync(string workspace, MemoryFilter filter, int limit);
}
