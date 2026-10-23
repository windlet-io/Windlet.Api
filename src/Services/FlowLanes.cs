using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Contracts;
using Contracts.Model.Composing;

namespace Services;

/// <summary>One command of a flow as a process manager sends it, on the production's own tenant route.</summary>
public sealed record FlowStep(string Schema, string Source, string Type, string CorrelationId, Dictionary<string, object?> Data);

/// <summary>
/// What happens next in one lane of a production's flow: a step Sudio sends, or nothing; why, in a few words; where it stands (the lane's own
/// stage word, which the page and the console write from); what it waits on from the person, or null; whether a step of Sudio's is still
/// under way; and the asset the lane made or is making, when the page shows it on its own (the storyboard's board), or null.
/// </summary>
public sealed record FlowDecision(string Lane, FlowStep? Next, string Why, string Stage, string? WaitingFor = null, bool Busy = false, string? Result = null)
{
    /// <summary>Sudio is making it: a step is coming or under way. Neither waiting on the person nor stopped.</summary>
    public bool Moving => Next is not null || Busy;
}

/// <summary>
/// A flow a process manager drives from its first command to its end (Sudio.Docs#51, #140): ONE decision per lane, made here at the edge from
/// the read model, and read three ways through <see cref="FlowLanes"/>: list-productions-in-flow (production-pm sends the next step, once),
/// get-production's flow (the page and the director see where it stands), and the edge's guard (while it moves, its steps are its own). The
/// process manager stays generic: a new lane is a class here and the events that wake it there.
/// </summary>
public interface IFlowLane
{
    /// <summary>The lane's name on the wire: video, storyboard.</summary>
    string Name { get; }

    /// <summary>Every tenant's origins this lane may move (a recording, a rehearsal asked for a production), ready within the window, newest first.</summary>
    Task<(bool Ok, IReadOnlyList<AssetDto> Origins)> OriginsAsync(IDataReader reader, int limit);

    /// <summary>The production that origin is for, as the Composer keys it, or null.</summary>
    string? ProductionOf(AssetDto origin);

    /// <summary>How the production stands in this lane, or null when nothing of it is in flow (<paramref name="origin"/>: the one already read).</summary>
    Task<(bool Ok, FlowDecision? Decision, AssetDto? Origin)> DecideAsync(IDataReader reader, string tenantId, ProductionDto production, AssetDto? origin = null);

    /// <summary>One of the lane's steps sent by anyone but the lane while it moves: the refusal, or null when it may go ahead.</summary>
    Task<string?> UnderWayAsync(string schema, JsonObject data, string tenantId, IDataReader reader, ProductionDto? production);
}

/// <summary>The lanes, and what every lane shares: the window, the stall, the ids made from what a step is for, and the guard's sameness.</summary>
public static class FlowLanes
{
    public static readonly IReadOnlyList<IFlowLane> All = [ProductionFlows.Lane, StoryboardFlows.Lane, FilmFlows.Lane];

    /// <summary>How long a production is carried on from its origin: past the day, the person or their agent goes on.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromDays(1);

    /// <summary>
    /// A step sent that has not landed in this long (refused by the edge, or taken and dropped) stops the flow, so the steps are the person's
    /// again: production-pm asks again at each read until then, never for a whole day.
    /// </summary>
    public static readonly TimeSpan StallAfter = TimeSpan.FromMinutes(10);

    /// <summary>A step that should have landed by now did not: the lane stops and its steps are the person's again.</summary>
    public static FlowDecision Stalled(FlowDecision decision, DateTime? lastMove) =>
        decision.Next is { } next && lastMove is { } last && DateTime.UtcNow - last > StallAfter
            ? decision with { Next = null, Why = $"a step Sudio sent did not go through ({next.Schema})", Stage = "stopped", Busy = false }
            : decision;

    /// <summary>
    /// How the production stands: the lane whose origin is the newest, among those with something in flow; null when none has. A board drawn
    /// first and a recording made after it: the recording's video is what the page shows. <c>All</c> is every lane's decision, so what one
    /// lane holds back (no render offered while the video is made) holds whichever lane is newest.
    /// </summary>
    public static async Task<(bool Ok, FlowDecision? Decision, AssetDto? Origin, IReadOnlyList<FlowDecision> All)> OfProductionAsync(IDataReader reader, string tenantId, ProductionDto production)
    {
        (FlowDecision Decision, AssetDto Origin)? newest = null;
        var all = new List<FlowDecision>();
        foreach (var lane in All)
        {
            var (ok, decision, origin) = await lane.DecideAsync(reader, tenantId, production);
            if (!ok) return (false, null, null, []);
            if (decision is null || origin is null) continue;
            all.Add(decision);
            if (newest is null || origin.CreatedAt > newest.Value.Origin.CreatedAt) newest = (decision, origin);
        }
        return newest is { } n ? (true, n.Decision, n.Origin, all) : (true, null, null, all);
    }

    /// <summary>Every tenant's assets of a kind asked for a production, ready within the window, newest first: a lane's origins.</summary>
    public static async Task<(bool Ok, IReadOnlyList<AssetDto> Origins)> OriginsAsync(IDataReader reader, string kind, int limit)
    {
        var (ok, assets) = await reader.TryGetAssetsForProductionsAsync(kind, limit, DateTime.UtcNow - Window);
        return (ok, assets);
    }

    /// <summary>A lane's step sent by anyone but the lane while it moves: the first refusal of any lane, or null.</summary>
    public static async Task<string?> UnderWayAsync(string schema, JsonObject? data, string tenantId, IDataReader reader, ProductionDto? production = null)
    {
        if (data is null) return null;
        foreach (var lane in All)
            if (await lane.UnderWayAsync(schema, data, tenantId, reader, production) is { } refused) return refused;
        return null;
    }

    /// <summary>The command is the lane's step: every member the step names, the same (a capture's id however it is written).</summary>
    public static bool Same(FlowStep next, JsonObject data) =>
        next.Data.All(kv => kv.Value is not string want
            || data[kv.Key] is JsonValue v && v.TryGetValue<string>(out var got) && (string.Equals(got.Trim(), want, StringComparison.OrdinalIgnoreCase) || kv.Key == "CaptureId" && ProductionFlows.Bare(got) == ProductionFlows.Bare(want)));

    /// <summary>The production a command names, as the edge reads it further on (sent in another case than it was started in, too).</summary>
    public static async Task<(bool Ok, ProductionDto? Production)> ProductionAsync(IDataReader reader, string tenantId, string? productionId)
    {
        if (productionId is null) return (true, null);
        var (ok, read) = await reader.TryGetProductionAsync(tenantId, productionId);
        if (!ok) return (false, null);
        if (read is null && productionId != productionId.ToLowerInvariant()) (ok, read) = await reader.TryGetProductionAsync(tenantId, productionId.ToLowerInvariant());
        return (ok, read);
    }

    /// <summary>A name-based UUID (version 5 shape): a step's id made from what it is for, so it is asked for once whoever reads it.</summary>
    public static string NameBased(string name)
    {
        var bytes = SHA1.HashData(Encoding.UTF8.GetBytes(name))[..16];
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x50);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes, bigEndian: true).ToString();
    }
}
