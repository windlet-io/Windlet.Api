namespace Windlet.Contracts;

/// <summary>
/// Who sent a command, as the door that authenticated the credential read it: a person on a page (their Hanko session), the
/// person's agent (the account's key), a node (its node key), an administrator (their session on the admin lane, or their
/// agent's admin key), or the platform itself. Written into the payload AFTER validation
/// so no caller can claim another sender; the fake platform reads it to say who ordered what.
/// </summary>
public sealed record CommandSender(string Id, string Kind)
{
    public const string Person = "person";
    public const string Agent = "agent";
    public const string Node = "node";
    public const string Admin = "admin";
    public const string System = "system";

    /// <summary>The payload fields the ingestion path writes. No schema declares them, so a caller's own are refused by validation.</summary>
    public const string IdField = "SenderId";
    public const string KindField = "SenderKind";

    /// <summary>The platform credential may name the sender of the flow it carries: <c>X-On-Behalf-Of: kind:id</c>.</summary>
    public const string OnBehalfOfHeader = "X-On-Behalf-Of";

    public static CommandSender OfSystem(string id) => new(id, System);

    public static CommandSender? Parse(string? header)
    {
        if (string.IsNullOrWhiteSpace(header)) return null;
        var parts = header.Split(':', 2, StringSplitOptions.TrimEntries);
        if (parts.Length != 2 || parts[0].Length == 0 || parts[1].Length == 0) return null;
        return parts[0] is Person or Agent or Node or Admin or System ? new CommandSender(parts[1], parts[0]) : null;
    }
}
