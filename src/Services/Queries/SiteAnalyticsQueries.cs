using Windlet.Contracts;

namespace Windlet.Services.Queries;

/// <summary>
/// windlet.io's visitor statistics, on the admin lane (an administrator's session or key, and the platform credential): one of the
/// edge's named exceptions (ARCHITECTURE.md), a read of the analytics provider that appends nothing and reads no read model. Visits
/// are telemetry, never a fact: no event carries them and the stream never tells them, so a reader asks again. Registered only where
/// the host has the property and its key, so a query that cannot answer is not on the catalogue.
/// </summary>
public static class SiteAnalyticsQueries
{
    public const string Schema = "get-site-analytics";
    private static readonly int[] Windows = [7, 30, 90];

    public static void RegisterPlatform(QueryEndpoint endpoint, ISiteAnalytics analytics)
    {
        endpoint.Register(new QueryRegistration(
            Schema: Schema,
            Version: "1.0",
            Description: "windlet.io's visitors as Google Analytics counts them, over the last 7, 30 or 90 days: visitors now and their countries, visitors in the window and per day, the 10 most viewed pages with their visitors, the 10 most frequent events, the 10 countries most visitors came from, their device categories (desktop, mobile, tablet) and the 10 ways most of them came (the channel and the site that sent them). Only visitors who accepted cookies are counted, a page is named by its route (`/accounts/[accountId]/nodes/[id]`), never by an account, node or order, and a place is a country, never a city. Totals, never a person; read again for newer figures.",
            Scope: QueryLanes.Admin,
            ParametersSchema: """
                {
                  "description": "A window of the site's visitor statistics.",
                  "parameters": {
                    "type": "object",
                    "properties": {
                      "days": { "type": "integer", "enum": [7, 30, 90], "default": 30, "description": "The window, ending today." }
                    }
                  },
                  "response": {
                    "type": "object",
                    "properties": {
                      "days":           { "type": "integer" },
                      "from":           { "type": "string", "format": "date", "description": "The window's first day, in the property's time zone." },
                      "to":             { "type": "string", "format": "date", "description": "The window's last day, today in the property's time zone." },
                      "realtime_users": { "type": "integer", "description": "Visitors in the last 30 minutes." },
                      "active_users":   { "type": "integer", "description": "Distinct visitors in the window." },
                      "daily":      { "type": "array", "items": { "type": "object", "properties": { "date": { "type": "string", "format": "date" }, "users": { "type": "integer" } } } },
                      "top_pages":  { "type": "array", "items": { "type": "object", "properties": { "path": { "type": "string" }, "views": { "type": "integer" }, "users": { "type": "integer" } } } },
                      "top_events": { "type": "array", "items": { "type": "object", "properties": { "name": { "type": "string" }, "count": { "type": "integer" } } } },
                      "realtime_countries": { "type": "array", "description": "Visitors in the last 30 minutes by country, most first.", "items": { "type": "object", "properties": { "country": { "type": "string" }, "users": { "type": "integer" } } } },
                      "countries":          { "type": "array", "description": "The 10 countries with the most visitors in the window.", "items": { "type": "object", "properties": { "country": { "type": "string" }, "users": { "type": "integer" } } } },
                      "device_categories":  { "type": "array", "description": "Visitors in the window by device category: desktop, mobile or tablet.", "items": { "type": "object", "properties": { "category": { "type": "string" }, "users": { "type": "integer" } } } },
                      "sources":            { "type": "array", "description": "The 10 ways most visitors came: the channel (Organic Search, Referral, Direct, Paid Search...) and the site that sent them.", "items": { "type": "object", "properties": { "channel": { "type": "string" }, "source": { "type": "string" }, "users": { "type": "integer" } } } }
                    }
                  }
                }
                """,
            Execute: async (_, p) =>
            {
                var days = 30;
                if (p.GetValueOrDefault("days") is { Length: > 0 } raw && (!int.TryParse(raw, out days) || !Windows.Contains(days)))
                    return QueryResult.Error("INVALID_PARAMETER", "days must be 7, 30 or 90.");
                var (read, report) = await analytics.TryReadAsync(days, CancellationToken.None);
                return !read
                    ? QueryResult.Unavailable("ANALYTICS_UNAVAILABLE", "Google Analytics did not answer, which says nothing about the visits. Read again in a moment.")
                    : QueryResult.Ok(new
                    {
                        days,
                        from = report.From.ToString("yyyy-MM-dd"),
                        to = report.To.ToString("yyyy-MM-dd"),
                        realtime_users = report.RealtimeUsers,
                        active_users = report.ActiveUsers,
                        daily = report.Daily.Select(d => new { date = d.Date.ToString("yyyy-MM-dd"), users = d.Users }),
                        top_pages = report.TopPages.Select(page => new { path = page.Path, views = page.Views, users = page.Users }),
                        top_events = report.TopEvents.Select(e => new { name = e.Name, count = e.Count }),
                        realtime_countries = report.RealtimeCountries.Select(c => new { country = c.Name, users = c.Users }),
                        countries = report.Countries.Select(c => new { country = c.Name, users = c.Users }),
                        device_categories = report.DeviceCategories.Select(d => new { category = d.Name, users = d.Users }),
                        sources = report.Sources.Select(s => new { channel = s.Channel, source = s.Source, users = s.Users })
                    });
            }));
    }
}
