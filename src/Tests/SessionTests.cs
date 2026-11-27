using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.IdentityModel.Tokens;
using Windlet.Api.Auth;
using Windlet.Contracts.Model.Platform;

namespace Windlet.Tests;

/// <summary>The signed-in person's Hanko session on their own account: signing in is signing up, and the session opens one account.</summary>
[TestFixture]
public class SessionTests
{
    private WindletServerFactory _factory = null!;

    [SetUp]
    public void SetUp() => _factory = new WindletServerFactory();

    [TearDown]
    public void TearDown() => _factory.Dispose();

    [Test]
    public async Task The_first_call_of_a_session_creates_the_account_and_the_session_opens_it_like_a_key()
    {
        var person = Guid.NewGuid().ToString();
        using var client = _factory.WithSession(person);
        Assert.That(_factory.Accounting.Account(person), Is.Null);

        var account = await client.GetAsync($"/api/best/tenants/{person}/queries/get-account");
        Assert.That(account.StatusCode, Is.EqualTo(HttpStatusCode.OK), await account.Content.ReadAsStringAsync());
        var view = await Testbed.Json(account);
        Assert.That(view.GetProperty("account_id").GetString(), Is.EqualTo(person));
        Assert.That(view.GetProperty("email").GetString(), Is.EqualTo(WindletServerFactory.Email), "the email the sign-in verified");
        Assert.That(view.GetProperty("keys").GetArrayLength(), Is.EqualTo(0), "no key yet: the person mints one, or approves an agent");

        await Testbed.OwnCardFor(_factory, person);
        var sent = await client.PostAsync($"/api/best/tenants/{person}/commands",
            Testbed.Envelope("run-job", "RunJob", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = person, Model = Testbed.OwnModel, Image = "ghcr.io/example/hello:1" }));
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), await sent.Content.ReadAsStringAsync());
    }

    [Test]
    public async Task A_session_opens_only_its_own_account()
    {
        var person = Guid.NewGuid().ToString();
        using var client = _factory.WithSession(person);
        var other = await client.GetAsync($"/api/best/tenants/{Guid.NewGuid()}/queries/get-account");
        Assert.That(other.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That((await Testbed.Json(other)).GetProperty("error").GetProperty("code").GetString(), Is.EqualTo("FORBIDDEN"));

        var smuggled = await client.PostAsync($"/api/best/tenants/{person}/commands",
            Testbed.Envelope("run-job", "RunJob", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = "someone-else", Model = Testbed.OwnModel, Image = "x" }));
        Assert.That(smuggled.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), "a payload naming another tenant is refused, as for a key");
    }

    [Test]
    public async Task An_expired_forged_or_foreign_session_is_no_session()
    {
        var person = Guid.NewGuid().ToString();
        foreach (var token in new[]
                 {
                     Testbed.Session(person, expires: DateTime.UtcNow.AddMinutes(-10)),
                     Testbed.Session(person, key: new RsaSecurityKey(RSA.Create(2048)) { KeyId = "hanko-test" }),
                     Testbed.Session(person, issuer: "https://someone-else.hanko.io"),
                     Testbed.Session(person, audience: "another.site")
                 })
        {
            using var client = _factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            Assert.That((await client.GetAsync($"/api/best/tenants/{person}/queries/get-account")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        }
        using var nobody = _factory.CreateClient();
        Assert.That((await nobody.GetAsync($"/api/best/tenants/{person}/queries/get-account")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    [Test]
    public async Task The_person_mints_keys_each_shown_once_and_a_new_one_cuts_off_none()
    {
        var person = Guid.NewGuid().ToString();
        var first = await Testbed.KeyFor(_factory, person, "laptop");
        using var withFirst = _factory.WithKey(first);
        Assert.That((await withFirst.GetAsync($"/api/best/tenants/{person}/queries/get-orders")).StatusCode, Is.EqualTo(HttpStatusCode.OK));

        var second = await Testbed.KeyFor(_factory, person, "office");
        Assert.That(second, Is.Not.EqualTo(first));
        Assert.That((await withFirst.GetAsync($"/api/best/tenants/{person}/queries/get-orders")).StatusCode, Is.EqualTo(HttpStatusCode.OK), "a new key cuts off none");

        using var withSecond = _factory.WithKey(second);
        var keys = (await Testbed.Json(await withSecond.GetAsync($"/api/best/tenants/{person}/queries/get-account"))).GetProperty("keys").EnumerateArray().Where(k => k.GetProperty("kind").GetString() == "agent").ToList();
        Assert.That(keys.Select(k => k.GetProperty("label").GetString()), Is.EquivalentTo(new[] { "laptop", "office" }));
        Assert.That(keys.All(k => k.TryGetProperty("id", out var id) && id.GetString() is { Length: > 0 }), Is.True);
        Assert.That(JsonSerializer.Serialize(keys), Does.Not.Contain(second).And.Not.Contain(first).And.Not.Contain(AuthConstants.Sha256Hex(second)), "never the key itself, nor its hash");
        var ids = keys.ToDictionary(k => k.GetProperty("label").GetString()!, k => k.GetProperty("id").GetString()!);

        var another = await withSecond.PostAsync($"/api/best/tenants/{person}/commands", Testbed.Envelope("revoke-api-key", "RevokeApiKey", new { TenantId = person, KeyId = ids["laptop"] }));
        Assert.That(another.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), "an agent may end no other's key: " + await another.Content.ReadAsStringAsync());
        Assert.That((await withFirst.GetAsync($"/api/best/tenants/{person}/queries/get-orders")).StatusCode, Is.EqualTo(HttpStatusCode.OK));

        var revoked = await withSecond.PostAsync($"/api/best/tenants/{person}/commands", Testbed.Envelope("revoke-api-key", "RevokeApiKey", new { TenantId = person }));
        Assert.That(revoked.StatusCode, Is.EqualTo(HttpStatusCode.Created), await revoked.Content.ReadAsStringAsync());
        Assert.That((await withSecond.GetAsync($"/api/best/tenants/{person}/queries/get-orders")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), "an agent may end its own key");
        Assert.That((await withFirst.GetAsync($"/api/best/tenants/{person}/queries/get-orders")).StatusCode, Is.EqualTo(HttpStatusCode.OK), "and only its own");
    }

    [Test]
    public async Task The_person_revokes_one_key_by_its_id_and_a_revoke_naming_no_key_it_holds_is_refused()
    {
        var person = Guid.NewGuid().ToString();
        var first = await Testbed.KeyFor(_factory, person, "laptop");
        var second = await Testbed.KeyFor(_factory, person, "office");
        using var session = _factory.WithSession(person);
        Task<HttpResponseMessage> Revoke(object data) => session.PostAsync($"/api/best/tenants/{person}/commands", Testbed.Envelope("revoke-api-key", "RevokeApiKey", data));

        var none = await Revoke(new { TenantId = person });
        Assert.That(none.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "the person says which");
        Assert.That(await none.Content.ReadAsStringAsync(), Does.Contain("KeyId"));
        var unknown = await Revoke(new { TenantId = person, KeyId = "0000000000000000" });
        Assert.That(unknown.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await unknown.Content.ReadAsStringAsync(), Does.Contain("KeyId"));

        var id = _factory.Accounting.Account(person)!.ApiKeys.Single(k => k.Label == "laptop").Id;
        Assert.That((await Revoke(new { TenantId = person, KeyId = id })).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        using var withFirst = _factory.WithKey(first);
        using var withSecond = _factory.WithKey(second);
        Assert.That((await withFirst.GetAsync($"/api/best/tenants/{person}/queries/get-orders")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), "gone when the 201 came");
        Assert.That((await withSecond.GetAsync($"/api/best/tenants/{person}/queries/get-orders")).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That((await Revoke(new { TenantId = person, KeyId = id })).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "the same key again is no key it holds");
    }

    [Test]
    public async Task Past_the_most_keys_a_new_one_is_refused_saying_to_revoke_one()
    {
        var person = Guid.NewGuid().ToString();
        for (var i = 0; i < Account.MaxAgentKeys; i++) await Testbed.KeyFor(_factory, person, $"key {i}");

        using var session = _factory.WithSession(person);
        var refused = await session.PostAsync($"/api/best/tenants/{person}/commands", Testbed.Envelope("generate-api-key", "GenerateApiKey", new { TenantId = person, Label = "one too many" }));
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await refused.Content.ReadAsStringAsync(), Does.Contain("Revoke one first").And.Contain("KeyId"));
        Assert.That(_factory.Accounting.Account(person)!.ApiKeys, Has.Count.EqualTo(Account.MaxAgentKeys));
    }

    [Test]
    public async Task A_key_from_before_several_keys_opens_the_account_is_listed_as_default_and_counts_towards_the_most()
    {
        var person = Guid.NewGuid().ToString();
        var fresh = await Testbed.KeyFor(_factory, person, "office");
        const string held = "held-since-before";
        _factory.Accounting.KeyFromBefore(person, AuthConstants.Sha256Hex(held), "windlet");

        using var old = _factory.WithKey(held);
        var view = await Testbed.Json(await old.GetAsync($"/api/best/tenants/{person}/queries/get-account"));
        var agents = view.GetProperty("keys").EnumerateArray().Where(k => k.GetProperty("kind").GetString() == "agent").ToList();
        Assert.That(agents.Select(k => (k.GetProperty("id").GetString(), k.GetProperty("label").GetString())), Does.Contain(("default", (string?)"windlet")));
        Assert.That(agents, Has.Count.EqualTo(2));

        for (var i = 0; i < Account.MaxAgentKeys - 2; i++) await Testbed.KeyFor(_factory, person, $"key {i}");
        using var session = _factory.WithSession(person);
        var refused = await session.PostAsync($"/api/best/tenants/{person}/commands", Testbed.Envelope("generate-api-key", "GenerateApiKey", new { TenantId = person, Label = "one too many" }));
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "the one from before is one of the ten");

        var ended = await old.PostAsync($"/api/best/tenants/{person}/commands", Testbed.Envelope("revoke-api-key", "RevokeApiKey", new { TenantId = person }));
        Assert.That(ended.StatusCode, Is.EqualTo(HttpStatusCode.Created), await ended.Content.ReadAsStringAsync());
        Assert.That((await old.GetAsync($"/api/best/tenants/{person}/queries/get-orders")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        using var withFresh = _factory.WithKey(fresh);
        Assert.That((await withFresh.GetAsync($"/api/best/tenants/{person}/queries/get-orders")).StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }
}
