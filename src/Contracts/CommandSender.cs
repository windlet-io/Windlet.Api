namespace Windlet.Contracts;

/// <summary>
/// Who sent a command, as the door that authenticated the credential read it: a person on a page (their Hanko session), the
/// person's agent (the account's key), a node (its node key), an administrator (their session on the admin lane, or their
/// agent's admin key), or the platform itself. Written into the payload AFTER validation
/// so no caller can claim another sender, and forwarded on every command sent to Windlet.Accounting or Windlet.Market, which
/// records it in its events' metadata as <c>sender-id</c> and <c>sender-kind</c> (behavioralstate/spec#149). An agent's also names the
/// key it was sent with, its id on the account and its label (<see cref="Key"/>, <see cref="KeyLabel"/>, spec#311), recorded as
/// <c>sender-key</c> and <c>sender-key-label</c>, never the key or its hash. A node's readings and logs go to Windlet.Telemetry's buses,
/// not to a component, and carry none.
/// </summary>
public sealed record CommandSender(string Id, string Kind, string? Key = null, string? KeyLabel = null)
{
    public const string Person = "person";
    public const string Agent = "agent";
    public const string Node = "node";
    public const string Admin = "admin";
    public const string System = "system";

    /// <summary>The payload fields the ingestion path writes. No schema declares them, so a caller's own are refused by validation.</summary>
    public const string IdField = "SenderId";
    public const string KindField = "SenderKind";
    public const string KeyField = "SenderKey";
    public const string KeyLabelField = "SenderKeyLabel";

    /// <summary>The platform credential may name the sender of the flow it carries: <c>X-On-Behalf-Of: kind:id</c>.</summary>
    public const string OnBehalfOfHeader = "X-On-Behalf-Of";

    /// <summary>
    /// The longest sender id a component records, one longer refused there: the longest the edge writes is an account's id
    /// (up to 256, as onboard-individual allows), a node's <c>{account}/{node}</c> at most 129, and a platform-named sender is
    /// bounded to it here.
    /// </summary>
    public const int IdMaxLength = 256;

    public static CommandSender OfSystem(string id) => new(id, System);

    /// <summary>The sender the ingestion path wrote on <paramref name="from"/>, carried onto the payload a component is sent.</summary>
    public static void Carry(object? from, System.Text.Json.Nodes.JsonObject to)
    {
        if (from is not System.Text.Json.Nodes.JsonObject data) return;
        foreach (var field in new[] { IdField, KindField, KeyField, KeyLabelField })
            if (data[field] is { } value) to[field] = value.DeepClone();
    }

    public static CommandSender? Parse(string? header)
    {
        if (string.IsNullOrWhiteSpace(header)) return null;
        var parts = header.Split(':', 2, StringSplitOptions.TrimEntries);
        if (parts.Length != 2 || parts[0].Length == 0 || parts[1].Length is 0 or > IdMaxLength) return null;
        return parts[0] is Person or Agent or Node or Admin or System ? new CommandSender(parts[1], parts[0]) : null;
    }
}
