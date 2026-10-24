using System.Net;
using System.Text.Json.Nodes;
using Windlet.Api.Auth;
using Windlet.Contracts.Model;
using Windlet.Services.Platform;

namespace Windlet.Tests;

/// <summary>
/// The account's commands go to Windlet.Accounting as its own and are read back from its store: a key leaves as its hash, the
/// sender this host writes never reaches the component, the market's commands never go there, a door that waits on the store
/// answers 503 when nothing shows within the bound, and a device code is good only with this service's signature.
/// </summary>
[TestFixture]
public class AccountingRouteTests
{
    private WindletServerFactory _factory = null!;

    [SetUp]
    public void SetUp() => _factory = new WindletServerFactory();

    [TearDown]
    public void TearDown() => _factory.Dispose();

    [Test]
    public async Task A_key_minted_on_the_account_page_leaves_as_its_hash_and_the_market_keeps_its_own_commands()
    {
        var person = Guid.NewGuid().ToString();
        var key = await Testbed.KeyFor(_factory, person, label: "laptop");

        var sent = _factory.Accounting.Sent;
        Assert.That(sent.Select(s => s.DataSchema!.ToString()), Is.EqualTo(new[] { "onboard-individual/1.0", "generate-api-key/1.0" }), "the first call opens the account, then the key");
        var generated = (JsonObject)sent[1].Data!;
        Assert.Multiple(() =>
        {
            Assert.That(generated["Hash"]!.GetValue<string>(), Is.EqualTo(AuthConstants.Sha256Hex(key)));
            Assert.That(generated["Label"]!.GetValue<string>(), Is.EqualTo("laptop"));
            Assert.That(generated.ToJsonString(), Does.Not.Contain(key), "the key itself never leaves");
            Assert.That(_factory.Accounting.Account(person)!.KeyHash, Is.EqualTo(AuthConstants.Sha256Hex(key)));
        });

        using var person1 = _factory.WithSession(person);
        var ran = await person1.PostAsync($"/api/best/tenants/{person}/commands",
            Testbed.Envelope("run-job", "RunJob", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = person, Size = "small", Image = "ghcr.io/example/hello:1" }));
        Assert.That(ran.StatusCode, Is.EqualTo(HttpStatusCode.Created), await ran.Content.ReadAsStringAsync());
        Assert.That(_factory.Accounting.Sent, Has.Count.EqualTo(2), "an order is the market's, not Accounting's");

        var revoked = await person1.PostAsync($"/api/best/tenants/{person}/commands", Testbed.Envelope("revoke-api-key", "RevokeApiKey", new { TenantId = person }));
        Assert.That(revoked.StatusCode, Is.EqualTo(HttpStatusCode.Created), await revoked.Content.ReadAsStringAsync());
        using var agent = _factory.WithKey(key);
        Assert.That((await agent.GetAsync($"/api/best/tenants/{person}/queries/get-account")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), "revoked when the 201 came");
    }

    [Test]
    public async Task A_closed_account_opens_to_no_key_takes_no_order_and_no_new_key()
    {
        var person = Guid.NewGuid().ToString();
        var key = await Testbed.KeyFor(_factory, person);
        _factory.Accounting.Close(person);

        using var agent = _factory.WithKey(key);
        Assert.That((await agent.GetAsync($"/api/best/tenants/{person}/queries/get-orders")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        using var session = _factory.WithSession(person);
        var order = await session.PostAsync($"/api/best/tenants/{person}/commands",
            Testbed.Envelope("run-job", "RunJob", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = person, Size = "small", Image = "x" }));
        Assert.That(order.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), await order.Content.ReadAsStringAsync());
        Assert.That(await order.Content.ReadAsStringAsync(), Does.Contain("closed"));
        var newKey = await session.PostAsync($"/api/best/tenants/{person}/commands", Testbed.Envelope("generate-api-key", "GenerateApiKey", new { TenantId = person }));
        Assert.That(newKey.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await newKey.Content.ReadAsStringAsync(), Does.Contain("closed"));
    }

    [Test]
    public async Task What_Accounting_does_not_confirm_within_the_bound_is_a_503_never_a_key_or_a_code()
    {
        var person = Guid.NewGuid().ToString();
        await Testbed.KeyFor(_factory, Guid.NewGuid().ToString());
        _factory.Accounting.Applies = false;

        using var session = _factory.WithSession(person);
        var first = await session.GetAsync($"/api/best/tenants/{person}/queries/get-account");
        Assert.That(first.StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable), "the account is not open yet");
        Assert.That((await Testbed.Json(first)).GetProperty("error").GetProperty("code").GetString(), Is.EqualTo("UNAVAILABLE"));

        using var anyone = _factory.CreateClient();
        var device = await anyone.PostAsync("/api/best/auth/device", Testbed.Form(("client_id", "best-mcp")));
        Assert.That(device.StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable));
        Assert.That((await Testbed.Json(device)).GetProperty("error").GetString(), Is.EqualTo("temporarily_unavailable"));
        Assert.That((await device.Content.ReadAsStringAsync()), Does.Not.Contain("device_code"));
    }

    [Test]
    public async Task A_key_that_does_not_show_in_the_store_is_never_answered()
    {
        var person = Guid.NewGuid().ToString();
        using var session = _factory.WithSession(person);
        Assert.That((await session.GetAsync($"/api/best/tenants/{person}/queries/get-account")).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        _factory.Accounting.Applies = false;
        var minted = await session.PostAsync($"/api/best/tenants/{person}/commands", Testbed.Envelope("generate-api-key", "GenerateApiKey", new { TenantId = person }));
        Assert.That(minted.StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable));
        Assert.That(await minted.Content.ReadAsStringAsync(), Does.Not.Contain("access_token"));
    }

    [Test]
    public async Task The_registration_carries_the_connection_and_lifetime_and_its_device_code_is_this_services_signature()
    {
        using var anyone = _factory.CreateClient();
        var asked = await anyone.PostAsync("/api/best/auth/device", Testbed.Form(("client_id", "best-mcp"), ("connection", "acme-dev"), ("credential_lifetime", "session")));
        Assert.That(asked.StatusCode, Is.EqualTo(HttpStatusCode.OK), await asked.Content.ReadAsStringAsync());
        var deviceCode = (await Testbed.Json(asked)).GetProperty("device_code").GetString()!;

        var request = _factory.Accounting.Sent.Single();
        var data = (JsonObject)request.Data!;
        Assert.That(request.DataSchema!.ToString(), Is.EqualTo("request-registration/1.0"));
        Assert.That(data["Connection"]!.GetValue<string>(), Is.EqualTo("acme-dev"));
        Assert.That(data["CredentialLifetime"]!.GetValue<string>(), Is.EqualTo("session"));
        var registrationId = data["CorrelationId"]!.GetValue<string>();

        var codes = new DeviceAuthorizations(new AppSettings { BestAuth = new BestAuthSettings { TokenSigningSecret = WindletServerFactory.TokenSecret } });
        Assert.That(codes.Resolve(deviceCode), Is.EqualTo(registrationId));
        Assert.That(codes.Resolve(Guid.Parse(registrationId).ToString("N")), Is.Null, "the registration's id alone redeems nothing");
        var other = Guid.NewGuid().ToString("N");
        Assert.That(codes.Resolve(other + deviceCode[deviceCode.IndexOf('.')..]), Is.Null, "a signature is good for its own registration only");
        var elsewhere = new DeviceAuthorizations(new AppSettings { BestAuth = new BestAuthSettings { TokenSigningSecret = "another-secret" } });
        Assert.That(elsewhere.Resolve(deviceCode), Is.Null, "nor under another service's secret");
        Assert.That(new DeviceAuthorizations(new AppSettings()).CanIssue, Is.False, "no secret, no device code");

        var forged = await anyone.PostAsync("/api/best/auth/token", Testbed.Form(("grant_type", BestAuthControllerGrant), ("device_code", other + ".AAAA"), ("client_id", "best-mcp")));
        Assert.That((await Testbed.Json(forged)).GetProperty("error").GetString(), Is.EqualTo("invalid_grant"));
    }

    private const string BestAuthControllerGrant = Api.Controllers.BestAuthController.DeviceCodeGrant;
}
