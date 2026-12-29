using System.Net;
using System.Text.Json;
using Windlet.Contracts;

namespace Windlet.Tests;

/// <summary>The two gates in front of every command: the host allow-list and the schema's scope against the credential; the platform's own credential.</summary>
[TestFixture]
public class GateTests
{
    private WindletServerFactory _factory = null!;
    private string _account = null!;
    private HttpClient _agent = null!;

    [SetUp]
    public async Task SetUp()
    {
        _factory = new WindletServerFactory();
        _account = Guid.NewGuid().ToString();
        _agent = _factory.WithKey(await Testbed.KeyFor(_factory, _account));
    }

    [TearDown]
    public void TearDown()
    {
        _agent.Dispose();
        _factory.Dispose();
    }

    private string Surface => $"/api/best/tenants/{_account}";

    [Test]
    public async Task A_platform_command_sent_with_an_account_key_answers_as_a_missing_one_and_names_the_nearest()
    {
        var claim = await _agent.PostAsync($"{Surface}/commands",
            Testbed.Envelope("claim-registration", "ClaimRegistration", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = _account, KeyHash = new string('a', 64), KeyLabel = "x" }));
        Assert.That(claim.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), await claim.Content.ReadAsStringAsync());
        var error = (await Testbed.Json(claim)).GetProperty("error");
        Assert.That(error.GetProperty("code").GetString(), Is.EqualTo("UNKNOWN_COMMAND"));

        var guessed = await _agent.PostAsync($"{Surface}/commands",
            Testbed.Envelope("start-job", "StartJob", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = _account }));
        Assert.That(guessed.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "the same answer as for a platform command: a key cannot tell them apart");
        Assert.That((await Testbed.Json(guessed)).GetProperty("error").GetProperty("message").GetString(), Does.Contain("run-job"), "the nearest real command is named");

        Assert.That((await _agent.GetAsync($"{Surface}/commands/claim-registration/1.0")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That((await _agent.GetAsync($"{Surface}/commands/run-job/1.0")).StatusCode, Is.EqualTo(HttpStatusCode.OK));

        var noSchema = await _agent.PostAsync($"{Surface}/commands", new StringContent(JsonSerializer.Serialize(new
        {
            specversion = "1.0", id = Guid.NewGuid().ToString(), source = "tests", type = "RunJob", datacontenttype = "application/json", data = new { TenantId = _account }
        }), System.Text.Encoding.UTF8, "application/cloudevents+json"));
        Assert.That(noSchema.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That((await Testbed.Json(noSchema)).GetProperty("error").GetProperty("code").GetString(), Is.EqualTo("OPERATION_NOT_ALLOWED"));
    }

    [Test]
    public async Task The_type_is_the_schemas_own_so_a_dataschema_cannot_carry_another_commands_type()
    {
        var sent = await _agent.PostAsync($"{Surface}/commands",
            Testbed.Envelope("revoke-api-key", "ClaimRegistration", new { TenantId = _account }));
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), "normalised to RevokeApiKey and handled as that");
        Assert.That((await _agent.GetAsync($"{Surface}/queries/get-orders")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    [Test]
    public async Task The_host_allow_list_hides_and_refuses_what_it_does_not_list()
    {
        using var narrow = new WindletServerFactory { Settings = { ["BestToolPolicy:Commands:0"] = "generate-api-key", ["BestToolPolicy:Commands:1"] = "run-job" } };
        // The list is bound as an array: unset the rest so only two remain.
        for (var i = 2; i < 120; i++) narrow.Settings[$"BestToolPolicy:Commands:{i}"] = null;
        var account = Guid.NewGuid().ToString();
        using var agent = narrow.WithKey(await Testbed.KeyFor(narrow, account));
        var names = (await Testbed.Json(await agent.GetAsync($"/api/best/tenants/{account}/commands"))).GetProperty("commands").EnumerateArray().Select(c => c.GetProperty("schema").GetString()).ToList();
        Assert.That(names, Is.EquivalentTo(new[] { "run-job" }));
        var stop = await agent.PostAsync($"/api/best/tenants/{account}/commands", Testbed.Envelope("stop-job", "StopJob", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = account }));
        Assert.That(stop.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That((await Testbed.Json(stop)).GetProperty("error").GetProperty("code").GetString(), Is.EqualTo("OPERATION_NOT_ALLOWED"));
        var workflows = (await Testbed.Json(await agent.GetAsync($"/api/best/tenants/{account}/workflows"))).GetProperty("workflows").EnumerateArray().Select(w => w.GetProperty("id").GetString()).ToList();
        Assert.That(workflows, Does.Not.Contain("io.windlet.workflows.connect-a-node"), "a recipe whose command is hidden is hidden with it");
    }

    [Test]
    public async Task The_platform_names_who_a_command_is_for_in_a_header_and_one_it_cannot_read_is_refused_by_name()
    {
        using var platform = _factory.AsPlatform();
        var other = Guid.NewGuid().ToString();
        async Task<HttpResponseMessage> Register(string[]? onBehalfOf, string name)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, $"/api/best/tenants/{other}/commands")
            {
                Content = Testbed.Envelope("register-node", "RegisterNode", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = other, Name = name })
            };
            if (onBehalfOf is not null) request.Headers.TryAddWithoutValidation(CommandSender.OnBehalfOfHeader, onBehalfOf);
            return await platform.SendAsync(request);
        }
        (string?, string?) LastSender()
        {
            var sent = _factory.Market.SentOf("register-node").Last();
            return (sent[CommandSender.IdField]?.GetValue<string>(), sent[CommandSender.KindField]?.GetValue<string>());
        }

        Assert.That((await Register(["system:market-pm"], "lab-a")).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        Assert.That(LastSender(), Is.EqualTo(((string?)"market-pm", (string?)"system")));
        Assert.That((await Register(null, "lab-b")).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        Assert.That(LastSender(), Is.EqualTo(((string?)"platform", (string?)"system")), "the platform's own command is the platform's");

        var sent = _factory.Market.SentOf("register-node").Count;
        string[][] unreadable =
        [
            ["Admin:admin-1"], ["root:admin-1"], ["admin:"], ["admin-1"], [" "], [$"agent:{new string('a', CommandSender.IdMaxLength + 1)}"],
            ["admin:a1", "admin:a2"]
        ];
        foreach (var header in unreadable)
        {
            var refused = await Register(header, "lab-c");
            Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), string.Join(" | ", header));
            Assert.That(await refused.Content.ReadAsStringAsync(), Does.Contain(CommandSender.OnBehalfOfHeader), string.Join(" | ", header));
        }
        Assert.That(_factory.Market.SentOf("register-node"), Has.Count.EqualTo(sent), "nothing refused reaches the market");
    }

    [Test]
    public async Task The_platform_credential_acts_for_any_account_and_reads_every_lane()
    {
        using var platform = _factory.AsPlatform();
        var other = Guid.NewGuid().ToString();
        var onboarded = await platform.PostAsync($"/api/best/tenants/{other}/commands",
            Testbed.Envelope("onboard-individual", "OnboardIndividual", new { UserId = other, Email = "ada@example.com" }));
        Assert.That(onboarded.StatusCode, Is.EqualTo(HttpStatusCode.Created), await onboarded.Content.ReadAsStringAsync());
        var account = await Testbed.Json(await platform.GetAsync($"/api/best/tenants/{other}/queries/get-account"));
        Assert.That(account.GetProperty("email").GetString(), Is.EqualTo("ada@example.com"));

        var registered = await platform.PostAsync($"/api/best/tenants/{other}/commands",
            Testbed.Envelope("register-node", "RegisterNode", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = other, Name = "lab-z" }));
        Assert.That(registered.StatusCode, Is.EqualTo(HttpStatusCode.Created), "the platform may do what a person does, for the fake node's script");
        var answer = (await Testbed.Json(registered)).GetProperty("answer");
        Assert.That(answer.GetProperty("node").GetString(), Is.EqualTo("lab-z"));

        var names = (await Testbed.Json(await platform.GetAsync($"/api/best/tenants/{other}/commands"))).GetProperty("commands").EnumerateArray().Select(c => c.GetProperty("schema").GetString()).ToList();
        Assert.That(names, Does.Contain("onboard-individual").And.Contain("report-facts").And.Contain("run-job"), "every lane the host exposes");
        Assert.That(names, Does.Not.Contain("claim-registration"), "sent in-process by the token endpoint, never through the door");

        using var wrong = _factory.WithKey("not-the-platform-key");
        Assert.That((await wrong.GetAsync($"/api/best/tenants/{other}/queries/get-account")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    [Test]
    public async Task Too_many_refused_credentials_from_one_address_are_throttled()
    {
        using var throttled = new WindletServerFactory { Settings = { ["RateLimit:AuthFailPermitLimit"] = "3" } };
        using var bad = throttled.WithKey("no-such-key");
        for (var i = 0; i < 3; i++) Assert.That((await bad.GetAsync($"{Surface}/queries/get-orders")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        var blocked = await bad.GetAsync($"{Surface}/queries/get-orders");
        Assert.That(blocked.StatusCode, Is.EqualTo(HttpStatusCode.TooManyRequests));
        Assert.That(blocked.Headers.RetryAfter, Is.Not.Null);
    }
}
