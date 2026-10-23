using CloudEventData;
using Contracts.Model;
using Contracts.Model.Accounting;
using Services;
using Services.Queries;
using System.Text.Json;
using System.Text.Json.Nodes;
using Tests.Fakes;

namespace Tests;

/// <summary>Sharing a project by link (2026-09-15): the token, the trimmed wire, the edge's refusals, the owner's list.</summary>
[TestFixture]
public class SharingTests
{
    private const string Tenant = "6f2a1c4e-1111-4bbb-9ccc-000000000001";
    private const string Project = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f";
    private const string Share = "eeeeeeee-0000-4000-8000-000000000001";
    private const string Secret = "unit-test-signing-secret";

    [Test]
    public void A_guest_token_round_trips_and_refuses_tampering_expiry_and_a_foreign_prefix()
    {
        var expires = DateTime.UtcNow.AddDays(3);
        var token = GuestAccessToken.Issue(Tenant, Project, Share, expires, Secret);
        Assert.That(token, Does.StartWith("gt1."));
        Assert.That(GuestAccessToken.LooksLikeToken(token), Is.True);
        Assert.That(GuestAccessToken.TryValidate(token, Secret, DateTimeOffset.UtcNow, out var grant), Is.True);
        Assert.That((grant.TenantId, grant.ProjectId, grant.ShareId), Is.EqualTo((Tenant, Project, Share)));
        Assert.That(grant.ExpiresAt.UtcDateTime, Is.EqualTo(expires).Within(TimeSpan.FromSeconds(1)));

        Assert.That(GuestAccessToken.TryValidate(token, "another-secret", DateTimeOffset.UtcNow, out _), Is.False, "another host's secret");
        Assert.That(GuestAccessToken.TryValidate(token, Secret, DateTimeOffset.UtcNow.AddDays(4), out _), Is.False, "past the share's expiry");
        var parts = token.Split('.');
        Assert.That(GuestAccessToken.TryValidate($"{parts[0]}.{parts[1]}x.{parts[2]}", Secret, DateTimeOffset.UtcNow, out _), Is.False, "a changed payload");
        // Changed for certain: the FIRST character, all six of whose bits count. Overwriting the tail with "AA" left the signature
        // unchanged whenever it already ended that way, and the pipeline failed about once in a few hundred runs (2026-09-18).
        var forged = (parts[2][0] == 'A' ? 'B' : 'A') + parts[2][1..];
        Assert.That(GuestAccessToken.TryValidate($"{parts[0]}.{parts[1]}.{forged}", Secret, DateTimeOffset.UtcNow, out _), Is.False, "a changed signature");
        Assert.That(GuestAccessToken.TryValidate(token.Replace("gt1.", "bt1."), Secret, DateTimeOffset.UtcNow, out _), Is.False);
        Assert.That(GuestAccessToken.TryValidate(null, Secret, DateTimeOffset.UtcNow, out _), Is.False);
        Assert.That(GuestAccessToken.TryValidate(token, "", DateTimeOffset.UtcNow, out _), Is.False, "no secret = the lane is off, whatever the token says");
        Assert.That(GuestAccessToken.LooksLikeToken("gt1.abc"), Is.False);
        Assert.That(GuestAccessToken.LooksLikeToken("gt1.ab c.def"), Is.False);
    }

    [Test]
    public void The_guest_wire_drops_the_owners_and_the_agents_fields_at_every_depth_and_keeps_the_rest()
    {
        var node = GuestWire.Trim(new
        {
            id = Project, pageUrl = "https://synion.io/tenants/t/projects/p", name = "Acme", accent = "#2563eb",
            assets = new object[]
            {
                new { id = "asset://capture/1", uploadUrl = "https://minio/put", uploadUrlExpiresAt = DateTime.UtcNow, sourceUrl = "https://x/y?token=1", downloadUrl = "https://minio/get", steps = new[] { new { index = 0, pageUrl = "https://acme.io" } } },
                new { id = "asset://render/2", externalUrl = "https://youtube.com/watch", externalId = "abc", captionsUrl = "https://minio/srt" }
            },
            script = new { id = "s", intent = "show sign-in", scenes = new[] { new { index = 0, narration = "We open the site." } } }
        })!;
        var json = node.ToJsonString();
        foreach (var dropped in GuestWire.Dropped)
            Assert.That(json, Does.Not.Contain($"\"{dropped}\""), dropped);
        Assert.That(node["name"]!.GetValue<string>(), Is.EqualTo("Acme"));
        Assert.That(node["accent"]!.GetValue<string>(), Is.EqualTo("#2563eb"), "the brand kit is the product's public identity");
        Assert.That(node["assets"]![0]!["downloadUrl"]!.GetValue<string>(), Is.EqualTo("https://minio/get"), "a ready asset's download is the same capability the owner receives");
        Assert.That(node["assets"]![1]!["captionsUrl"]!.GetValue<string>(), Is.EqualTo("https://minio/srt"));
        Assert.That(node["script"]!["scenes"]![0]!["narration"]!.GetValue<string>(), Is.EqualTo("We open the site."));
        Assert.That(GuestWire.Trim(null), Is.Null);
    }

    private static CloudEventRequest ShareCe(string? shareId = null, string? project = Project, object? ttl = null, string tenant = Tenant)
    {
        var data = new JsonObject { ["CorrelationId"] = shareId ?? Guid.NewGuid().ToString(), ["TenantId"] = tenant, ["ProjectId"] = project, ["Label"] = "Marta" };
        if (ttl is not null) data["TtlDays"] = JsonValue.Create(ttl);
        return new CloudEventRequest { Id = Guid.NewGuid().ToString(), Type = "ShareProject", Source = new Uri("accounting", UriKind.Relative), DataContentType = "application/json", DataSchema = new Uri("share-project/1.0", UriKind.Relative), Data = data };
    }

    [Test]
    public async Task Share_project_is_refused_when_the_lane_is_off_the_project_is_missing_or_archived_the_ttl_is_out_of_bounds_the_id_is_taken_or_the_day_is_full()
    {
        const string archived = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c40";
        var reader = new FakeDataReader();
        reader.Projects.Add(new Contracts.Model.Composing.ProjectDto { Id = Project, TenantId = Tenant, Name = "Acme", Status = "active" });
        reader.Projects.Add(new Contracts.Model.Composing.ProjectDto { Id = archived, TenantId = Tenant, Name = "Old", Status = "archived", ArchivedAt = DateTime.UtcNow });
        reader.Shares.Add(new ShareDto { Id = Share, TenantId = Tenant, ProjectId = Project, CreatedAt = DateTime.UtcNow.AddHours(-1), ExpiresAt = DateTime.UtcNow.AddDays(29) });
        var off = new AppSettings();
        var on = new AppSettings { Sharing = new SharingSettings { TokenSigningSecret = Secret, MaxSharesPerDay = 3 } };

        Assert.That(await CompositionEnricher.EnrichAsync("share-project", ShareCe(), Tenant, reader, off), Does.StartWith("SHARING_DISABLED"));
        Assert.That(await CompositionEnricher.EnrichAsync("share-project", ShareCe(project: "bbbbbbbb-0000-4000-8000-000000000009"), Tenant, reader, on), Does.StartWith("No project"));
        Assert.That(await CompositionEnricher.EnrichAsync("share-project", ShareCe(project: "not-a-uuid"), Tenant, reader, on), Does.Contain("ProjectId must be"));
        Assert.That(await CompositionEnricher.EnrichAsync("share-project", ShareCe(project: archived), Tenant, reader, on), Does.Contain("archived"));
        Assert.That(await CompositionEnricher.EnrichAsync("share-project", ShareCe(ttl: 0), Tenant, reader, on), Does.Contain("between 1 and 365"));
        Assert.That(await CompositionEnricher.EnrichAsync("share-project", ShareCe(ttl: 366), Tenant, reader, on), Does.Contain("between 1 and 365"));
        Assert.That(await CompositionEnricher.EnrichAsync("share-project", ShareCe(ttl: "soon"), Tenant, reader, on), Does.Contain("whole number"));
        Assert.That(await CompositionEnricher.EnrichAsync("share-project", ShareCe(shareId: Share), Tenant, reader, on), Does.Contain("already exists"));

        var ce = ShareCe(ttl: 7);
        var before = DateTime.UtcNow;
        Assert.That(await CompositionEnricher.EnrichAsync("share-project", ce, Tenant, reader, on), Is.Null);
        var data = (JsonObject)ce.Data!;
        Assert.That(data["TtlDays"]!.GetValue<int>(), Is.EqualTo(7));
        Assert.That(DateTime.Parse(data["ExpiresAt"]!.GetValue<string>(), null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal),
            Is.EqualTo(before.AddDays(7)).Within(TimeSpan.FromSeconds(5)));

        var unsaid = ShareCe();
        Assert.That(await CompositionEnricher.EnrichAsync("share-project", unsaid, Tenant, reader, on), Is.Null);
        Assert.That(((JsonObject)unsaid.Data!)["TtlDays"]!.GetValue<int>(), Is.EqualTo(30), "omitted = the platform's default");

        // The daily cap counts links created in the last 24 hours that were not revoked: revoking one frees a slot.
        reader.Shares.Add(new ShareDto { Id = Guid.NewGuid().ToString(), TenantId = Tenant, ProjectId = Project, CreatedAt = DateTime.UtcNow.AddHours(-2), ExpiresAt = DateTime.UtcNow.AddDays(29) });
        reader.Shares.Add(new ShareDto { Id = Guid.NewGuid().ToString(), TenantId = Tenant, ProjectId = Project, CreatedAt = DateTime.UtcNow.AddHours(-3), ExpiresAt = DateTime.UtcNow.AddDays(29) });
        reader.Shares.Add(new ShareDto { Id = Guid.NewGuid().ToString(), TenantId = Tenant, ProjectId = Project, CreatedAt = DateTime.UtcNow.AddDays(-2), ExpiresAt = DateTime.UtcNow.AddDays(29) });
        Assert.That(await CompositionEnricher.EnrichAsync("share-project", ShareCe(), Tenant, reader, on), Does.Contain("3 share links in the last 24 hours"));
        reader.Shares[1].Status = ShareStatus.Revoked;
        Assert.That(await CompositionEnricher.EnrichAsync("share-project", ShareCe(), Tenant, reader, on), Is.Null);

        reader.FailShareRead = true;
        Assert.That(await CompositionEnricher.EnrichAsync("share-project", ShareCe(), Tenant, reader, on), Does.Contain("could not be read"));
        Assert.That(await CompositionEnricher.EnrichAsync("start-project", ShareCe(), Tenant, reader, on), Is.Null, "other schemas pass through");
    }

    [Test]
    public void A_share_on_the_wire_carries_its_link_only_while_live_and_only_on_a_host_that_holds_the_secret()
    {
        var now = DateTime.UtcNow;
        var live = new ShareDto { Id = Share, TenantId = Tenant, ProjectId = Project, Label = "Marta", CreatedAt = now.AddHours(-1), ExpiresAt = now.AddDays(29) };
        var on = new AppSettings { SiteUrl = "https://synion.io/", Sharing = new SharingSettings { TokenSigningSecret = Secret } };
        var wire = JsonSerializer.SerializeToElement(SharingQueries.ToWire(live, now, on));
        Assert.That(wire.GetProperty("status").GetString(), Is.EqualTo("live"));
        Assert.That(wire.GetProperty("label").GetString(), Is.EqualTo("Marta"));
        var link = wire.GetProperty("link").GetString()!;
        Assert.That(link, Does.StartWith("https://synion.io/g/gt1."));
        Assert.That(GuestAccessToken.TryValidate(link["https://synion.io/g/".Length..], Secret, DateTimeOffset.UtcNow, out var grant), Is.True);
        Assert.That(grant.ShareId, Is.EqualTo(Share));
        Assert.That(SharingQueries.Link(live, now, on), Is.EqualTo(link), "re-derived, never stored: the same URL on every read");

        Assert.That(SharingQueries.Link(live, now.AddDays(30), on), Is.Null, "expired");
        Assert.That(live.EffectiveStatus(now.AddDays(30)), Is.EqualTo("expired"));
        var revoked = new ShareDto { Id = Share, TenantId = Tenant, ProjectId = Project, Status = ShareStatus.Revoked, CreatedAt = now, ExpiresAt = now.AddDays(29), RevokedAt = now };
        Assert.That(SharingQueries.Link(revoked, now, on), Is.Null);
        Assert.That(revoked.EffectiveStatus(now), Is.EqualTo("revoked"));
        Assert.That(SharingQueries.Link(live, now, new AppSettings()), Is.Null, "no secret, no link");
        var fallback = new AppSettings { BestAuth = new BestAuthSettings { TokenSigningSecret = Secret } };
        Assert.That(fallback.SharingEnabled, Is.True, "the exchange's secret stands in when the lane has none of its own");
        Assert.That(SharingQueries.Link(live, now, fallback), Is.Not.Null);
    }
}
