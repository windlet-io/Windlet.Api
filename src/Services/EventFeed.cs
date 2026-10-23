using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace Services;

/// <summary>One change told to an account's people: its name, the ids it carries (never the content), and where it sits in the
/// change stream (its offset: the events stream's event id, from which a reconnecting agent reads on).</summary>
/// <param name="At">When it was appended to the stream: its time when the change names none (a presence change).</param>
public sealed record ToldChange(string Type, JsonElement Data, long? Offset, DateTime? At = null);

/// <summary>An open reader of one account's changes (Synion.Docs#100). Its reader completes when the stream is interrupted (the broker
/// restarted, the connection dropped): the agent opens it again from the last id it read.</summary>
public interface IEventSubscription : IAsyncDisposable
{
    ChannelReader<ToldChange> Changes { get; }
}

/// <summary>
/// The account's changes as the Synchroniser appends them to its change stream (Synion.Docs#100): the seam the BEST events stream
/// reads, with its adapter in the BaaS host. It reads; who may read is the door's to decide, at the open and on every keepalive.
/// </summary>
public interface IEventFeed
{
    /// <summary>Whether this host can reach the stream (its broker is set).</summary>
    bool IsOn { get; }

    /// <summary>Reading when it returns: the account's changes after <paramref name="after"/> (an offset an earlier read gave), or
    /// from now on when null.</summary>
    Task<IEventSubscription> OpenAsync(string tenantId, long? after, CancellationToken ct);
}

/// <summary>The BEST events Synion serves: what each told change is, as a CloudEvent (untyped: the data is its ids).</summary>
public static class BestEvents
{
    /// <summary>The service the events come from, as the manifest names it.</summary>
    public const string Source = "io.synion.studio";

    /// <summary>Every change the Synchroniser tells an account's people (its Core/IPublishService.cs, and presence).</summary>
    public static readonly string[] Types =
    [
        "ProjectChanged", "ProductionChanged", "AssetChanged", "ScriptChanged", "LookChanged", "SessionChanged", "TenantProfileChanged",
        "WorkspaceChanged", "ChangeRecorded", "PublicationChanged", "ShareChanged", "RegistrationChanged", "SupportMessageChanged", "PresenceChanged",
        "ProgressRead"
    ];

    /// <summary>What each one says, for the description and the docs.</summary>
    public const string Described =
        "ProjectChanged, ProductionChanged, AssetChanged, ScriptChanged, LookChanged, SessionChanged, PublicationChanged, ShareChanged (a project, a production, an asset, a script, a look, a recording session, a publication or a share link moved), " +
        "TenantProfileChanged (the account: its keys, voices, settings), WorkspaceChanged (a workspace's people or invitations), ChangeRecorded (a person's change was added to the history: list-changes), " +
        "PresenceChanged (someone arrived on, moved within or left a project or production: list-presence), SupportMessageChanged and RegistrationChanged, " +
        "ProgressRead (a running job's reading at a check: its assetId and reading, StoryboardStillWaitingForGpuV1, StoryboardStudioStillSettingUpV1, StoryboardStillDrawingV1, FilmStillWaitingForGpuV1, FilmStudioStillSettingUpV1 or FilmStillShootingV1; live only: it has no id, is never in the history and never replayed after Last-Event-ID)";

    /// <summary>The CloudEvent an agent reads for a told change; its id is the change's offset in the stream.</summary>
    public static JsonObject Envelope(ToldChange change)
    {
        var data = JsonNode.Parse(change.Data.GetRawText()) as JsonObject ?? new JsonObject();
        var correlation = Text(data, "correlationId");
        data.Remove("correlationId");
        var envelope = new JsonObject
        {
            ["specversion"] = "1.0",
            ["id"] = change.Offset?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? Guid.NewGuid().ToString(),
            ["source"] = Source,
            ["type"] = change.Type,
            ["datacontenttype"] = "application/json",
            ["time"] = (Text(data, "applies") is { } at && DateTime.TryParse(at, null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var when) ? when : change.At ?? DateTime.UtcNow).ToString("O"),
            ["data"] = data
        };
        if (correlation is not null) envelope["correlationid"] = correlation;
        return envelope;
    }

    /// <summary>Whether an event passes the stream's filters: its type among those asked, its correlation id the one asked.</summary>
    public static bool Passes(JsonObject envelope, IReadOnlySet<string>? types, string? correlationId) =>
        (types is null || types.Contains(Text(envelope, "type") ?? "")) &&
        (correlationId is null || string.Equals(Text(envelope, "correlationid"), correlationId, StringComparison.OrdinalIgnoreCase));

    private static string? Text(JsonObject o, string name) => o[name] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;
}
