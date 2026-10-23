namespace Contracts.Model.Accounting;

/// <summary>
/// What the account has done on the platform so far, counted at read time over the tenant's index (never stored, so it cannot
/// drift): documents by type and status, assets by kind and status, and the sums that matter — footage seconds (ready captures),
/// video seconds (ready renders), characters voiced (ready narrations: the voice's billing unit). Owner, 2026-09-10: "enrich the
/// result of [who am I] with some stats about what I've done so far on the platform".
/// </summary>
public class ActivityDto
{
    /// <summary>docType → status → count (Project, Production, Script, Session).</summary>
    public Dictionary<string, Dictionary<string, long>> ByType { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>docType → how many documents of that type (the status buckets alone lose the count of a type that has no status, e.g. UserProfile).</summary>
    public Dictionary<string, long> Totals { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>asset kind → status → count.</summary>
    public Dictionary<string, Dictionary<string, long>> Assets { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public long FootageSeconds { get; set; }
    public long VideoSeconds { get; set; }
    public long CharactersVoiced { get; set; }
    /// <summary>The characters the provider was actually asked to convert (2026-09-22): what CharactersVoiced cost, once audio reuse stopped paying twice for the same speech.</summary>
    public long CharactersBilled { get; set; }
    /// <summary>
    /// This calendar month's speech by provider (2026-10-07, Synion.Docs#11): the characters each provider converted, and those copied
    /// from speech already made, over narrations ready since <see cref="VoiceMonthStart"/>. A narration folded before it said who
    /// spoke it (speechProvider) is not in it.
    /// </summary>
    public List<VoiceSpend> VoiceThisMonth { get; set; } = [];
    /// <summary>The first instant of the month the split covers, UTC.</summary>
    public DateTime? VoiceMonthStart { get; set; }

    public long Count(string type, params string[] statuses) =>
        ByType.TryGetValue(type, out var s) ? statuses.Sum(st => s.TryGetValue(st, out var n) ? n : 0) : 0;
    public long Total(string type) => Totals.TryGetValue(type, out var n) ? n : 0;
    public long Asset(string kind, string status) =>
        Assets.TryGetValue(kind, out var s) && s.TryGetValue(status, out var n) ? n : 0;
}

/// <summary>One provider's speech in the month: what it was asked to convert, and what was copied from speech already made.</summary>
public class VoiceSpend
{
    public string Provider { get; set; } = string.Empty;
    public long CharactersBilled { get; set; }
    public long CharactersReused { get; set; }
}
