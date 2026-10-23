namespace Contracts;

/// <summary>
/// Who sent a command (Synion.Docs#98). The command-ingestion path writes it into the payload AFTER validation, as
/// <c>SenderId</c> and <c>SenderKind</c> (no schema declares them: a caller that sends its own is refused by the strict
/// schemas); every component's mapper lifts them into the command's metadata as <c>sender-id</c> and <c>sender-kind</c>, beside
/// <c>$correlationId</c> and <c>tenant-id</c>, so every event names its sender in its METADATA and never in its data. No email or
/// name is ever written: History turns the id into a name when it reads.
/// </summary>
/// <param name="Id">A person's id (their Hanko sub, which is their own account's id), an administrator's id, or a component's name.</param>
/// <param name="Kind">page (a person's session: the pages and the director), agent (their agent's key), admin (the admin lane), system (no person).</param>
public sealed record CommandSender(string Id, string Kind)
{
    public const string Page = "page", Agent = "agent", Admin = "admin", System = "system";
    public const string IdField = "SenderId", KindField = "SenderKind";
    /// <summary>The platform credential's only way to name who a command is for (a process manager carries the sender of the flow): "kind:id".</summary>
    public const string OnBehalfOfHeader = "X-Synion-On-Behalf-Of";

    private static readonly HashSet<string> Kinds = new(StringComparer.Ordinal) { Page, Agent, Admin, System };

    public static CommandSender OfSystem(string component) => new(component, System);

    /// <summary>The header's "kind:id", or null when it is absent or not one sender (an unknown kind, an empty or long or spaced id).</summary>
    public static CommandSender? Parse(string? header)
    {
        if (string.IsNullOrWhiteSpace(header)) return null;
        var at = header.IndexOf(':');
        if (at <= 0) return null;
        var kind = header[..at].Trim().ToLowerInvariant();
        var id = header[(at + 1)..].Trim();
        if (!Kinds.Contains(kind) || id.Length is 0 or > 128 || id.Any(c => char.IsControl(c) || char.IsWhiteSpace(c))) return null;
        return new CommandSender(id, kind);
    }

    /// <summary>What a process manager sends in <see cref="OnBehalfOfHeader"/>.</summary>
    public string Header => $"{Kind}:{Id}";
}
