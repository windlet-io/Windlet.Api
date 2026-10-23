using Contracts;
using Contracts.Model;
using Contracts.Model.Accounting;

namespace Services.Queries;

/// <summary>
/// WHAT THE ACCOUNT HAS USED (2026-10-20, Sudio.Docs#131). The limits were shown with their values and bounds, never with how much of
/// them was used or when they free up, so a person learned of a limit only when refused. Read on every call from the same counts the
/// edge refuses on (never stored): each daily limit on a ROLLING 24 hours - used, the limit, what remains, and when the next one frees
/// up - and the finished video of this calendar month, the measure a future plan would count (Sudio.Docs#130: free for now, measured
/// now). Every read runs at once and reads only what it needs: counts, the few oldest times, one sum.
/// </summary>
public static class UsageQueries
{
    /// <summary>
    /// Read the account's usage; null when any part of it cannot be read just now, so a limit is never left off as if it were not there.
    /// </summary>
    public static async Task<object?> ReadAsync(IDataReader reader, AppSettings? settings, string tenantId, UserProfile account, DateTime nowUtc)
    {
        var since = nowUtc.AddDays(-1);
        var month = new DateTime(nowUtc.Year, nowUtc.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        var boardsPerDay = FeatureSettings.ValueOf(settings, account, FeatureSettings.Storyboards, FeatureSettings.BoardsPerDay);
        var filmsPerDay = FeatureSettings.ValueOf(settings, account, FeatureSettings.Films, FeatureSettings.FilmsPerDay);
        var sharing = settings is { SharingEnabled: true };

        var boards = reader.TryCountStoryboardsAsync(tenantId, since);
        var films = reader.TryCountFilmsAsync(tenantId, since);
        // The transcripts the edge counts are every one asked for in the 24 hours; their times are their count.
        var transcripts = settings is null ? null : reader.TryGetOldestStartedAsync(tenantId, "transcript", since, 200);
        var shares = sharing ? reader.TryGetSharesAsync(tenantId, null, 200) : null;
        var video = reader.TryGetFinishedVideoAsync(tenantId, month);
        await Task.WhenAll(new Task[] { boards, films, video }.Concat(transcripts is null ? [] : [transcripts]).Concat(shares is null ? [] : [shares]));
        if (!boards.Result.Success || !films.Result.Success || !video.Result.Success || transcripts?.Result.Success == false || shares?.Result.Success == false) return null;

        // When the next one frees up needs the oldest few times; read only when something is counted.
        async Task<(bool Ok, DateTime[] Times)> Oldest(string kind, long used, int limit) =>
            used == 0 ? (true, []) : await reader.TryGetOldestStartedAsync(tenantId, kind, since, Needed(used, limit, 1));
        var boardTimes = Oldest("storyboard", boards.Result.Count, boardsPerDay);
        var filmTimes = Oldest("film", films.Result.Count, filmsPerDay);
        await Task.WhenAll(boardTimes, filmTimes);
        if (!boardTimes.Result.Ok || !filmTimes.Result.Ok) return null;

        var limits = new List<object>
        {
            Limit("storyboards", "boardsPerDay", "Storyboards", boards.Result.Count, boardsPerDay, boardTimes.Result.Times,
                "A realistic board counts two: the drawing and its keyframes."),
            Limit("films", "filmsPerDay", "Films", films.Result.Count, filmsPerDay, filmTimes.Result.Times, null)
        };
        // Video links and the emails that send them, as share-production and send-share count them; not there when sharing is off.
        if (shares is not null && settings is not null)
        {
            var made = shares.Result.Shares.Where(s => !s.IsRevoked && s.CreatedAt >= since).Select(s => s.CreatedAt).OrderBy(t => t).ToArray();
            var sent = shares.Result.Shares.SelectMany(s => s.SentTo).Where(x => x.At >= since).Select(x => x.At).OrderBy(t => t).ToArray();
            limits.Add(Limit("sharing", "sharesPerDay", "Video links made", made.Length, settings.Sharing.MaxSharesPerDay, made, null));
            limits.Add(Limit("sharing", "sendsPerDay", "Video links emailed", sent.Length, settings.Sharing.MaxSendsPerDay, sent, null));
        }
        if (transcripts is not null && settings is not null)
            limits.Add(Limit("transcripts", "transcriptsPerDay", "Transcripts", transcripts.Result.Times.Length, settings.Transcribing.MaxPerDay, transcripts.Result.Times, null));

        var (_, renders, seconds) = video.Result;
        return new
        {
            window = "rolling 24 hours: each item counts for 24 hours from when it was made",
            limits,
            finishedVideo = new { since = month, renders, seconds, minutes = Math.Round(seconds / 60.0, 1, MidpointRounding.AwayFromZero) }
        };
    }

    /// <summary>
    /// How many of the oldest counted items must leave the 24 hours before <paramref name="asked"/> more fit under the limit: at least
    /// one, so with room left it is when the next one comes back. A realistic board asks two; a lowered setting can need several.
    /// </summary>
    public static int Needed(long used, int limit, int asked) => (int)Math.Max(1, used + asked - limit);

    /// <summary>When the <paramref name="needed"/>th oldest counted item leaves the 24 hours; null when fewer were read.</summary>
    public static DateTime? FreesUpAt(IReadOnlyList<DateTime> oldestFirst, int needed) =>
        needed >= 1 && oldestFirst.Count >= needed ? oldestFirst[needed - 1].AddDays(1) : null;

    private static object Limit(string feature, string name, string label, long used, int limit, IReadOnlyList<DateTime> oldestFirst, string? note) => new
    {
        feature, name, label, used, limit, remaining = Math.Max(0, limit - used),
        nextFreeAt = used == 0 ? null : FreesUpAt(oldestFirst, Needed(used, limit, 1)),
        note
    };
}
