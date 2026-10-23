using System.Net;
using System.Text.Json.Nodes;
using Contracts.Model.Composing;
using Services;

namespace Tests;

/// <summary>
/// THE STUDIO'S STATUS (Sudio.Docs#132): each part a person waits on is read from the work in flight across the studio. Late when the
/// oldest waiting job began longer ago than the part usually takes; a job past the six-hour window is not read at all.
/// </summary>
public class StatusTests
{
    private static readonly DateTime Now = new(2026, 10, 21, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public void A_part_is_delayed_when_its_oldest_waiting_job_began_longer_ago_than_it_usually_takes()
    {
        var (studio, _, parts) = StatusReport.Build(true, [
            new WorkInFlight("render", 2, Now.AddMinutes(-45), 3),
            new WorkInFlight("capture", 1, Now.AddMinutes(-5), 0),
            new WorkInFlight("rehearsal", 0, null, 4),
            new WorkInFlight("narration", 0, null, 0)
        ], Now);
        var byId = parts.ToDictionary(p => p.Id);

        Assert.That(studio, Is.EqualTo("operational"));
        Assert.That(byId.Keys, Is.EqualTo(new[] { "recording", "voice", "rendering", "storyboards", "films", "transcripts" }));
        Assert.That((byId["rendering"].State, byId["rendering"].Says), Is.EqualTo(("delayed", "Slower than usual: the oldest job waiting began 45 minutes ago, where it usually takes under 30 minutes.")));
        Assert.That((byId["recording"].State, byId["recording"].Says), Is.EqualTo(("operational", "4 finished in the last hour, 1 in progress.")), "captures and rehearsals are one part");
        Assert.That((byId["voice"].State, byId["voice"].Says), Is.EqualTo(("operational", "Nothing waiting.")));
        Assert.That(byId["films"].Says, Is.EqualTo("Nothing waiting."), "no work of a kind at all reads as nothing waiting");
    }

    [Test]
    public void Records_that_cannot_be_read_say_so_and_never_operational()
    {
        var (studio, says, parts) = StatusReport.Build(false, [], Now);
        Assert.That((studio, says), Is.EqualTo(("degraded", "The studio's records could not be read just now, so the parts below cannot be checked.")));
        Assert.That(parts.Select(p => p.State).Distinct(), Is.EqualTo(new[] { "unknown" }));
    }

    [Test]
    public async Task The_status_is_read_by_anyone_with_no_credential_on_the_host_as_production_runs_it()
    {
        using var factory = new ApiServerFactory(new Tests.Fakes.FakeDataReader());
        using var http = factory.CreateClient();
        var r = await http.GetAsync("/api/synion/status");
        Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.OK), await r.Content.ReadAsStringAsync());
        var body = JsonNode.Parse(await r.Content.ReadAsStringAsync())!;
        Assert.That((body["studio"]!["state"]!.GetValue<string>(), body["parts"]!.AsArray().Count), Is.EqualTo(("operational", 6)));
    }

    [Test]
    public async Task The_reader_counts_waiting_jobs_only_inside_the_window_and_what_finished_in_the_last_hour()
    {
        var reader = new Tests.Fakes.FakeDataReader();
        reader.Assets.AddRange([
            new AssetDto { Id = "a1", TenantId = "t1", Kind = "render", Status = "pending", CreatedAt = Now.AddMinutes(-40) },
            new AssetDto { Id = "a2", TenantId = "t2", Kind = "render", Status = "pending", CreatedAt = Now.AddHours(-30) },   // stuck for a day: outside the window
            new AssetDto { Id = "a3", TenantId = "t1", Kind = "render", Status = "ready", CreatedAt = Now.AddMinutes(-50), ReadyAt = Now.AddMinutes(-20) },
            new AssetDto { Id = "a4", TenantId = "t3", Kind = "render", Status = "pending", Source = "upload", CreatedAt = Now.AddMinutes(-90) },   // a person's upload, never PUT
            new AssetDto { Id = "a5", TenantId = "t3", Kind = "capture", Status = "pending", Source = "upload", CreatedAt = Now.AddMinutes(-90) }
        ]);
        var (ok, work) = await reader.TryGetWorkInFlightAsync(Now - StatusReport.Window, Now.AddHours(-1));
        var rendering = StatusReport.Build(ok, work, Now).Parts.Single(p => p.Id == "rendering");
        Assert.That((rendering.State, rendering.Says), Is.EqualTo(("delayed", "Slower than usual: the oldest job waiting began 40 minutes ago, where it usually takes under 30 minutes.")),
            "the job stuck for a day is not the one that decides, nor an upload the person never finished");
        var recording = StatusReport.Build(ok, work, Now).Parts.Single(p => p.Id == "recording");
        Assert.That((recording.State, recording.Says), Is.EqualTo(("operational", "Nothing waiting.")), "an upload waits on the person, not on the studio");
    }
}
