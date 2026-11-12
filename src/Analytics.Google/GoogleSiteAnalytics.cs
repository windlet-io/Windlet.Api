using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Auth.OAuth2.Responses;
using Microsoft.Extensions.Logging;
using Windlet.Contracts;

namespace Windlet.Analytics;

/// <summary>
/// windlet.io's visitor statistics from the Google Analytics Data API (GA4), read with a service account that has Viewer on the
/// property. Two batches of reports over the window and two realtime reports per read, all at once; nothing is kept here. A place
/// is asked as a country, never a city.
/// </summary>
public sealed class GoogleSiteAnalytics(HttpClient http, string propertyId, Func<CancellationToken, Task<string>> accessToken, ILogger<GoogleSiteAnalytics> logger, TimeProvider? time = null) : ISiteAnalytics
{
    public const string Scope = "https://www.googleapis.com/auth/analytics.readonly";
    private const string DataApi = "https://analyticsdata.googleapis.com/v1beta/properties/";
    private const int Top = 10;

    /// <summary>
    /// The token of the service account whose key the host was given, scoped to reading analytics alone; null when the key is
    /// not a service account's, so a mis-pasted key leaves the query off instead of failing every query on the host.
    /// </summary>
    public static Func<CancellationToken, Task<string>>? TryTokenFrom(string serviceAccountJson)
    {
        ITokenAccess credential;
        try
        {
            credential = CredentialFactory.FromJson<ServiceAccountCredential>(serviceAccountJson).ToGoogleCredential().CreateScoped(Scope);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return null;
        }
        return cancellationToken => credential.GetAccessTokenForRequestAsync(cancellationToken: cancellationToken);
    }

    public async Task<(bool Success, SiteAnalyticsReport Report)> TryReadAsync(int days, CancellationToken cancellationToken)
    {
        try
        {
            var asked = (time ?? TimeProvider.System).GetUtcNow();
            var token = await accessToken(cancellationToken);
            var window = new JsonArray(new JsonObject { ["startDate"] = $"{days - 1}daysAgo", ["endDate"] = "today" });
            var visits = new JsonObject
            {
                ["requests"] = new JsonArray(
                    Report(window, ["date"], ["activeUsers"], new JsonObject { ["dimension"] = new JsonObject { ["dimensionName"] = "date" } }, null),
                    Report(window, ["pagePath"], ["screenPageViews", "activeUsers"], new JsonObject { ["metric"] = new JsonObject { ["metricName"] = "screenPageViews" }, ["desc"] = true }, Top),
                    Report(window, ["eventName"], ["eventCount"], new JsonObject { ["metric"] = new JsonObject { ["metricName"] = "eventCount" }, ["desc"] = true }, Top),
                    Report(window, [], ["activeUsers"], null, null))
            };
            var visitors = new JsonObject
            {
                ["requests"] = new JsonArray(
                    Report(window, ["country"], ["activeUsers"], MostUsers(), Top),
                    Report(window, ["deviceCategory"], ["activeUsers"], MostUsers(), null),
                    Report(window, ["sessionDefaultChannelGroup", "sessionSource"], ["activeUsers"], MostUsers(), Top))
            };
            var answers = await Task.WhenAll(
                PostAsync($"{DataApi}{propertyId}:batchRunReports", visits, token, cancellationToken),
                PostAsync($"{DataApi}{propertyId}:batchRunReports", visitors, token, cancellationToken),
                PostAsync($"{DataApi}{propertyId}:runRealtimeReport", new JsonObject { ["metrics"] = ActiveUsers() }, token, cancellationToken),
                PostAsync($"{DataApi}{propertyId}:runRealtimeReport", new JsonObject { ["dimensions"] = new JsonArray(new JsonObject { ["name"] = "country" }), ["metrics"] = ActiveUsers(), ["orderBys"] = new JsonArray(MostUsers()), ["limit"] = Top }, token, cancellationToken));
            var reports = answers[0]["reports"]?.AsArray();
            var people = answers[1]["reports"]?.AsArray();
            var realtime = answers[2];
            if (reports is not { Count: 4 } || people is not { Count: 3 }) return (false, Empty);

            var daily = Rows(reports[0]).Select(r => new SiteDay(DateOnly.ParseExact(r.Dimensions[0], "yyyyMMdd", CultureInfo.InvariantCulture), r.Metrics[0])).OrderBy(d => d.Date).ToList();
            var pages = Rows(reports[1]).Select(r => new SitePage(r.Dimensions[0], r.Metrics[0], r.Metrics[1])).ToList();
            var events = Rows(reports[2]).Select(r => new SiteEvent(r.Dimensions[0], r.Metrics[0])).ToList();
            var active = Rows(reports[3]).Select(r => r.Metrics[0]).FirstOrDefault();
            var now = Rows(realtime).Select(r => r.Metrics[0]).FirstOrDefault();
            var nowByCountry = Shares(answers[3]).OrderByDescending(c => c.Users).ToList();
            var countries = Shares(people[0]).ToList();
            var categories = Shares(people[1]).ToList();
            var sources = Rows(people[2]).Select(r => new SiteSource(r.Dimensions[0], r.Dimensions[1], r.Metrics[0])).ToList();
            var to = DayIn(reports[0]?["metadata"]?["timeZone"]?.GetValue<string>(), asked);
            return (true, new SiteAnalyticsReport(now, active, daily, pages, events, to.AddDays(1 - days), to, nowByCountry, countries, categories, sources));
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or FormatException or InvalidOperationException or TokenResponseException or TaskCanceledException)
        {
            logger.LogWarning("Google Analytics did not answer: {Error}", e.GetType().Name);
            return (false, Empty);
        }
    }

    private static readonly SiteAnalyticsReport Empty = new(0, 0, [], [], [], default, default, [], [], [], []);

    private static JsonObject MostUsers() => new() { ["metric"] = new JsonObject { ["metricName"] = "activeUsers" }, ["desc"] = true };

    private static JsonArray ActiveUsers() => new(new JsonObject { ["name"] = "activeUsers" });

    private static IEnumerable<SiteShare> Shares(JsonNode? report) => Rows(report).Select(r => new SiteShare(r.Dimensions[0], r.Metrics[0]));

    /// <summary>
    /// The day it was, when the window was asked, where the property counts its days: what Google's "today" meant for that read;
    /// UTC when the report does not say.
    /// </summary>
    private static DateOnly DayIn(string? timeZone, DateTimeOffset asked)
    {
        var zone = timeZone is { Length: > 0 } && TimeZoneInfo.TryFindSystemTimeZoneById(timeZone, out var found) ? found : TimeZoneInfo.Utc;
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(asked, zone).DateTime);
    }

    private static JsonObject Report(JsonArray window, string[] dimensions, string[] metrics, JsonObject? orderBy, int? limit)
    {
        var report = new JsonObject
        {
            ["dateRanges"] = window.DeepClone(),
            ["metrics"] = new JsonArray(metrics.Select(m => (JsonNode)new JsonObject { ["name"] = m }).ToArray())
        };
        if (dimensions.Length > 0) report["dimensions"] = new JsonArray(dimensions.Select(d => (JsonNode)new JsonObject { ["name"] = d }).ToArray());
        if (orderBy is not null) report["orderBys"] = new JsonArray(orderBy);
        if (limit is { } top) report["limit"] = top;
        return report;
    }

    private async Task<JsonNode> PostAsync(string url, JsonObject body, string token, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await http.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode) throw new HttpRequestException($"Google Analytics answered {(int)response.StatusCode}.");
        return JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken)) ?? throw new JsonException("An empty answer.");
    }

    private sealed record Row(IReadOnlyList<string> Dimensions, IReadOnlyList<long> Metrics);

    /// <summary>A report with no rows has no `rows` at all: an honest empty answer.</summary>
    private static IEnumerable<Row> Rows(JsonNode? report) =>
        (report?["rows"]?.AsArray() ?? []).Select(row => new Row(
            (row?["dimensionValues"]?.AsArray() ?? []).Select(v => v?["value"]?.GetValue<string>() ?? string.Empty).ToList(),
            (row?["metricValues"]?.AsArray() ?? []).Select(v => long.Parse(v?["value"]?.GetValue<string>() ?? "0", CultureInfo.InvariantCulture)).ToList()));
}
