namespace Windlet.Contracts;

public sealed record SiteDay(DateOnly Date, long Users);

public sealed record SitePage(string Path, long Views, long Users);

public sealed record SiteEvent(string Name, long Count);

/// <summary>What windlet.io's visitors did in a window, as the analytics provider counts them: totals, never a person.</summary>
public sealed record SiteAnalyticsReport(long RealtimeUsers, long ActiveUsers, IReadOnlyList<SiteDay> Daily, IReadOnlyList<SitePage> TopPages, IReadOnlyList<SiteEvent> TopEvents);

/// <summary>
/// The site's visitor statistics, read from the analytics provider (telemetry, never a fact nor a read model). Success false means
/// the provider did not answer, never that nobody visited.
/// </summary>
public interface ISiteAnalytics
{
    Task<(bool Success, SiteAnalyticsReport Report)> TryReadAsync(int days, CancellationToken cancellationToken);
}
