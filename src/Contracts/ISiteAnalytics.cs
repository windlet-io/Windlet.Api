namespace Windlet.Contracts;

public sealed record SiteDay(DateOnly Date, long Users);

public sealed record SitePage(string Path, long Views, long Users);

public sealed record SiteEvent(string Name, long Count);

/// <summary>Visitors who share one value of a dimension: a country, or a device category (desktop, mobile, tablet).</summary>
public sealed record SiteShare(string Name, long Users);

/// <summary>Visitors who came one way: the channel (Organic Search, Referral, Direct, Paid Search...) and the site that sent them.</summary>
public sealed record SiteSource(string Channel, string Source, long Users);

/// <summary>
/// What windlet.io's visitors did in a window, as the analytics provider counts them: totals, never a person. From and To are the
/// window's first and last day in the property's own time zone, both included. A place is a country, never finer.
/// </summary>
public sealed record SiteAnalyticsReport(long RealtimeUsers, long ActiveUsers, IReadOnlyList<SiteDay> Daily, IReadOnlyList<SitePage> TopPages, IReadOnlyList<SiteEvent> TopEvents, DateOnly From, DateOnly To,
    IReadOnlyList<SiteShare> RealtimeCountries, IReadOnlyList<SiteShare> Countries, IReadOnlyList<SiteShare> DeviceCategories, IReadOnlyList<SiteSource> Sources);

/// <summary>
/// The site's visitor statistics, read from the analytics provider (telemetry, never a fact nor a read model). Success false means
/// the provider did not answer, never that nobody visited.
/// </summary>
public interface ISiteAnalytics
{
    Task<(bool Success, SiteAnalyticsReport Report)> TryReadAsync(int days, CancellationToken cancellationToken);
}
