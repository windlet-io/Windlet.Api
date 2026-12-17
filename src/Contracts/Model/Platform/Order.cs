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

/// <summary>One input at /input/<see cref="Key"/>: on the platform's storage, or in the account's own <see cref="Store"/> (Windlet.Ui#288), whose size the platform reads only for an earlier order's output (0 otherwise).</summary>
public sealed record InputObject(string Key, long Bytes, string? Store = null);

/// <summary>A file of an order's output as its node listed it; <see cref="Offset"/> is where its bytes begin in a plain output.tar (Windlet.Ui#247), null in an output.tar.gz.</summary>
public sealed record OutputFile(string Path, long Bytes, long? Offset = null);

/// <summary>The name a person gave one file of an order's stored output (Windlet.Ui#252), by its path as the output lists it.</summary>
public sealed record OutputName(string Path, string Name);

/// <summary>
/// One offer an order by an offer or a filter accepts (Windlet.Ui#141), at its price per second when the order was queued, its disk
/// included, with its model and the device names its cards were matched by then (Windlet.Ui#142). The device names are market-pm's to place by,
/// on get-market-board alone: no account's view serves them.
/// </summary>
public sealed record AcceptedOffer(
    string Offer,
    [property: System.Text.Json.Serialization.JsonPropertyName("price_per_second")] double PricePerSecond,
    string? Model = null,
    [property: System.Text.Json.Serialization.JsonPropertyName("device_names")] IReadOnlyList<string>? DeviceNames = null);

/// <summary>An attempt its node failed before its job started: why, when, and the node (the market's to know, never an account's).</summary>
public sealed record OrderAttempt(
    int Attempt,
    string Reason,
    [property: System.Text.Json.Serialization.JsonPropertyName("ended_at")] DateTime EndedAt,
    [property: System.Text.Json.Serialization.JsonPropertyName("node_id")] string? NodeId);

public static class OutputStates
{
    public const string None = "none";
    public const string Pending = "pending";
    public const string Stored = "stored";
    public const string Failed = "failed";
    public const string Forgotten = "forgotten";
}

/// <summary>
/// An order by size (Windlet.Ui#10): what an account asked for, where it went, and what it is being billed.
/// The hardware never appears on it; the receipt names the size and its price.
/// </summary>
public sealed class Order
{
    public required string Id { get; init; }
    public required string AccountId { get; init; }
    public string Cloud { get; set; } = "windlet";
    /// <summary>The size ordered; empty on an order by an offer or a filter.</summary>
    public required string Size { get; init; }
    /// <summary>The offer's or the filter's id an order by one asked for (Windlet.Ui#141); null on an order by size.</summary>
    public string? Asked { get; init; }
    /// <summary>The offers an order by an offer or a filter accepts, at their queued prices; empty on an order by size. Its <see cref="PricePerSecond"/> is the highest of them.</summary>
    public IReadOnlyList<AcceptedOffer> Accepted { get; init; } = [];
    /// <summary>The accepted offer an order by an offer or a filter was placed as (Windlet.Ui#142), and its model; null until it is placed.</summary>
    public string? Offer { get; set; }
    public string? Model { get; set; }
    public string Image { get; init; } = string.Empty;
    public int? DeadlineSeconds { get; init; }
    public double PricePerSecond { get; set; }
    /// <summary>Who sent the order: the person (their own account's id) and how (person, agent), what a workspace's usage names.</summary>
    public string? OrderedBy { get; init; }
    public string? OrderedByKind { get; init; }
    /// <summary>The agent key an agent's order was sent with, its id on the person's account and its label then (Windlet.Ui#184); null for a person's, or one taken before.</summary>
    public string? OrderedByKey { get; init; }
    public string? OrderedByKeyLabel { get; init; }
    public string Currency { get; init; } = "EUR";
    /// <summary>
    /// The floors the size set when the order was taken: a device's memory, the compute API at a version or newer, and the host memory
    /// its node must give it (null when the size has none). Never served to the account.
    /// </summary>
    public long MemoryBytes { get; init; }
    public string ComputeApi { get; init; } = string.Empty;
    public string? ComputeVersion { get; init; }
    public long? HostMemoryBytes { get; init; }
    public long? DiskBytes { get; init; }
    /// <summary>The image's layers as the platform's registry holds them, when the image is there (Windlet.Ui#62): what a node's image bound is held to.</summary>
    public long? ImageBytes { get; init; }
    /// <summary>What the order is for, in its sender's words, as run-job named it (Windlet.Ui#281); null when it has none.</summary>
    public string? Name { get; init; }
    /// <summary>The one node of its account the order runs on, the node whose own disk is the account's store (Windlet.Ui#288); null for any.</summary>
    public string? HeldToNode { get; init; }
    /// <summary>What the order asked to reach (Windlet.Ui#104): sites; null for no network at all.</summary>
    public string? Network { get; init; }
    /// <summary>Whether what the order's job moves into /land reaches the account's storage as it runs (Windlet.Ui#108), and how many files and bytes have.</summary>
    public bool Land { get; init; }
    public int LandedCount { get; set; }
    /// <summary>What its job exited with, as its node told it. Null: it did not finish, or its node said none.</summary>
    public int? ExitCode { get; set; }
    public long LandedBytes { get; set; }
    /// <summary>The account's own store its node wrote the files of /land to (Windlet.Ui#288); null for the platform's storage.</summary>
    public string? LandedStore { get; set; }
    /// <summary>The sites the order may reach, as the platform listed them when it was taken.</summary>
    public IReadOnlyList<string> Sites { get; init; } = [];
    /// <summary>The one port the order's job answers on (Windlet.Ui#104); null for none.</summary>
    public int? Port { get; init; }
    /// <summary>The address the gateway answers the order at, as the edge wrote it; null without a port.</summary>
    public string? Endpoint { get; init; }
    /// <summary>When the order's job first answered on its port, as its node told; null until it did.</summary>
    public DateTime? ListeningAt { get; set; }
    public IReadOnlyList<string> Inputs { get; init; } = [];
    public IReadOnlyList<InputObject> ResolvedInputs { get; init; } = [];
    public string? OutputState { get; set; }
    public long? OutputBytes { get; set; }
    public int? OutputFileCount { get; set; }
    /// <summary>The archive's name under orders/&lt;order&gt;/, output.tar or output.tar.gz; null for one stored before it was told, an output.tar.gz.</summary>
    public string? OutputArchive { get; set; }
    /// <summary>The account's own store its output was written to by its node (Windlet.Ui#288), its storage.own_store when it was stored; null for the platform's storage.</summary>
    public string? OutputStore { get; set; }
    /// <summary>With OutputStore: the archive's SHA-256 as the node reported it.</summary>
    public string? OutputSha256 { get; set; }
    public IReadOnlyList<OutputFile> OutputFiles { get; set; } = [];
    /// <summary>The names people gave files of its stored output (Windlet.Ui#252); a file not here reads its made name.</summary>
    public IReadOnlyList<OutputName> OutputNames { get; set; } = [];
    /// <summary>The arguments its job ran with, as it was ordered.</summary>
    public IReadOnlyList<string> Args { get; init; } = [];
    public bool OutputFilesTruncated { get; set; }
    public int? OutputSeconds { get; set; }
    public string? OutputReason { get; set; }
    /// <summary>When its output was stored (or failed, or was forgotten); null for none yet.</summary>
    public DateTime? OutputAt { get; set; }
    /// <summary>The order's own value of how long its output and what it lands are kept (Windlet.Ui#248): days from the store (0 until deleted), or a moment; null for none.</summary>
    public int? KeepDays { get; set; }
    public DateTime? KeepUntil { get; set; }
    /// <summary>The results set on the order (Windlet.Ui#271): the size of the results.md stored beside its output, counted in the account's storage, and when; null when none is set.</summary>
    public long? ResultsBytes { get; set; }
    public DateTime? ResultsSetAt { get; set; }

    public string Phase { get; set; } = OrderPhases.Queued;
    public int Attempt { get; set; } = 1;
    /// <summary>The attempts before this one, which their nodes failed before the job started, oldest first.</summary>
    public IReadOnlyList<OrderAttempt> Attempts { get; set; } = [];
    public DateTime QueuedAt { get; init; }
    /// <summary>When it was queued again after its node failed it: its wait to be placed, the platform's market.queue_wait_seconds, counts from here.</summary>
    public DateTime? RequeuedAt { get; set; }
    public DateTime? PlacedAt { get; set; }
    public DateTime? StartedAt { get; set; }
    public DateTime? EndedAt { get; set; }
    /// <summary>
    /// The order's end, metered by the market (Windlet.Ui#94): the whole seconds it ran, those billed, the amount billed in whole millionths
    /// of its currency and what ended it (job, client or node). Null on an order that ended before metering, or has not ended.
    /// </summary>
    public long? MeteredSeconds { get; set; }
    public long? BilledSeconds { get; set; }
    public long? BilledMillionths { get; set; }
    public string? MeteredCause { get; set; }
    /// <summary>What Accounting drew from the account's cash for it (Windlet.Ui#96), in whole millionths; null until drawn, and on a run that cost nothing.</summary>
    public long? DrawnMillionths { get; set; }
    public string? Outcome { get; set; }
    public string? Reason { get; set; }

    /// <summary>The job's id once the node started it (windlet-node's job), else the order's own.</summary>
    public string? Job { get; set; }
    /// <summary>The node it was placed on, by the name its operator gave it.</summary>
    public string? Node { get; set; }
    /// <summary>The node's id (a name is unique per account only; the id is the platform's).</summary>
    public string? NodeId { get; set; }
    /// <summary>The account the node is of: the ordering account's own, or another's.</summary>
    public string? NodeTenantId { get; set; }
    public string? Device { get; set; }
    /// <summary>Set when the platform asked the node to stop it (JobStopping) and waits for the node's JobStopped.</summary>
    public DateTime? StoppingSince { get; set; }

    public bool IsLive => Phase != OrderPhases.Ended;

    public string Output => OutputState ?? OutputStates.None;
}
