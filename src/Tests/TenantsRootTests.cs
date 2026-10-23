using System.Net;
using System.Text.Json;
using Api.Baas.Auth;
using Contracts.Model.Accounting;
using Tests.Fakes;

namespace Tests;

/// <summary>
/// BEST 0.9.16, Multi-Tenancy rule 6: the tenants root says where a key belongs. Seen live on dotQuant: an agent that kept
/// only its key called the root, got an empty 404 and told the person they had no account. Driven through the real app.
/// </summary>
[TestFixture]
public class TenantsRootTests
{
    private const string Key = "a-key-of-the-account-0123";
    private const string Tenant = "0b9d2f6e-7c1a-4e58-9a3b-5d4c3b2a1f00";

    private static BaasServerFactory Factory(bool lookupFails = false) =>
        new(new FakeDataReader { FakeUserProfile = new UserProfile { Id = Tenant, Hash = AuthConstants.Sha256Hex(Key) }, FailKeyLookup = lookupFails });

    private static async Task<(HttpStatusCode Status, JsonElement Body, HttpResponseMessage Response)> Get(BaasServerFactory factory, string path, string? key)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (key is not null) request.Headers.Add(AuthConstants.ApiKeyHeaderName, key);
        var response = await factory.CreateClient().SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length > 0 ? JsonDocument.Parse(text).RootElement : default, response);
    }

    [TestCase("/api/best/tenants")]
    [TestCase("/api/best/tenants/")]
    public async Task A_key_is_told_the_account_it_opens(string path)
    {
        using var factory = Factory();
        var (status, body, response) = await Get(factory, path, Key);

        Assert.That(status, Is.EqualTo(HttpStatusCode.OK));
        var tenant = body.GetProperty("tenants").EnumerateArray().Single();
        Assert.Multiple(() =>
        {
            Assert.That(tenant.GetProperty("tenant_id").GetString(), Is.EqualTo(Tenant));
            Assert.That(tenant.GetProperty("endpoint").GetString(), Does.EndWith($"/api/best/tenants/{Tenant}"));
            Assert.That(tenant.GetProperty("manifest").GetString(), Does.EndWith($"/.well-known/best/{Tenant}"));
            Assert.That(body.GetProperty("note").GetString(), Does.Contain("ONE account"));
            Assert.That(response.Headers.CacheControl?.NoStore, Is.True, "never cached: it names an account");
        });
    }

    [Test]
    public async Task Without_a_key_it_is_the_401_every_tenant_path_gives_never_an_empty_404()
    {
        using var factory = Factory();
        var (status, body, _) = await Get(factory, "/api/best/tenants", null);

        Assert.That(status, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That(body.GetProperty("error").GetProperty("code").GetString(), Is.EqualTo("NO_API_KEY"));
    }

    [Test]
    public async Task A_key_of_no_account_is_told_so_not_given_an_account()
    {
        using var factory = Factory();
        var (status, body, _) = await Get(factory, "/api/best/tenants", "a-key-nobody-holds-0000");

        Assert.That(status, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That(body.GetProperty("error").GetProperty("code").GetString(), Is.EqualTo("INVALID_API_KEY"));
    }

    [Test]
    public async Task Every_answer_is_no_store_the_401_included()
    {
        using var factory = Factory();
        var (_, _, response) = await Get(factory, "/api/best/tenants", null);
        Assert.That(response.Headers.CacheControl?.NoStore, Is.True);
    }

    [Test]
    public async Task A_failed_lookup_is_a_503_never_a_verdict_on_the_key()
    {
        using var factory = Factory(lookupFails: true);
        var (status, body, _) = await Get(factory, "/api/best/tenants", Key);

        Assert.That(status, Is.EqualTo(HttpStatusCode.ServiceUnavailable));
        Assert.That(body.GetProperty("error").GetProperty("code").GetString(), Is.EqualTo("UNAVAILABLE"));
    }
}
