using Api.Hubs;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR.Client;
using NUnit.Framework;
using Tests.Fakes;

namespace Tests;

/// <summary>
/// The live hub (Sudio.Docs#144): a running job's readings are never stored; a studio component reports them as the hub's server client,
/// and they reach whoever follows the account. DotQuant's TradeHub server-client tests, on the real host.
/// </summary>
public class LiveHubTests
{
    private const string Key = "test-platform-key";
    private const string Tenant = "a1b2c3d4-0000-4000-8000-000000000001";
    private const string Board = "asset://storyboard/b0b0b0b0-0000-4000-8000-000000000001";

    private static WebApplicationFactory<Api.Program> Host() =>
        new ApiServerFactory(new FakeDataReader()).WithWebHostBuilder(b => b.UseSetting("PlatformApiKey", Key));

    private static HubConnection Server(WebApplicationFactory<Api.Program> host, string? key = Key) =>
        new HubConnectionBuilder()
            .WithUrl(new Uri(host.Server.BaseAddress, $"{LiveHub.Path.TrimStart('/')}?clientType={LiveHub.ServerClient}"), o =>
            {
                o.HttpMessageHandlerFactory = _ => host.Server.CreateHandler();
                o.Transports = HttpTransportType.LongPolling;
                if (key is not null) o.Headers["X-Internal-Secret"] = key;
            })
            .Build();

    [Test]
    public async Task A_reading_a_component_reports_reaches_whoever_follows_its_account_and_no_other()
    {
        await using var host = Host();
        await using var reporter = Server(host);
        await using var follower = Server(host);
        await using var stranger = Server(host);
        var heard = new TaskCompletionSource<Dictionary<string, object?>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var strangerHeard = false;
        follower.On<Dictionary<string, object?>>(LiveHub.ProgressRead, m => heard.TrySetResult(m));
        stranger.On<Dictionary<string, object?>>(LiveHub.ProgressRead, _ => strangerHeard = true);
        await Task.WhenAll(reporter.StartAsync(), follower.StartAsync(), stranger.StartAsync());

        Assert.That(await follower.InvokeAsync<bool>(nameof(LiveHub.FollowAccount), Tenant.ToUpperInvariant()), Is.True);
        Assert.That(await stranger.InvokeAsync<bool>(nameof(LiveHub.FollowAccount), "a1b2c3d4-0000-4000-8000-000000000002"), Is.True);
        await reporter.InvokeAsync(nameof(LiveHub.ReportProgress), new ProgressReport(Tenant, "not-an-asset", "StoryboardStillDrawingV1", DateTime.UtcNow));
        await reporter.InvokeAsync(nameof(LiveHub.ReportProgress), new ProgressReport(Tenant, Board, "SomethingElse", DateTime.UtcNow));
        var at = new DateTime(2026, 10, 23, 9, 0, 0, DateTimeKind.Utc);
        await reporter.InvokeAsync(nameof(LiveHub.ReportProgress), new ProgressReport(Tenant, Board, "StoryboardStillWaitingForGpuV1", at));

        var message = await heard.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That((message["tenantId"]?.ToString(), message["assetId"]?.ToString(), message["reading"]?.ToString()), Is.EqualTo((Tenant, Board, "StoryboardStillWaitingForGpuV1")),
            "the first reading heard is the valid one: a malformed asset or an unknown reading is told to nobody");
        await Task.Delay(300);
        Assert.That(strangerHeard, Is.False, "another account's follower hears nothing");
    }

    [Test]
    public void A_server_client_without_the_internal_credential_is_refused()
    {
        using var host = Host();
        Assert.ThrowsAsync<HttpRequestException>(async () => { await using var c = Server(host, key: null); await c.StartAsync(); });
        Assert.ThrowsAsync<HttpRequestException>(async () => { await using var c = Server(host, key: "wrong"); await c.StartAsync(); });
    }
}
