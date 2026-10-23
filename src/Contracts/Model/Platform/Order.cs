namespace Windlet.Contracts.Model.Platform;

/// <summary>The phases an order goes through, as the UI folds them: queued → pulling → running → ended.</summary>
public static class OrderPhases
{
    public const string Queued = "queued";
    public const string Pulling = "pulling";
    public const string Running = "running";
    public const string Ended = "ended";
}

public static class OrderOutcomes
{
    public const string Finished = "finished";
    public const string Failed = "failed";
    public const string Stopped = "stopped";
    public const string Lost = "lost";
}

/// <summary>
/// An order by size (behavioralstate/spec#64): what an account asked for, where it went, and what it is being billed.
/// The hardware never appears on it; the receipt names the size and its price.
/// </summary>
public sealed class Order
{
    public required string Id { get; init; }
    public required string AccountId { get; init; }
    public string Cloud { get; set; } = "windlet";
    public required string Size { get; init; }
    public required string Image { get; init; }
    public List<string> Args { get; init; } = [];
    public int? DeadlineSeconds { get; init; }
    public double PricePerSecond { get; init; }
    public string Currency { get; init; } = "EUR";

    public string Phase { get; set; } = OrderPhases.Queued;
    public int Attempt { get; set; } = 1;
    public DateTime QueuedAt { get; init; }
    public DateTime? PlacedAt { get; set; }
    public DateTime? StartedAt { get; set; }
    public DateTime? EndedAt { get; set; }
    public string? Outcome { get; set; }
    public string? Reason { get; set; }

    /// <summary>The job's id once the node started it (best-peer's job), else the order's own.</summary>
    public string? Job { get; set; }
    /// <summary>The node it was placed on: a registered node's name, or the platform's simulated capacity.</summary>
    public string? Node { get; set; }
    /// <summary>The node's id (a name is unique per account only; the id is the platform's), or the simulated capacity's.</summary>
    public string? NodeId { get; set; }
    public string? Device { get; set; }
    /// <summary>The ids of the node's facts applied to this order: a fact told again is accepted and not re-told.</summary>
    public HashSet<string> FactIds { get; } = new(StringComparer.Ordinal);
    /// <summary>True when the platform's own simulated capacity runs it (no real node took it).</summary>
    public bool Simulated { get; set; }
    /// <summary>Set when the platform asked the node to stop it (JobStopping) and waits for the node's JobStopped.</summary>
    public DateTime? StoppingSince { get; set; }

    public bool IsLive => Phase != OrderPhases.Ended;
}
