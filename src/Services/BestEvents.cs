using System.Text.Json.Nodes;

namespace Windlet.Services;

/// <summary>The BEST events Windlet serves on an account's stream: the facts of its orders, as a node tells them, and of its nodes.</summary>
public static class BestEvents
{
    /// <summary>The platform's own facts come from the service the manifest names; a node's facts keep the node's source.</summary>
    public const string Source = "io.windlet.platform";

    /// <summary>What a stream may carry; a <c>?type=</c> filter names some of these.</summary>
    public static readonly string[] Types =
    [
        "JobQueued", "JobPlaced", "ImagePulling", "ImagePulled", "JobStarted", "JobFinished", "JobFailed", "JobStopped", "JobStopping",
        "NodeStateChanged"
    ];

    public const string Described =
        "JobQueued (an order was taken: its size, image and receipt), JobPlaced (it went to a node: the node, the device, what to run), ImagePulling and ImagePulled, " +
        "JobStarted (the job runs: its receipt), JobFinished (exit_code), JobFailed (reason), JobStopped (stopped by its client, or past its deadline), " +
        "JobStopping (the platform asks a node to stop a job), NodeStateChanged (a node of the account came up or was lost: node, state)";

    /// <summary>Whether an event passes the stream's filters: its type among those asked, its correlation id the one asked.</summary>
    public static bool Passes(JsonObject envelope, IReadOnlySet<string>? types, string? correlationId) =>
        (types is null || types.Contains(Text(envelope, "type") ?? "")) &&
        (correlationId is null || string.Equals(Text(envelope, "correlationid"), correlationId, StringComparison.OrdinalIgnoreCase));

    /// <summary>Whether an event is addressed to, or about, the node named: a placement or a stop naming it as peer, or its own state.</summary>
    public static bool Concerns(JsonObject envelope, string node)
    {
        if (envelope["data"] is not JsonObject data) return false;
        return string.Equals(Text(data, "peer"), node, StringComparison.Ordinal) || string.Equals(Text(data, "node"), node, StringComparison.Ordinal);
    }

    public static string? Text(JsonObject o, string name) => o[name] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;
}
