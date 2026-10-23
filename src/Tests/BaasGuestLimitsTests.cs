using Contracts.Model.Accounting;
using Microsoft.AspNetCore.Hosting;
using Services;
using System.Net;
using System.Net.Http.Headers;
using Tests.Fakes;

namespace Tests;

/// <summary>
/// A guest's limits on the BaaS, the BEST shared scope (Synion.Docs#4, Copilot's review of Synion.Api#70): the guest's
/// token is read before the limiter, so guest-read counts per link AND viewer; and a guest, whose token names the account
/// that shared the project, is counted by its address in the global limiter, never on that account's allowance.
/// </summary>
[TestFixture]
public class BaasGuestLimitsTests
{
    private const string Tenant = "tenant-guest-limits";
    private const string ApiKey = "tenant-guest-limits-secret-key";
    private const string ProjectA = "cccccccc-1111-4000-8000-000000000001";
    private const string ProjectB = "cccccccc-1111-4000-8000-000000000002";
    private const string ShareA = "eeeeeeee-1111-4000-8000-00000000aaaa";
    private const string ShareB = "eeeeeeee-1111-4000-8000-00000000bbbb";
    private const string Viewer = "198.51.100.7", Other = "203.0.113.9";

    private static FakeDataReader Seed() => new()
    {
        FakeUserProfile = new UserProfile { Id = Tenant, LicenseName = "Beta", Email = "a@example.com", Hash = Api.Baas.Auth.AuthConstants.Sha256Hex(ApiKey) },
        Projects =
        [
            new Contracts.Model.Composing.ProjectDto { Id = ProjectA, TenantId = Tenant, Name = "Acme Cloud", StartedAt = DateTime.UtcNow.AddDays(-2), UpdatedAt = DateTime.UtcNow },
            new Contracts.Model.Composing.ProjectDto { Id = ProjectB, TenantId = Tenant, Name = "Other Product", StartedAt = DateTime.UtcNow.AddDays(-1), UpdatedAt = DateTime.UtcNow }
        ],
        Shares =
        [
            new ShareDto { Id = ShareA, TenantId = Tenant, ProjectId = ProjectA, CreatedAt = DateTime.UtcNow.AddHours(-1), ExpiresAt = DateTime.UtcNow.AddDays(29) },
            new ShareDto { Id = ShareB, TenantId = Tenant, ProjectId = ProjectB, CreatedAt = DateTime.UtcNow.AddHours(-1), ExpiresAt = DateTime.UtcNow.AddDays(29) }
        ]
    };

    private static string Token(string project, string share) =>
        GuestAccessToken.Issue(Tenant, project, share, DateTime.UtcNow.AddDays(29), BaasServerFactory.SharingSecret);

    private static async Task<HttpStatusCode> Get(BaasServerFactory factory, string path, string viewer, string? bearer = null, string? apiKey = null)
    {
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("X-Forwarded-For", viewer);
        if (bearer is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (apiKey is not null) request.Headers.Add(Api.Baas.Auth.AuthConstants.ApiKeyHeaderName, apiKey);
        return (await client.SendAsync(request)).StatusCode;
    }

    [Test]
    public async Task One_viewer_reading_two_links_spends_one_allowance_per_link()
    {
        using var factory = new LimitedFactory(Seed(), guestReads: 2, global: 100);
        string a = Token(ProjectA, ShareA), b = Token(ProjectB, ShareB);

        Assert.That(await Get(factory, "/api/best/shared", Viewer, a), Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await Get(factory, "/api/best/shared", Viewer, a), Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await Get(factory, "/api/best/shared", Viewer, a), Is.EqualTo(HttpStatusCode.TooManyRequests), "the viewer spent this link's allowance");
        Assert.That(await Get(factory, "/api/best/shared", Viewer, b), Is.EqualTo(HttpStatusCode.OK), "the other link is a window of its own");
        Assert.That(await Get(factory, $"/api/best/shares/{ShareA}", Other, a), Is.EqualTo(HttpStatusCode.OK), "and another viewer of the first link still reads it");
    }

    [Test]
    public async Task A_guest_spends_its_own_addresses_allowance_never_the_sharing_accounts()
    {
        using var factory = new LimitedFactory(Seed(), guestReads: 100, global: 3);
        var a = Token(ProjectA, ShareA);

        for (var i = 0; i < 3; i++)
            Assert.That(await Get(factory, "/api/best/shared", Viewer, a), Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await Get(factory, "/api/best/shared", Viewer, a), Is.EqualTo(HttpStatusCode.TooManyRequests), "the guest's address spent its global allowance");
        Assert.That(await Get(factory, $"/api/best/tenants/{Tenant}/queries/get-tenant-profile", Viewer, apiKey: ApiKey), Is.EqualTo(HttpStatusCode.OK),
            "the account that shared the project still has its own, from the same address");
    }

    private sealed class LimitedFactory(FakeDataReader reader, int guestReads, int global) : BaasServerFactory(reader)
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("RateLimit:GuestReadPermitLimit", guestReads.ToString());
            builder.UseSetting("RateLimit:GlobalPermitLimit", global.ToString());
        }
    }
}
