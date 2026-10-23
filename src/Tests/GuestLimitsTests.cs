using Contracts.Model.Accounting;
using Microsoft.AspNetCore.Hosting;
using Services;
using System.Net;
using System.Net.Http.Headers;
using Tests.Fakes;

namespace Tests;

/// <summary>
/// A guest's limits on the Api host now that each viewer's own address reaches it (Synion.Docs#4): reads are counted per
/// link AND viewer, and refused tokens block that address on the guest surface only. Over the real pipeline: the
/// forwarded-headers step, the guest scheme, the throttle, the limiter and SharedController.
/// </summary>
[TestFixture]
public class GuestLimitsTests
{
    private const string Tenant = "6f2a1c4e-2222-4bbb-9ccc-000000000001";
    private const string ProjectA = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c41";
    private const string ProjectB = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c42";
    private const string ShareA = "eeeeeeee-2222-4000-8000-000000000001";
    private const string ShareB = "eeeeeeee-2222-4000-8000-000000000002";
    private const string Noisy = "198.51.100.7", Other = "203.0.113.9", Owner = "192.0.2.44";

    private static FakeDataReader Seed() => new()
    {
        FakeUserProfile = new UserProfile { Id = Tenant, LicenseName = "Beta", Email = "a@example.com" },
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

    private static string Token(string project, string share, string secret = ApiServerFactory.Secret) =>
        GuestAccessToken.Issue(Tenant, project, share, DateTime.UtcNow.AddDays(29), secret);

    private static async Task<HttpResponseMessage> Get(ApiServerFactory factory, string path, string viewer, string? bearer = null)
    {
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("X-Forwarded-For", viewer);
        if (bearer is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return await client.SendAsync(request);
    }

    [Test]
    public async Task A_guests_reads_are_counted_per_link_and_viewer_so_one_noisy_viewer_holds_back_nobody_else()
    {
        using var factory = new LimitedFactory(Seed(), guestReads: 3, refusedTokens: 100);
        string a = Token(ProjectA, ShareA), b = Token(ProjectB, ShareB);

        for (var i = 0; i < 3; i++)
            Assert.That((await Get(factory, "/api/synion/shared/share", Noisy, a)).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That((await Get(factory, "/api/synion/shared/share", Noisy, a)).StatusCode, Is.EqualTo(HttpStatusCode.TooManyRequests), "the noisy viewer is held back");
        Assert.That((await Get(factory, "/api/synion/shared/share", Other, a)).StatusCode, Is.EqualTo(HttpStatusCode.OK), "another viewer of the same link still reads");
        Assert.That((await Get(factory, "/api/synion/shared/share", Noisy, b)).StatusCode, Is.EqualTo(HttpStatusCode.OK), "and the noisy viewer still reads another link");
    }

    [Test]
    public async Task Refused_guest_tokens_block_that_address_on_the_guest_surface_only()
    {
        using var factory = new LimitedFactory(Seed(), guestReads: 100, refusedTokens: 3);
        var forged = Token(ProjectA, ShareA, secret: "not-the-signing-secret");
        var valid = Token(ProjectA, ShareA);

        // An owner whose session lapsed: 401s outside the guest surface never count towards it.
        for (var i = 0; i < 5; i++)
            Assert.That((await Get(factory, $"/api/synion/tenants/{Tenant}/projects", Owner)).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That((await Get(factory, "/api/synion/shared/share", Owner, valid)).StatusCode, Is.EqualTo(HttpStatusCode.OK), "the owner's own 401s are not guest refusals");

        for (var i = 0; i < 3; i++)
            Assert.That((await Get(factory, "/api/synion/shared/share", Noisy, forged)).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        var blocked = await Get(factory, "/api/synion/shared/share", Noisy, valid);
        Assert.That(blocked.StatusCode, Is.EqualTo(HttpStatusCode.TooManyRequests), "three refused tokens block that address, a valid token included");
        Assert.That(blocked.Headers.RetryAfter, Is.Not.Null);

        Assert.That((await Get(factory, "/api/synion/shared/share", Other, valid)).StatusCode, Is.EqualTo(HttpStatusCode.OK), "another address is not blocked");
        Assert.That((await Get(factory, $"/api/synion/tenants/{Tenant}/projects", Noisy)).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), "the blocked address keeps the rest of the host: its answer there is the usual one, not 429");
    }

    private sealed class LimitedFactory(FakeDataReader reader, int guestReads, int refusedTokens) : ApiServerFactory(reader)
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("RateLimit:GuestReadPermitLimit", guestReads.ToString());
            builder.UseSetting("RateLimit:AuthFailPermitLimit", refusedTokens.ToString());
        }
    }
}
