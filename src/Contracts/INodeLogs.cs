namespace Windlet.Contracts;

/// <summary>One line a node's own log wrote: never a job's output, which is <see cref="ILogsBus"/>'s.</summary>
public sealed record NodeLogLine(DateTime At, string Level, string? Target, string Message);

/// <summary>
/// Where a node's own log lines go, so a host owner's machine never holds a line to the store: the node sends them here with
/// its key, and this seam hands them to the log store. False when they could not be handed over; the node sends them again.
/// </summary>
public interface INodeLogs
{
    Task<bool> TryKeepAsync(string accountAndNode, IReadOnlyList<NodeLogLine> lines);
}
