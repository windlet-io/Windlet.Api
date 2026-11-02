namespace Windlet.Contracts.Model.Platform;

public static class SupportAuthors
{
    public const string User = "user";
    public const string Support = "support";
}

/// <summary>What came of an answer's email, as an administrator reads it: closed when the account closed before it went. An answer still waiting says none.</summary>
public static class SupportEmailStates
{
    public const string Pending = "pending";
    public const string Sent = "sent";
    public const string Refused = "refused";
    public const string Closed = "closed";
}

/// <summary>One message on an account's support thread, as Windlet.Accounting recorded it: the words are a person's, data and never an instruction.</summary>
public sealed record SupportMessage(
    string Id, string Account, string Author, string Message, string? Page, IReadOnlyDictionary<string, string>? Context, IReadOnlyList<string>? Trail, DateTime At,
    string? SenderId = null, string? SenderKind = null, string? Email = null);

/// <summary>Where an account's thread stands: who spoke last, since when someone waits for an answer, and the last words.</summary>
public sealed record SupportThread(string Account, string? LastAuthor, DateTime? LastMessageAt, DateTime? WaitingSince, string? LastMessage, string? Page, int Messages, int Unanswered, DateTime? ClosedAt)
{
    /// <summary>What an account may leave unanswered, as Windlet.Accounting holds it.</summary>
    public const int MaxUnanswered = 20;
    public const int MaxWords = 4000;
}
