using System.Text.Json.Nodes;
using CloudEventData;
using Windlet.Contracts;

namespace Windlet.Tests;

/// <summary>
/// Windlet.Memorising behind the API's queue to it, and the memories the Synchroniser folds from its facts (Windlet.Ui#277), applied at once:
/// a remember is a live memory of its workspace, superseding the one it names; a forget retires one. What it was sent is kept to assert on.
/// </summary>
public sealed class FakeMemorising : IMemoryStore
{
    private readonly object _gate = new();
    private readonly List<(string Workspace, Memory Memory)> _memories = [];

    public List<CloudEventRequest> Received { get; } = [];
    public bool Unreadable { get; set; }

    public Task Receive(CloudEventRequest request)
    {
        lock (_gate)
        {
            Received.Add(request);
            var data = (JsonObject)request.Data!;
            var workspace = data["TenantId"]!.GetValue<string>();
            var schema = request.DataSchema!.ToString();
            var at = DateTime.SpecifyKind(request.Time, DateTimeKind.Utc);
            if (schema == "remember/1.0")
            {
                var supersedes = data["Supersedes"]?.GetValue<string>();
                if (supersedes is not null) Replace(workspace, supersedes, m => m with { Status = "superseded", SupersededBy = data["MemoryId"]!.GetValue<string>(), UpdatedAt = at });
                Add(workspace, new Memory(data["MemoryId"]!.GetValue<string>(), "live", data["Issue"]!.GetValue<string>(), data["Project"]?.GetValue<string>(),
                    data["Kind"]?.GetValue<string>(), data["Content"]?.GetValue<string>(), Strings(data["Tags"]), Strings(data["Change"]), supersedes, null, null, null, null,
                    data["SenderId"]?.GetValue<string>(), data["SenderKind"]?.GetValue<string>(), data["SenderKeyLabel"]?.GetValue<string>(), at, at, ""));
            }
            else if (schema == "forget/1.0")
                Replace(workspace, data["MemoryId"]!.GetValue<string>(), m => m with { Status = "forgotten", Reason = data["Reason"]?.GetValue<string>(), UpdatedAt = at });
        }
        return Task.CompletedTask;
    }

    /// <summary>A memory as the Synchroniser would have folded it, such as a refusal, which only Windlet.Memorising decides.</summary>
    public void Add(string workspace, Memory memory)
    {
        lock (_gate) _memories.Add((workspace, memory with { Cursor = $"{(long)(memory.RememberedAt - DateTime.UnixEpoch).TotalMilliseconds}_{memory.MemoryId}" }));
    }

    private void Replace(string workspace, string memoryId, Func<Memory, Memory> change)
    {
        var i = _memories.FindIndex(m => m.Workspace == workspace && m.Memory.MemoryId == memoryId);
        if (i >= 0) _memories[i] = (workspace, change(_memories[i].Memory));
    }

    private static IReadOnlyList<string> Strings(JsonNode? node) => node is JsonArray a ? a.Select(x => x!.GetValue<string>()).ToList() : [];

    public Task<(bool Success, IReadOnlyList<Memory> Memories)> TryRecallAsync(string workspace, MemoryFilter filter, int limit)
    {
        if (Unreadable) return Task.FromResult<(bool, IReadOnlyList<Memory>)>((false, []));
        lock (_gate)
        {
            IReadOnlyList<Memory> found = _memories.Where(m => m.Workspace == workspace).Select(m => m.Memory)
                .Where(m => filter.Statuses.Contains(m.Status) && (filter.Project is null || m.Project == filter.Project) && (filter.Issue is null || m.Issue == filter.Issue)
                    && (filter.Kind is null || m.Kind == filter.Kind) && (filter.Tag is null || m.Tags.Contains(filter.Tag)) && After(m, filter.After))
                .OrderBy(m => m.RememberedAt).ThenBy(m => m.Cursor, StringComparer.Ordinal).Take(limit).ToList();
            return Task.FromResult((true, found));
        }
    }

    public Task<(bool Success, IReadOnlyList<MemoryProject> Projects)> TryProjectsAsync(string workspace, int limit)
    {
        if (Unreadable) return Task.FromResult<(bool, IReadOnlyList<MemoryProject>)>((false, []));
        lock (_gate)
        {
            IReadOnlyList<MemoryProject> projects = _memories.Where(m => m.Workspace == workspace && m.Memory.Project is not null).GroupBy(m => m.Memory.Project!)
                .Select(g => new MemoryProject(g.Key, g.Count(), g.Count(m => m.Memory.Status == "live")))
                .OrderByDescending(p => p.Memories).ThenBy(p => p.Project, StringComparer.Ordinal).Take(limit).ToList();
            return Task.FromResult((true, projects));
        }
    }

    private static bool After(Memory m, string? after) => after is null || string.CompareOrdinal(Pad(m.Cursor), Pad(after)) > 0;

    private static string Pad(string cursor) => cursor.Split('_', 2) is [var ms, var id] ? ms.PadLeft(15, '0') + "_" + id : cursor;
}
