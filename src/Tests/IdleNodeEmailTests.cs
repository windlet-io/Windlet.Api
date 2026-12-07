using System.Net;
using Windlet.Services;

namespace Windlet.Tests;

/// <summary>
/// The idle node's email (Windlet.Ui#204) at the edge: market-pm's command is checked against its schema and routed to Windlet.Accounting,
/// whose aggregates decide who is emailed. The platform's credential alone sends it.
/// </summary>
public class IdleNodeEmailTests
{
    private WindletServerFactory _factory = null!;
    private string _account = null!;
    private HttpClient _agent = null!;
    private HttpClient _platform = null!;

    [SetUp]
    public async Task SetUp()
    {
        _factory = new WindletServerFactory();
        _account = Guid.NewGuid().ToString();
        _agent = _factory.WithKey(await Testbed.KeyFor(_factory, _account));
        _platform = _factory.AsPlatform();
    }

    [TearDown]
    public void TearDown()
    {
        _agent.Dispose();
        _platform.Dispose();
        _factory.Dispose();
    }

    private Task<HttpResponseMessage> Send(HttpClient client, object data) =>
        client.PostAsync($"/api/best/tenants/{_account}/commands", Testbed.Envelope("send-idle-node-email", "SendIdleNodeEmail", data));

    private List<string> Routed() => _factory.Accounting.Sent
        .Where(r => BestEnvelopeNormalizer.ParseDataSchema(r.DataSchema?.ToString()).name == "send-idle-node-email").Select(r => (string)r.Data!.ToString()!).ToList();

    [Test]
    public async Task The_process_managers_command_is_routed_to_accounting_as_it_was_sent()
    {
        var since = new DateTime(2026, 11, 24, 11, 29, 49, DateTimeKind.Utc);
        var sent = await Send(_platform, new { TenantId = _account, Node = "verda-gpu-4", Since = since });
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), await sent.Content.ReadAsStringAsync());
        Assert.That(Routed().Single(), Does.Contain(_account).And.Contain("verda-gpu-4").And.Contain("2026-11-24T11:29:49"));
    }

    [Test]
    public async Task Only_the_platforms_credential_sends_it_and_the_schema_holds_its_payload()
    {
        var since = DateTime.UtcNow.AddMinutes(-31);
        Assert.That((await Send(_agent, new { TenantId = _account, Node = "lab-a", Since = since })).StatusCode, Is.Not.EqualTo(HttpStatusCode.Created), "an account's agent emails nobody");
        Assert.That((await Send(_platform, new { TenantId = _account, Node = "lab-a" })).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "since when is the stretch");
        Assert.That((await Send(_platform, new { TenantId = _account, Node = "Lab A", Since = since })).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "a name no node has");
        Assert.That(Routed(), Is.Empty, "none of those reached the component");

        var offered = (await Testbed.Json(await _agent.GetAsync($"/api/best/tenants/{_account}/commands"))).GetProperty("commands").EnumerateArray().Select(c => c.GetProperty("schema").GetString());
        Assert.That(offered, Has.None.EqualTo("send-idle-node-email"));
    }
}
