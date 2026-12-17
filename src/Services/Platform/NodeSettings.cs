using System.Globalization;
using System.Text.Json.Nodes;
using Windlet.Contracts.Model.Platform;

namespace Windlet.Services.Platform;

/// <summary>How a value is written for the node: as its env file would hold it.</summary>
public enum NodeSettingForm { Digits, Span, Flag }

/// <summary>One setting of a node its account may change (Windlet.Ui#154): its name on the surface, the node's name for it past the contract's prefix, the group it is read in, its unit and bounds.</summary>
public sealed record NodeSettingDefinition(string Name, string Key, string Group, string Label, string Unit, long Minimum, long Maximum, string Description, NodeSettingForm Form = NodeSettingForm.Digits)
{
    /// <summary>The node's name for it, as a node of this contract reads it from its env file.</summary>
    public string EnvOf(int contract) => NodeSettings.Prefix(contract) + Key;

    /// <summary>The value as the node reads it from its env file.</summary>
    public string TextOf(long value) => Form switch
    {
        NodeSettingForm.Flag => value == 1 ? "on" : "off",
        NodeSettingForm.Span when value > 0 => $"{value.ToString(CultureInfo.InvariantCulture)}s",
        _ => value.ToString(CultureInfo.InvariantCulture)
    };

    /// <summary>The refusal naming Value and the bounds; null when this setting takes the value.</summary>
    public string? Refusal(long value)
    {
        if (value >= Minimum && value <= Maximum) return null;
        return Form == NodeSettingForm.Flag
            ? $"Value: {Name} takes 1 (on) or 0 (off), or null to put it back to the machine's own."
            : $"Value: {Name} takes {Minimum} to {Maximum} {Unit}, or null to put it back to the machine's own.";
    }
}

/// <summary>
/// The settings of a node its account changes from the platform (Windlet.Ui#154), and what the node said of them. The list is the edge's: Windlet.Market
/// records what is set, and the node takes these names and no others from its readings' answer: WINDLET_ before each on contract 2 (Windlet.Node),
/// WINDLET_NODE_MEMBER_ on contract 3 (windlet-node member). What stays on the machine (its
/// address, its key, the registries it may pull from) is trust or bootstrap, and is never here.
/// </summary>
public static class NodeSettings
{
    public const string Network = "Network";
    public const string Images = "Images";
    public const string JobResources = "Job resources";
    public const string SharingWithYourOwnUse = "Sharing with your own use";
    public const string ReportingAndUpdates = "Reporting and updates";

    public static readonly string[] Groups = [Network, Images, JobResources, SharingWithYourOwnUse, ReportingAndUpdates];

    private const string Flag = "flag";
    private const string Bytes = "bytes";
    private const string Seconds = "seconds";
    private const long MostBytes = 1L << 50;
    private const long Year = 365 * 24 * 3600;
    private const long Week = 7 * 24 * 3600;
    private const long MostCount = 100_000_000;

    public static readonly IReadOnlyList<NodeSettingDefinition> All =
    [
        new("job_network", "JOB_NETWORK", Network, "Networks and ports for jobs", Flag, 0, 1,
            "On (1) lets a job download from the sites its order names, and serve a port reached through the platform's gateway; what they download and serve goes over this machine's connection. Needs Docker 26 or later: get-node's job_network and job_port say whether the node offers them.", NodeSettingForm.Flag),
        new("image_bound_bytes", "IMAGE_BOUND", Images, "Largest image", Bytes, 0, MostBytes,
            "The most a job's image may take on the engine's disk. A job whose image is larger never runs on this node. 0 is no bound."),
        new("disk_floor_bytes", "DISK_FLOOR", Images, "Disk kept free", Bytes, 0, MostBytes,
            "What the node keeps free on the disk where the engine keeps its images. Lower it to leave more room for images, raise it to leave more for the machine's own use."),
        new("pull_bound_seconds", "PULL_BOUND", Images, "Longest wait for a pull credential", Seconds, 1, Year,
            "The longest the platform may take to give an order's pull credential for its resolve, the registry's answer and each stretch of the pull with no progress.", NodeSettingForm.Span),
        new("pull_longest_seconds", "PULL_LONGEST", Images, "Longest pull", Seconds, 1, Year,
            "The longest an image's pull may take however it moves, so a trickle does not hold the device. Raise it for a slow link and large images.", NodeSettingForm.Span),
        new("images_kept_seconds", "IMAGES_KEPT_FOR", Images, "How long images are kept", Seconds, 0, Week,
            "How long an image the node downloaded stays on the engine for a next job of it, while the disk has room. 0 removes each image when its job ends.", NodeSettingForm.Span),
        new("job_memory_bytes", "JOB_MEMORY", JobResources, "Memory for jobs", Bytes, 1L << 30, MostBytes,
            "The host memory the node's jobs share. It must leave the machine enough for itself: the node refuses a value past what the host can give."),
        new("cpus", "CPUS", JobResources, "Cores for a job", "cores", 1, 4096,
            "The most cores a job's container keeps busy at once, up to the host's."),
        new("job_pids", "JOB_PIDS", JobResources, "Processes in a job", "processes", 1, MostCount,
            "The most tasks a job's container may hold, every thread counted as one, up to the host's limit."),
        new("job_files", "JOB_FILES", JobResources, "Open files in a job", "files", 1, MostCount,
            "The most files a job's container may hold open at once, up to the host's limit."),
        new("log_bound_bytes", "LOG_BOUND", JobResources, "Output sent per run", Bytes, 1, MostBytes,
            "The most of a run's standard output and error the node sends the platform; past it the rest is dropped and said so."),
        new("busy", "BUSY", SharingWithYourOwnUse, "Watch your own use of the card", Flag, 0, 1,
            "On (1) watches for someone using the card outside Windlet and starts no job on it while they do. Off (0) stops watching, so jobs start on the card whatever else uses it.", NodeSettingForm.Flag),
        new("busy_memory_bytes", "BUSY_MEMORY", SharingWithYourOwnUse, "Device memory that counts as busy", Bytes, 0, MostBytes,
            "More device memory than this in processes not the node's makes the card busy, once it lasts as long as busy_after_seconds."),
        new("busy_utilisation_percent", "BUSY_UTILISATION", SharingWithYourOwnUse, "Compute that counts as busy", "percent", 0, 100,
            "More than this share of the card's compute makes the card busy, once it lasts as long as busy_after_seconds."),
        new("busy_after_seconds", "BUSY_AFTER", SharingWithYourOwnUse, "Busy after", Seconds, 1, Year,
            "How long the use must last before the card counts as busy.", NodeSettingForm.Span),
        new("free_after_seconds", "FREE_AFTER", SharingWithYourOwnUse, "Free after", Seconds, 1, Year,
            "How long the card must stay under both before it is free again.", NodeSettingForm.Span),
        new("readings_seconds", "READINGS_SECONDS", ReportingAndUpdates, "Readings every", Seconds, 1, 60,
            "How often the node sends its readings. The platform loses a node silent for 90 seconds."),
        new("update_check", "UPDATE_CHECK", ReportingAndUpdates, "Check for a newer build", Flag, 0, 1,
            "On (1) has the node look for a newer build a minute after it starts and every 6 hours, and say so in its log.", NodeSettingForm.Flag),
    ];

    /// <summary>What a node of this contract puts before each setting's name in its env file, its readings and its answer.</summary>
    public static string Prefix(int contract) => contract >= NodeContract.Member ? "WINDLET_NODE_MEMBER_" : "WINDLET_";

    public static NodeSettingDefinition? Find(string? name) => All.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.Ordinal));

    /// <summary>What a node's readings are answered with: the node's name for each setting its account set, as its env file would hold it. Null when they could not be read, so the node changes nothing.</summary>
    public static JsonObject? AnswerFor(IReadOnlyDictionary<string, long>? set, int contract)
    {
        if (set is null) return null;
        var answer = new JsonObject();
        foreach (var setting in All)
            if (set.TryGetValue(setting.Name, out var value) && setting.Refusal(value) is null)
                answer[setting.EnvOf(contract)] = setting.TextOf(value);
        return answer;
    }

    /// <summary>What the node last said of its settings, each by its name past the contract's prefix, or nothing when its build says none.</summary>
    public sealed record Said(IReadOnlyDictionary<string, long> Values, IReadOnlySet<string> Pinned, IReadOnlyDictionary<string, string> Refused, bool Waiting);

    /// <summary>What the node said, by each setting's name on the surface: get-node's settings_said, told live with its readings. Null when its build says none.</summary>
    public static object? Told(NodeRecord node)
    {
        if (SaidBy(node) is not { } said) return null;
        return new
        {
            values = All.Where(s => said.Values.ContainsKey(s.Key)).ToDictionary(s => s.Name, s => said.Values[s.Key]),
            pinned = All.Where(s => said.Pinned.Contains(s.Key)).Select(s => s.Name).ToArray(),
            refused = All.Where(s => said.Refused.ContainsKey(s.Key)).ToDictionary(s => s.Name, s => said.Refused[s.Key]),
            waiting = said.Waiting
        };
    }

    public static Said? SaidBy(NodeRecord node)
    {
        if (node.SettingsSaid is not { } said) return null;
        var prefix = Prefix(NodeContract.Of(node.Contract, node.Build));
        string? Key(string name) => name.StartsWith(prefix, StringComparison.Ordinal) ? name[prefix.Length..] : null;
        var values = new Dictionary<string, long>(StringComparer.Ordinal);
        if (said["Values"] is JsonObject told)
            foreach (var (name, value) in told)
                if (Key(name) is { } key && value is JsonValue v && v.TryGetValue<long>(out var whole))
                    values[key] = whole;
        var pinned = (said["Pinned"] as JsonArray ?? []).OfType<JsonValue>().Select(p => p.TryGetValue<string>(out var name) ? Key(name) : null).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var refused = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in (said["Refused"] as JsonArray ?? []).OfType<JsonObject>())
            if (entry["Name"] is JsonValue n && n.TryGetValue<string>(out var name) && entry["Why"] is JsonValue w && w.TryGetValue<string>(out var why) && Key(name) is { } key)
                refused[key] = why;
        return new Said(values, pinned, refused, said["Waiting"] is JsonValue waits && waits.TryGetValue<bool>(out var waiting) && waiting);
    }
}
