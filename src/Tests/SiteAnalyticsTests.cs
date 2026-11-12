using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Windlet.Analytics;
using Windlet.Contracts;
using Windlet.Services;
using Windlet.Services.Queries;

namespace Windlet.Tests;

[TestFixture]
public class SiteAnalyticsTests
{
    private sealed class FakeAnalytics : ISiteAnalytics
    {
        public bool Answers = true;
        public int? Days;

        public Task<(bool Success, SiteAnalyticsReport Report)> TryReadAsync(int days, CancellationToken cancellationToken)
        {
            Days = days;
            return Task.FromResult((Answers, new SiteAnalyticsReport(2, 40,
                [new SiteDay(new DateOnly(2026, 11, 11), 12), new SiteDay(new DateOnly(2026, 11, 12), 28)],
                [new SitePage("/docs/[slug]", 50, 20)], [new SiteEvent("page_view", 90)], new DateOnly(2026, 11, 6), new DateOnly(2026, 11, 12),
                [new SiteShare("Italy", 1)], [new SiteShare("Italy", 30), new SiteShare("Germany", 10)], [new SiteShare("desktop", 31)],
                [new SiteSource("Organic Search", "google", 22)])));
        }
    }

    private static (IQueryEndpoint Endpoint, FakeAnalytics Analytics) Bench()
    {
        var analytics = new FakeAnalytics();
        var endpoint = new QueryEndpoint();
        SiteAnalyticsQueries.RegisterPlatform(endpoint, analytics);
        return (endpoint, analytics);
    }

    private static Task<QueryResult> Read(IQueryEndpoint endpoint, string lane, params (string Key, string Value)[] parameters) =>
        endpoint.ExecuteAsync("platform-001", SiteAnalyticsQueries.Schema, parameters.ToDictionary(p => p.Key, p => (string?)p.Value), lane);

    [Test]
    public void It_is_on_the_admin_lane_and_not_on_an_accounts()
    {
        var (endpoint, _) = Bench();
        Assert.That(endpoint.GetCatalogue("platform-001", "https://x", QueryLanes.Admin).Select(q => q.Schema), Does.Contain(SiteAnalyticsQueries.Schema));
        Assert.That(endpoint.GetCatalogue("acc-1", "https://x", QueryLanes.Tenant).Select(q => q.Schema), Does.Not.Contain(SiteAnalyticsQueries.Schema));
        Assert.That(endpoint.GetSchema(SiteAnalyticsQueries.Schema, "1.0", QueryLanes.Tenant), Is.Null);
    }

    [Test]
    public async Task An_account_reading_it_is_refused()
    {
        var (endpoint, analytics) = Bench();
        var result = await Read(endpoint, QueryLanes.Tenant);
        Assert.That(result.ErrorCode, Is.Not.Null);
        Assert.That(analytics.Days, Is.Null, "the provider is never asked for an account");
    }

    [Test]
    public async Task It_answers_the_window_in_snake_case_and_reads_30_days_by_default()
    {
        var (endpoint, analytics) = Bench();
        var result = await Read(endpoint, QueryLanes.Admin);
        Assert.That(result.ErrorCode, Is.Null);
        Assert.That(analytics.Days, Is.EqualTo(30));
        var json = JsonNode.Parse(JsonSerializer.Serialize(result.Data))!;
        Assert.That(json["realtime_users"]!.GetValue<long>(), Is.EqualTo(2));
        Assert.That(json["active_users"]!.GetValue<long>(), Is.EqualTo(40));
        Assert.That(json["daily"]![1]!["date"]!.GetValue<string>(), Is.EqualTo("2026-11-12"));
        Assert.That(json["from"]!.GetValue<string>(), Is.EqualTo("2026-11-06"));
        Assert.That(json["to"]!.GetValue<string>(), Is.EqualTo("2026-11-12"));
        Assert.That(json["top_pages"]![0]!["path"]!.GetValue<string>(), Is.EqualTo("/docs/[slug]"));
        Assert.That(json["top_events"]![0]!["count"]!.GetValue<long>(), Is.EqualTo(90));
        Assert.That(json["realtime_countries"]!.ToJsonString(), Is.EqualTo("""[{"country":"Italy","users":1}]"""));
        Assert.That(json["countries"]![1]!.ToJsonString(), Is.EqualTo("""{"country":"Germany","users":10}"""));
        Assert.That(json["device_categories"]!.ToJsonString(), Is.EqualTo("""[{"category":"desktop","users":31}]"""));
        Assert.That(json["sources"]!.ToJsonString(), Is.EqualTo("""[{"channel":"Organic Search","source":"google","users":22}]"""));
    }

    [TestCase("7", 7)]
    [TestCase("90", 90)]
    public async Task It_reads_the_window_asked(string raw, int days)
    {
        var (endpoint, analytics) = Bench();
        await Read(endpoint, QueryLanes.Admin, ("days", raw));
        Assert.That(analytics.Days, Is.EqualTo(days));
    }

    [TestCase("14")]
    [TestCase("week")]
    public async Task Another_window_is_refused_in_words(string raw)
    {
        var (endpoint, analytics) = Bench();
        var result = await Read(endpoint, QueryLanes.Admin, ("days", raw));
        Assert.That(result.ErrorCode, Is.Not.Null);
        Assert.That(result.ErrorMessage, Does.Contain("days"));
        Assert.That(analytics.Days, Is.Null);
    }

    [Test]
    public async Task A_provider_that_does_not_answer_is_a_503_never_zero_visits()
    {
        var (endpoint, analytics) = Bench();
        analytics.Answers = false;
        var result = await Read(endpoint, QueryLanes.Admin);
        Assert.That(result.Status, Is.EqualTo(503));
        Assert.That(result.ErrorCode, Is.EqualTo("ANALYTICS_UNAVAILABLE"));
    }

    private sealed class Wire(Func<HttpRequestMessage, string, HttpResponseMessage> answer) : HttpMessageHandler
    {
        private readonly List<(string Url, string? Auth, JsonNode Body)> sent = [];

        public IReadOnlyList<(string Url, string? Auth, JsonNode Body)> Sent
        {
            get { lock (sent) return [.. sent]; }
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            lock (sent) sent.Add((request.RequestUri!.ToString(), request.Headers.Authorization?.ToString(), JsonNode.Parse(body)!));
            return answer(request, body);
        }
    }

    private static bool AsksVisitors(string body) => body.Contains("\"country\"") || body.Contains("\"deviceCategory\"");

    private static Wire Answering(string visits = Batch, string visitors = Visitors, string now = "{}", string nowByCountry = "{}") =>
        new((request, body) => request.RequestUri!.AbsolutePath.EndsWith(":batchRunReports")
            ? Json(AsksVisitors(body) ? visitors : visits)
            : Json(AsksVisitors(body) ? nowByCountry : now));

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private const string Batch = """
        {"reports":[
          {"rows":[{"dimensionValues":[{"value":"20261112"}],"metricValues":[{"value":"28"}]},{"dimensionValues":[{"value":"20261111"}],"metricValues":[{"value":"12"}]}],"metadata":{"timeZone":"America/Los_Angeles"}},
          {"rows":[{"dimensionValues":[{"value":"/docs/[slug]"}],"metricValues":[{"value":"50"},{"value":"20"}]}]},
          {"rows":[{"dimensionValues":[{"value":"page_view"}],"metricValues":[{"value":"90"}]}]},
          {"rows":[{"metricValues":[{"value":"40"}]}]}
        ]}
        """;

    private const string Visitors = """
        {"reports":[
          {"rows":[{"dimensionValues":[{"value":"Italy"}],"metricValues":[{"value":"30"}]},{"dimensionValues":[{"value":"Germany"}],"metricValues":[{"value":"10"}]}]},
          {"rows":[{"dimensionValues":[{"value":"desktop"}],"metricValues":[{"value":"31"}]},{"dimensionValues":[{"value":"mobile"}],"metricValues":[{"value":"9"}]}]},
          {"rows":[{"dimensionValues":[{"value":"Organic Search"},{"value":"google"}],"metricValues":[{"value":"22"}]},{"dimensionValues":[{"value":"Referral"},{"value":"news.ycombinator.com"}],"metricValues":[{"value":"8"}]}]}
        ]}
        """;

    private const string NoVisits = """{"reports":[{},{},{},{}]}""";
    private const string NoVisitors = """{"reports":[{},{},{}]}""";

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static readonly DateTimeOffset EarlyOnTheThirteenthUtc = new(2026, 11, 13, 3, 0, 0, TimeSpan.Zero);

    private static GoogleSiteAnalytics Google(Wire wire) =>
        new(new HttpClient(wire), "564000215", _ => Task.FromResult("tok"), NullLogger<GoogleSiteAnalytics>.Instance, new Clock(EarlyOnTheThirteenthUtc));

    [Test]
    public async Task Google_is_asked_for_the_property_with_the_token_and_its_answer_is_read()
    {
        var wire = Answering(now: """{"rows":[{"metricValues":[{"value":"3"}]}]}""",
            nowByCountry: """{"rows":[{"dimensionValues":[{"value":"Germany"}],"metricValues":[{"value":"1"}]},{"dimensionValues":[{"value":"Italy"}],"metricValues":[{"value":"2"}]}]}""");
        var (read, report) = await Google(wire).TryReadAsync(7, CancellationToken.None);

        Assert.That(read, Is.True);
        Assert.That(wire.Sent.Select(s => s.Url), Is.EquivalentTo(new[]
        {
            "https://analyticsdata.googleapis.com/v1beta/properties/564000215:batchRunReports",
            "https://analyticsdata.googleapis.com/v1beta/properties/564000215:batchRunReports",
            "https://analyticsdata.googleapis.com/v1beta/properties/564000215:runRealtimeReport",
            "https://analyticsdata.googleapis.com/v1beta/properties/564000215:runRealtimeReport"
        }));
        Assert.That(wire.Sent.Select(s => s.Auth), Is.All.EqualTo("Bearer tok"));
        var asked = wire.Sent.Where(s => s.Url.EndsWith(":batchRunReports")).SelectMany(s => s.Body["requests"]!.AsArray()).ToList();
        Assert.That(asked.Select(r => r!["dateRanges"]![0]!["startDate"]!.GetValue<string>()), Is.All.EqualTo("6daysAgo"), "7 days end today, so they start 6 days ago");
        Assert.That(wire.Sent.Select(s => s.Body.ToJsonString()), Has.None.Contains("\"city\"").And.None.Contains("\"region\""), "a place is asked as a country, never finer");
        var nowByCountry = wire.Sent.Single(s => s.Url.EndsWith(":runRealtimeReport") && s.Body["dimensions"] is not null).Body;
        Assert.That(nowByCountry["orderBys"]![0]!["metric"]!["metricName"]!.GetValue<string>(), Is.EqualTo("activeUsers"), "Google cuts at 10 after ordering, so the 10 are the busiest");
        Assert.That(nowByCountry["orderBys"]![0]!["desc"]!.GetValue<bool>(), Is.True);
        Assert.That(report.RealtimeCountries, Is.EqualTo(new[] { new SiteShare("Italy", 2), new SiteShare("Germany", 1) }), "most visitors first");
        Assert.That(report.Countries, Is.EqualTo(new[] { new SiteShare("Italy", 30), new SiteShare("Germany", 10) }));
        Assert.That(report.DeviceCategories, Is.EqualTo(new[] { new SiteShare("desktop", 31), new SiteShare("mobile", 9) }));
        Assert.That(report.Sources, Is.EqualTo(new[] { new SiteSource("Organic Search", "google", 22), new SiteSource("Referral", "news.ycombinator.com", 8) }));
        Assert.That(report.RealtimeUsers, Is.EqualTo(3));
        Assert.That(report.ActiveUsers, Is.EqualTo(40));
        Assert.That(report.Daily.Select(d => d.Date), Is.EqualTo(new[] { new DateOnly(2026, 11, 11), new DateOnly(2026, 11, 12) }), "days in order");
        Assert.That(report.TopPages.Single(), Is.EqualTo(new SitePage("/docs/[slug]", 50, 20)));
        Assert.That(report.TopEvents.Single(), Is.EqualTo(new SiteEvent("page_view", 90)));
        Assert.That((report.From, report.To), Is.EqualTo((new DateOnly(2026, 11, 6), new DateOnly(2026, 11, 12))),
            "03:00 UTC on the 13th is still the 12th in Los Angeles, the property's zone, so 7 days end on the 12th");
    }

    private sealed class Ticking(params DateTimeOffset[] reads) : TimeProvider
    {
        private int read;
        public override DateTimeOffset GetUtcNow() => reads[Math.Min(read++, reads.Length - 1)];
    }

    [Test]
    public async Task The_window_ends_on_the_day_it_was_asked_even_when_the_answer_comes_after_midnight()
    {
        var wire = Answering();
        var lastSecondOfThe12thInLosAngeles = new DateTimeOffset(2026, 11, 13, 7, 59, 59, TimeSpan.Zero);
        var google = new GoogleSiteAnalytics(new HttpClient(wire), "564000215", _ => Task.FromResult("tok"), NullLogger<GoogleSiteAnalytics>.Instance,
            new Ticking(lastSecondOfThe12thInLosAngeles, lastSecondOfThe12thInLosAngeles.AddMinutes(1)));
        var (_, report) = await google.TryReadAsync(7, CancellationToken.None);
        Assert.That(report.To, Is.EqualTo(new DateOnly(2026, 11, 12)));
    }

    [Test]
    public async Task A_report_that_names_no_time_zone_ends_on_todays_utc_date()
    {
        var wire = Answering(NoVisits, NoVisitors);
        var (_, report) = await Google(wire).TryReadAsync(30, CancellationToken.None);
        Assert.That((report.From, report.To), Is.EqualTo((new DateOnly(2026, 10, 15), new DateOnly(2026, 11, 13))));
    }

    [Test]
    public async Task A_property_with_no_visits_yet_is_an_honest_empty_answer()
    {
        var wire = Answering(NoVisits, NoVisitors);
        var (read, report) = await Google(wire).TryReadAsync(30, CancellationToken.None);
        Assert.That(read, Is.True);
        Assert.That((report.RealtimeUsers, report.ActiveUsers), Is.EqualTo((0L, 0L)));
        Assert.That(new object[] { report.Daily, report.TopPages, report.TopEvents, report.RealtimeCountries, report.Countries, report.DeviceCategories, report.Sources }, Is.All.Empty);
    }

    [Test]
    public async Task A_visitors_batch_that_comes_back_short_is_no_answer_never_an_empty_one()
    {
        var wire = Answering(visitors: """{"reports":[{},{}]}""");
        var (read, _) = await Google(wire).TryReadAsync(30, CancellationToken.None);
        Assert.That(read, Is.False);
    }

    [TestCase("not json")]
    [TestCase("{}")]
    [TestCase("""{"type":"service_account"}""")]
    [TestCase("""{"type":"service_account","client_email":"reader@x.iam.gserviceaccount.com","private_key":"not a key"}""")]
    public void A_key_that_is_not_a_service_accounts_leaves_the_query_off(string json) =>
        Assert.That(GoogleSiteAnalytics.TryTokenFrom(json), Is.Null);

    [Test]
    public void A_cut_or_non_RSA_private_key_leaves_the_query_off_and_the_host_up()
    {
        static string Key(string pem) => new JsonObject
        {
            ["type"] = "service_account",
            ["client_email"] = "reader@x.iam.gserviceaccount.com",
            ["private_key"] = pem,
            ["private_key_id"] = "k1",
            ["token_uri"] = "https://oauth2.googleapis.com/token"
        }.ToJsonString();
        using var ec = System.Security.Cryptography.ECDsa.Create();
        using var rsa = System.Security.Cryptography.RSA.Create(2048);
        var body = rsa.ExportPkcs8PrivateKeyPem().Split('\n').Where(l => !l.StartsWith("-----")).ToList();
        var cut = $"-----BEGIN PRIVATE KEY-----\n{string.Join('\n', body.Take(body.Count / 2))}\n-----END PRIVATE KEY-----";
        Assert.That(GoogleSiteAnalytics.TryTokenFrom(Key(ec.ExportPkcs8PrivateKeyPem())), Is.Null, "an EC key");
        Assert.That(GoogleSiteAnalytics.TryTokenFrom(Key(cut)), Is.Null, "a key cut mid-paste");
    }

    [Test]
    public void A_service_accounts_key_gives_a_token_source()
    {
        using var rsa = System.Security.Cryptography.RSA.Create(2048);
        var key = new JsonObject
        {
            ["type"] = "service_account",
            ["client_email"] = "reader@x.iam.gserviceaccount.com",
            ["private_key"] = rsa.ExportPkcs8PrivateKeyPem(),
            ["private_key_id"] = "k1",
            ["token_uri"] = "https://oauth2.googleapis.com/token"
        };
        Assert.That(GoogleSiteAnalytics.TryTokenFrom(key.ToJsonString()), Is.Not.Null);
    }

    [TestCase(HttpStatusCode.Forbidden)]
    [TestCase(HttpStatusCode.TooManyRequests)]
    public async Task A_refusal_from_Google_is_no_answer(HttpStatusCode status)
    {
        var wire = new Wire((_, _) => Json("""{"error":{"message":"no"}}""", status));
        var (read, _) = await Google(wire).TryReadAsync(30, CancellationToken.None);
        Assert.That(read, Is.False);
    }
}
