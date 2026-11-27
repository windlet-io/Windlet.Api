using System.Collections.Concurrent;
using System.Net;
using System.Text.Json.Nodes;
using Windlet.Api.Auth;
using Windlet.Bus.RabbitMq;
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
            Assert.That(_factory.Accounting.Account(person)!.ApiKeys.Single().Hash, Is.EqualTo(AuthConstants.Sha256Hex(key)));
        });

        using var person1 = _factory.WithSession(person);
        await Testbed.OwnCardFor(_factory, person);
        var ran = await person1.PostAsync($"/api/best/tenants/{person}/commands",
            Testbed.Envelope("run-job", "RunJob", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = person, Model = Testbed.OwnModel, Image = "ghcr.io/example/hello:1" }));
        Assert.That(ran.StatusCode, Is.EqualTo(HttpStatusCode.Created), await ran.Content.ReadAsStringAsync());
        Assert.That(_factory.Accounting.Sent, Has.Count.EqualTo(2), "an order is the market's, not Accounting's");

        var revoked = await person1.PostAsync($"/api/best/tenants/{person}/commands", Testbed.Envelope("revoke-api-key", "RevokeApiKey", new { TenantId = person, KeyId = _factory.Accounting.Account(person)!.ApiKeys.Single().Id }));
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
            Testbed.Envelope("run-job", "RunJob", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = person, Model = Testbed.OwnModel, Image = "x" }));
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

    [Test]
    public async Task A_store_that_cannot_answer_is_a_503_never_a_verdict_on_the_key()
    {
        var person = Guid.NewGuid().ToString();
        var key = await Testbed.KeyFor(_factory, person);
        _factory.Accounting.Readable = false;

        using var agent = _factory.WithKey(key);
        var read = await agent.GetAsync($"/api/best/tenants/{person}/queries/get-orders");
        Assert.That(read.StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable), await read.Content.ReadAsStringAsync());
        var said = await Testbed.Json(read);
        Assert.That(said.GetProperty("error").GetProperty("code").GetString(), Is.EqualTo("UNAVAILABLE"));
        Assert.That(said.GetProperty("error").GetProperty("message").GetString(), Does.Contain("do not register again"));

        using var anyone = _factory.CreateClient();
        var exchanged = await anyone.PostAsync("/api/best/auth/token", Testbed.Form(("grant_type", "client_credentials"), ("client_id", person), ("client_secret", key)));
        Assert.That(exchanged.StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable));
        Assert.That((await Testbed.Json(exchanged)).GetProperty("error").GetString(), Is.EqualTo("temporarily_unavailable"));

        _factory.Accounting.Readable = true;
        Assert.That((await agent.GetAsync($"/api/best/tenants/{person}/queries/get-orders")).StatusCode, Is.EqualTo(HttpStatusCode.OK), "the same key, once the store answers");
    }

    [Test]
    public async Task A_claim_that_lands_late_is_collected_by_a_later_poll_with_the_one_key_minted_for_it()
    {
        var person = Guid.NewGuid().ToString();
        var pageKey = await Testbed.KeyFor(_factory, person);
        using var anyone = _factory.CreateClient();
        var asked = await Testbed.Json(await anyone.PostAsync("/api/best/auth/device", Testbed.Form(("client_id", "best-mcp"))));
        var deviceCode = asked.GetProperty("device_code").GetString()!;
        var userCode = asked.GetProperty("user_code").GetString()!;
        using var session = _factory.WithSession(person);
        var registrationId = (await Testbed.Json(await session.GetAsync($"/api/best/tenants/{person}/queries/get-registration?userCode={userCode}"))).GetProperty("registrationId").GetString()!;
        var approved = await session.PostAsync($"/api/best/tenants/{person}/commands",
            Testbed.Envelope("approve-registration", "ApproveRegistration", new { CorrelationId = registrationId, TenantId = person, UserCode = userCode }));
        Assert.That(approved.StatusCode, Is.EqualTo(HttpStatusCode.Created), await approved.Content.ReadAsStringAsync());

        Task<HttpResponseMessage> Redeem() =>
            anyone.PostAsync("/api/best/auth/token", Testbed.Form(("grant_type", BestAuthControllerGrant), ("device_code", deviceCode), ("client_id", "best-mcp")));
        int Claims() => _factory.Accounting.Sent.Count(s => s.DataSchema!.ToString() == "claim-registration/1.0");

        // Accounting is down: the claim waits in its queue, and every poll until it lands says pending, with no second claim.
        _factory.Accounting.Applies = false;
        for (var poll = 0; poll < 2; poll++)
        {
            var pending = await Redeem();
            Assert.That(pending.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), await pending.Content.ReadAsStringAsync());
            Assert.That((await Testbed.Json(pending)).GetProperty("error").GetString(), Is.EqualTo("authorization_pending"));
            await Task.Delay(1100);
        }
        Assert.That(Claims(), Is.EqualTo(1), "one key minted, one claim sent, however many polls");

        // It is back: the next poll hands over the key the claim carried, the one the account now opens with.
        _factory.Accounting.Deliver();
        var redeemed = await Redeem();
        Assert.That(redeemed.StatusCode, Is.EqualTo(HttpStatusCode.OK), await redeemed.Content.ReadAsStringAsync());
        var key = (await Testbed.Json(redeemed)).GetProperty("access_token").GetString()!;
        Assert.That(_factory.Accounting.Account(person)!.ApiKeys.Select(k => k.Hash), Does.Contain(AuthConstants.Sha256Hex(key)));
        using var agent = _factory.WithKey(key);
        Assert.That((await agent.GetAsync($"/api/best/tenants/{person}/queries/get-account")).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        using var page = _factory.WithKey(pageKey);
        Assert.That((await page.GetAsync($"/api/best/tenants/{person}/queries/get-account")).StatusCode, Is.EqualTo(HttpStatusCode.OK), "a new key cuts off none");

        await Task.Delay(1100);
        Assert.That((await Testbed.Json(await Redeem())).GetProperty("error").GetString(), Is.EqualTo("invalid_grant"), "redeemed once");
        Assert.That(Claims(), Is.EqualTo(1));
    }

    [Test]
    public async Task A_key_held_for_a_claim_that_can_never_land_ends_the_polling_in_words()
    {
        var (anyone, deviceCode, person) = await Approved();
        Task<HttpResponseMessage> Redeem() =>
            anyone.PostAsync("/api/best/auth/token", Testbed.Form(("grant_type", BestAuthControllerGrant), ("device_code", deviceCode), ("client_id", "best-mcp")));

        // The account closes while the claim waits in the queue: the next poll says so, and no key is ever held for it again.
        _factory.Accounting.Applies = false;
        Assert.That((await Testbed.Json(await Redeem())).GetProperty("error").GetString(), Is.EqualTo("authorization_pending"));
        _factory.Accounting.Close(person);
        _factory.Accounting.Deliver();
        await Task.Delay(1100);
        var closed = await Testbed.Json(await Redeem());
        Assert.That(closed.GetProperty("error").GetString(), Is.EqualTo("access_denied"), closed.GetRawText());

        // The key goes before it is collected: claimed, and the account does not open with it, so the code redeems nothing.
        var (other, otherCode, otherPerson) = await Approved();
        Task<HttpResponseMessage> RedeemOther() =>
            other.PostAsync("/api/best/auth/token", Testbed.Form(("grant_type", BestAuthControllerGrant), ("device_code", otherCode), ("client_id", "best-mcp")));
        _factory.Accounting.Applies = false;
        Assert.That((await Testbed.Json(await RedeemOther())).GetProperty("error").GetString(), Is.EqualTo("authorization_pending"));
        _factory.Accounting.Deliver();
        using var session = _factory.WithSession(otherPerson);
        var revoked = await session.PostAsync($"/api/best/tenants/{otherPerson}/commands", Testbed.Envelope("revoke-api-key", "RevokeApiKey", new { TenantId = otherPerson, KeyId = _factory.Accounting.Account(otherPerson)!.ApiKeys.Last().Id }));
        Assert.That(revoked.StatusCode, Is.EqualTo(HttpStatusCode.Created), await revoked.Content.ReadAsStringAsync());
        await Task.Delay(1100);
        var gone = await Testbed.Json(await RedeemOther());
        Assert.That(gone.GetProperty("error").GetString(), Is.EqualTo("invalid_grant"), gone.GetRawText());
        await Task.Delay(1100);
        Assert.That((await Testbed.Json(await RedeemOther())).GetProperty("error").GetString(), Is.EqualTo("invalid_grant"));
        Assert.That(_factory.Accounting.Sent.Count(s => s.DataSchema!.ToString() == "claim-registration/1.0"), Is.EqualTo(2), "one claim per registration");
    }

    [Test]
    public async Task A_claimed_registration_whose_account_has_not_folded_the_key_yet_stays_pending_and_hands_over_the_key_later()
    {
        var (anyone, deviceCode, person) = await Approved();
        Task<HttpResponseMessage> Redeem() =>
            anyone.PostAsync("/api/best/auth/token", Testbed.Form(("grant_type", BestAuthControllerGrant), ("device_code", deviceCode), ("client_id", "best-mcp")));

        // The registration reads claimed while the account's fold trails: pending, never "start a new registration".
        _factory.Accounting.AccountFoldLags = true;
        var first = await Testbed.Json(await Redeem());
        Assert.That(first.GetProperty("error").GetString(), Is.EqualTo("authorization_pending"), first.GetRawText());
        await Task.Delay(1100);
        var second = await Testbed.Json(await Redeem());
        Assert.That(second.GetProperty("error").GetString(), Is.EqualTo("authorization_pending"), "claimed, and the account has not moved past the claim");

        _factory.Accounting.Deliver();
        await Task.Delay(1100);
        var redeemed = await Redeem();
        Assert.That(redeemed.StatusCode, Is.EqualTo(HttpStatusCode.OK), await redeemed.Content.ReadAsStringAsync());
        Assert.That(_factory.Accounting.Account(person)!.ApiKeys.Select(k => k.Hash), Does.Contain(AuthConstants.Sha256Hex((await Testbed.Json(redeemed)).GetProperty("access_token").GetString()!)));
    }

    /// <summary>An agent's registration, approved by a person on an account with a page key: the client, its device code and the account.</summary>
    private async Task<(HttpClient Anyone, string DeviceCode, string Person)> Approved()
    {
        var person = Guid.NewGuid().ToString();
        await Testbed.KeyFor(_factory, person);
        var anyone = _factory.CreateClient();
        var asked = await Testbed.Json(await anyone.PostAsync("/api/best/auth/device", Testbed.Form(("client_id", "best-mcp"))));
        var userCode = asked.GetProperty("user_code").GetString()!;
        using var session = _factory.WithSession(person);
        var registrationId = (await Testbed.Json(await session.GetAsync($"/api/best/tenants/{person}/queries/get-registration?userCode={userCode}"))).GetProperty("registrationId").GetString()!;
        var approved = await session.PostAsync($"/api/best/tenants/{person}/commands",
            Testbed.Envelope("approve-registration", "ApproveRegistration", new { CorrelationId = registrationId, TenantId = person, UserCode = userCode }));
        Assert.That(approved.StatusCode, Is.EqualTo(HttpStatusCode.Created), await approved.Content.ReadAsStringAsync());
        return (anyone, asked.GetProperty("device_code").GetString()!, person);
    }

    [Test]
    public async Task A_broker_connect_that_failed_is_tried_again_on_the_next_send()
    {
        var cache = new ConcurrentDictionary<string, Lazy<Task<string>>>();
        var attempts = 0;
        Task<string> Connect() => ++attempts == 1 ? Task.FromException<string>(new InvalidOperationException("broker down")) : Task.FromResult("connection");

        await Assert.ThrowsAsync<InvalidOperationException>(() => RabbitMqCommandBus.SharedAsync(cache, "amqp://broker", Connect));
        Assert.That(await RabbitMqCommandBus.SharedAsync(cache, "amqp://broker", Connect), Is.EqualTo("connection"), "the failed connect is not kept");
        Assert.That(await RabbitMqCommandBus.SharedAsync(cache, "amqp://broker", Connect), Is.EqualTo("connection"));
        Assert.That(attempts, Is.EqualTo(2), "a connection made is shared");
    }

    private const string BestAuthControllerGrant = Api.Controllers.BestAuthController.DeviceCodeGrant;
}
