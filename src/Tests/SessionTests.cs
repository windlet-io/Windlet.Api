using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.IdentityModel.Tokens;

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
        Assert.That(_factory.Platform.Locked(() => _factory.Platform.Account(person)), Is.Null);

        var account = await client.GetAsync($"/api/best/tenants/{person}/queries/get-account");
        Assert.That(account.StatusCode, Is.EqualTo(HttpStatusCode.OK), await account.Content.ReadAsStringAsync());
        var view = await Testbed.Json(account);
        Assert.That(view.GetProperty("account_id").GetString(), Is.EqualTo(person));
        Assert.That(view.GetProperty("email").GetString(), Is.EqualTo(WindletServerFactory.Email), "the email the sign-in verified");
        Assert.That(view.GetProperty("keys").GetArrayLength(), Is.EqualTo(0), "no key yet: the person mints one, or approves an agent");

        var sent = await client.PostAsync($"/api/best/tenants/{person}/commands",
            Testbed.Envelope("run-job", "RunJob", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = person, Size = "small", Image = "ghcr.io/example/hello:1" }));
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
            Testbed.Envelope("run-job", "RunJob", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = "someone-else", Size = "small", Image = "x" }));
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
    public async Task The_person_mints_a_key_shown_once_and_a_new_one_replaces_it()
    {
        var person = Guid.NewGuid().ToString();
        var first = await Testbed.KeyFor(_factory, person, "laptop");
        using var withFirst = _factory.WithKey(first);
        Assert.That((await withFirst.GetAsync($"/api/best/tenants/{person}/queries/get-orders")).StatusCode, Is.EqualTo(HttpStatusCode.OK));

        var second = await Testbed.KeyFor(_factory, person, "office");
        Assert.That(second, Is.Not.EqualTo(first));
        Assert.That((await withFirst.GetAsync($"/api/best/tenants/{person}/queries/get-orders")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), "one key per account: the new one replaced it");

        using var withSecond = _factory.WithKey(second);
        var keys = (await Testbed.Json(await withSecond.GetAsync($"/api/best/tenants/{person}/queries/get-account"))).GetProperty("keys").EnumerateArray().ToList();
        Assert.That(keys.Single(k => k.GetProperty("kind").GetString() == "agent").GetProperty("label").GetString(), Is.EqualTo("office"));
        Assert.That(JsonSerializer.Serialize(keys), Does.Not.Contain(second), "never the key itself");

        var revoked = await withSecond.PostAsync($"/api/best/tenants/{person}/commands", Testbed.Envelope("revoke-api-key", "RevokeApiKey", new { TenantId = person }));
        Assert.That(revoked.StatusCode, Is.EqualTo(HttpStatusCode.Created));
        Assert.That((await withSecond.GetAsync($"/api/best/tenants/{person}/queries/get-orders")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), "an agent may end its own key");
    }
}
