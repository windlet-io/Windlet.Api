using System.Text.Json;
using Contracts.Model;
using Contracts.Model.Accounting;
using Contracts.Model.Composing;
using Services;
using Services.Queries;
using Tests.Fakes;

namespace Tests;

/// <summary>
/// WHAT THE ACCOUNT HAS USED (Sudio.Docs#131): get-tenant-profile's usage, from the same counts the edge refuses on. Each daily limit on
/// a rolling 24 hours (used, the limit, what remains, when the next one frees up), and the finished video of this calendar month.
/// </summary>
public class UsageTests
{
    private const string Tenant = "6f2a1c4e-1111-4bbb-9ccc-000000000001";

    private static AssetDto Asset(string kind, DateTime created, string status = "ready", string source = "x", int? seconds = null, bool? drawsNothing = null, DateTime? ready = null) =>
        new() { Id = $"asset://{kind}/{Guid.NewGuid()}", TenantId = Tenant, ProjectId = "p", Kind = kind, Status = status, Source = source, CreatedAt = created, DurationSeconds = seconds, DrawsNothing = drawsNothing,
                ReadyAt = status == "ready" ? ready ?? created.AddMinutes(2) : null };

    /// <summary>Sharing is on (a signing secret is set), as it is on sudio.io.</summary>
    private static AppSettings Sharing() => new() { Sharing = new SharingSettings { TokenSigningSecret = "a-secret-for-the-tests-only-0123456789" } };

    private static async Task<JsonElement> Usage(FakeDataReader reader, AppSettings? settings = null)
    {
        var endpoint = new QueryEndpoint();
        TenantProfileQueries.RegisterWith(endpoint, reader, settings ?? Sharing());
        var result = await endpoint.ExecuteAsync(Tenant, "get-tenant-profile", new Dictionary<string, string?>());
        Assert.That(result.IsError, Is.False, result.ErrorMessage);
        return JsonSerializer.SerializeToElement(result.Data, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }).GetProperty("usage");
    }

    [Test]
    public async Task Get_tenant_profile_says_what_each_daily_limit_has_used_when_the_next_frees_up_and_this_months_finished_video()
    {
        var now = DateTime.UtcNow;
        var month = new DateTime(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        var reader = new FakeDataReader { FakeUserProfile = new UserProfile { Id = Tenant, LicenseName = "Beta", Email = "a@example.com", FeatureSettingsJson = "{\"storyboards\":{\"boardsPerDay\":\"3\"}}" } };
        var oldestBoard = now.AddHours(-20);
        reader.Assets.AddRange([
            Asset("storyboard", oldestBoard), Asset("storyboard", now.AddHours(-2)),
            Asset("storyboard", now.AddHours(-1), drawsNothing: true),                       // a change of words: not one of the day's boards
            Asset("storyboard", now.AddHours(-30)),                                          // yesterday's: out of the window
            Asset("film", now.AddHours(-5)),
            Asset("transcript", now.AddHours(-3)),
            Asset("render", month.AddMinutes(1).Max(now.AddMinutes(-30)), source: "renderer", seconds: 90),
            Asset("render", now.AddMinutes(-10), source: "renderer", seconds: 30),
            Asset("render", now.AddMinutes(-9), status: "failed", source: "renderer"),       // no video
            Asset("render", now.AddMinutes(-8), source: "upload", seconds: 600),            // brought in: not the studio's cut
            Asset("render", month.AddDays(-2), source: "renderer", seconds: 999),            // last month
            Asset("render", month.AddMinutes(-1).Max(now.AddDays(-40)), source: "renderer", seconds: 15, ready: month.AddMinutes(4).Min(now))  // asked last month, finished this one
        ]);
        reader.Shares.AddRange([
            new ShareDto { Id = "s1", TenantId = Tenant, ProjectId = "p", CreatedAt = now.AddHours(-4), SentToJson = JsonSerializer.Serialize(new[] { new ShareSendDto { Email = "x@example.com", At = now.AddHours(-4), SendId = "1" } }) },
            new ShareDto { Id = "s2", TenantId = Tenant, ProjectId = "p", CreatedAt = now.AddHours(-1), Status = ShareStatus.Revoked }
        ]);

        var usage = await Usage(reader);
        var rows = usage.GetProperty("limits").EnumerateArray().ToDictionary(l => l.GetProperty("name").GetString()!);
        Assert.That(rows.Keys, Is.EqualTo(new[] { "boardsPerDay", "filmsPerDay", "sharesPerDay", "sendsPerDay", "transcriptsPerDay" }));
        static (int Used, int Limit, int Remaining) Of(JsonElement l) => (l.GetProperty("used").GetInt32(), l.GetProperty("limit").GetInt32(), l.GetProperty("remaining").GetInt32());
        Assert.That(Of(rows["boardsPerDay"]), Is.EqualTo((2, 3, 1)), "the account's own setting; a version that drew nothing and yesterday's board are not counted");
        Assert.That(rows["boardsPerDay"].GetProperty("nextFreeAt").GetDateTime(), Is.EqualTo(oldestBoard.AddDays(1)).Within(TimeSpan.FromSeconds(1)), "when the oldest counted board leaves the 24 hours");
        Assert.That(Of(rows["filmsPerDay"]), Is.EqualTo((1, 5, 4)));
        Assert.That(Of(rows["sharesPerDay"]), Is.EqualTo((1, 20, 19)), "a revoked link is not counted, as share-production counts");
        Assert.That(Of(rows["sendsPerDay"]), Is.EqualTo((1, 20, 19)));
        Assert.That(Of(rows["transcriptsPerDay"]), Is.EqualTo((1, 20, 19)));
        Assert.That(usage.GetProperty("window").GetString(), Does.StartWith("rolling 24 hours"));

        var video = usage.GetProperty("finishedVideo");
        Assert.That((video.GetProperty("renders").GetInt32(), video.GetProperty("seconds").GetInt32(), video.GetProperty("minutes").GetDouble()), Is.EqualTo((3, 135, 2.3)),
            "the studio's cuts that finished this month, by when they finished: not a failed one, not a video brought in, not last month's");

        var quiet = await Usage(new FakeDataReader { FakeUserProfile = new UserProfile { Id = Tenant, LicenseName = "Beta" } });
        Assert.That(quiet.GetProperty("limits").EnumerateArray().All(l => l.GetProperty("used").GetInt32() == 0 && l.GetProperty("nextFreeAt").ValueKind == JsonValueKind.Null), Is.True, "nothing counted: nothing to wait for");

        var off = await Usage(reader, new AppSettings());
        Assert.That(off.GetProperty("limits").EnumerateArray().Select(l => l.GetProperty("name").GetString()), Is.EqualTo(new[] { "boardsPerDay", "filmsPerDay", "transcriptsPerDay" }),
            "with sharing off there are no video links to count");
    }

    [Test]
    public async Task Past_the_limit_the_next_one_frees_up_when_enough_have_left_and_an_unreadable_count_is_said_never_left_off()
    {
        var now = DateTime.UtcNow;
        // Five boards used, and the setting lowered to 3 since: one more fits once three have left, so the third oldest decides.
        var reader = new FakeDataReader { FakeUserProfile = new UserProfile { Id = Tenant, LicenseName = "Beta", FeatureSettingsJson = "{\"storyboards\":{\"boardsPerDay\":\"3\"}}" } };
        var made = new[] { -20, -15, -10, -5, -1 }.Select(h => now.AddHours(h)).ToArray();
        reader.Assets.AddRange(made.Select(t => Asset("storyboard", t)));

        var boards = (await Usage(reader)).GetProperty("limits").EnumerateArray().Single(l => l.GetProperty("name").GetString() == "boardsPerDay");
        Assert.That((boards.GetProperty("used").GetInt32(), boards.GetProperty("limit").GetInt32(), boards.GetProperty("remaining").GetInt32()), Is.EqualTo((5, 3, 0)), "used is said as it is, above the limit");
        Assert.That(boards.GetProperty("nextFreeAt").GetDateTime(), Is.EqualTo(made[2].AddDays(1)).Within(TimeSpan.FromSeconds(1)), "not when the oldest leaves: 4 of 3 would still be too many");
        Assert.That(boards.GetProperty("note").GetString(), Does.Contain("realistic board counts two"));

        reader.FailStoryboardRead = true;
        Assert.That((await Usage(reader)).ValueKind, Is.EqualTo(JsonValueKind.Null), "a count that cannot be read makes the usage unread, never a card without that limit");
    }
}

internal static class UsageTestDates
{
    public static DateTime Max(this DateTime a, DateTime b) => a > b ? a : b;
    public static DateTime Min(this DateTime a, DateTime b) => a < b ? a : b;
}
