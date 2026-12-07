using System.Net;
using Windlet.Services;

namespace Windlet.Tests;

/// <summary>
/// A person closes their own account through the platform (Windlet.Ui#72). The edge checks the payload against the schema, that the person
/// themselves sends it on their own account's route, and routes it to Windlet.Accounting, whose aggregate decides: nothing of the
/// decision is the edge's.
/// </summary>
public class CloseAccountTests
{
    private WindletServerFactory _factory = null!;
    private string _account = null!;
    private HttpClient _agent = null!;
    private HttpClient _person = null!;

    [SetUp]
    public async Task SetUp()
    {
        _factory = new WindletServerFactory();
        _account = Guid.NewGuid().ToString();
        _agent = _factory.WithKey(await Testbed.KeyFor(_factory, _account));
        _person = _factory.WithSession(_account);
    }

    [TearDown]
    public void TearDown()
    {
        _agent.Dispose();
        _person.Dispose();
        _factory.Dispose();
    }

    private static string Route(string tenant) => $"/api/best/tenants/{tenant}";

    private static Task<HttpResponseMessage> Close(HttpClient client, string tenant, object? data = null) =>
        client.PostAsync($"{Route(tenant)}/commands", Testbed.Envelope("close-account", "CloseAccount", data ?? new { Reason = "no longer needed" }));

    private bool Sent() => _factory.Accounting.Sent.Any(r => BestEnvelopeNormalizer.ParseDataSchema(r.DataSchema?.ToString()).name == "close-account");

    [Test]
    public async Task The_persons_close_is_routed_to_accounting_on_the_routes_account()
    {
        var closed = await Close(_person, _account);
        Assert.That(closed.StatusCode, Is.EqualTo(HttpStatusCode.Created), await closed.Content.ReadAsStringAsync());
        Assert.That(Sent(), Is.True, "the accounting component takes it and decides");
        var sent = _factory.Accounting.Sent.Last().Data!.ToString()!;
        Assert.That(sent, Does.Contain(_account).And.Contain("no longer needed"), "on the route's account, with the reason for the record");
    }

    [Test]
    public async Task Only_the_person_sends_it_on_their_own_accounts_route()
    {
        Assert.That((await Close(_agent, _account)).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), "an agent never closes an account");

        var made = await _person.PostAsync($"{Route(_account)}/commands", Testbed.Envelope("create-workspace", "CreateWorkspace", new { Name = "Lab" }));
        Assert.That(made.StatusCode, Is.EqualTo(HttpStatusCode.Created), await made.Content.ReadAsStringAsync());
        var workspace = (await Testbed.Json(await _person.GetAsync($"{Route(_account)}/queries/list-workspaces"))).GetProperty("workspaces").EnumerateArray().Single().GetProperty("workspace_id").GetString()!;
        Assert.That((await Close(_person, workspace)).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), "a workspace closes with close-workspace, on its own route");

        Assert.That((await Close(_person, _account, new { Reason = "x", Extra = 1 })).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "the schema holds the payload");
        Assert.That(Sent(), Is.False, "none of those reached the component");
    }

    [Test]
    public async Task It_is_offered_to_the_person_alone_and_its_description_says_what_goes()
    {
        static async Task<string[]> Offered(HttpClient client, string tenant) =>
            (await Testbed.Json(await client.GetAsync($"{Route(tenant)}/commands"))).GetProperty("commands").EnumerateArray().Select(c => c.GetProperty("schema").GetString()!).ToArray();
        Assert.That(await Offered(_person, _account), Does.Contain("close-account"));
        Assert.That(await Offered(_agent, _account), Does.Not.Contain("close-account"));

        var schema = await Testbed.Json(await _person.GetAsync($"{Route(_account)}/commands/close-account/1.0"));
        var description = schema.GetProperty("description").GetString()!;
        Assert.That(description, Does.Contain("IRREVERSIBLE").And.Contain("Every agent key and every node key of the account stops working").And.Contain("its settings, the list of what it stored and its model key"), "what it ends and removes");
        Assert.That(description, Does.Contain("its cash and payment history").And.Contain("not deleted by closing").And.Contain("without its owner"), "and what it leaves, which the person ends first");
        Assert.That(schema.GetProperty("impact").GetProperty("confirmation").GetString(), Is.EqualTo("required"), "an assistant never closes an account in passing");
    }
}
