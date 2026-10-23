namespace Contracts.Model.Composing;

/// <summary>
/// The studio's work of one asset kind across every account (Sudio.Docs#132, the public status): how many jobs are waiting, when
/// the oldest of them began, and how many finished in the last hour. Counts only: nothing names an account.
/// </summary>
public sealed record WorkInFlight(string Kind, long Pending, DateTime? OldestPendingAt, long ReadyLastHour);
