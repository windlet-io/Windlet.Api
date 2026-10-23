using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Api.Baas.Auth;
using Contracts.Model.Accounting;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using NUnit.Framework;
using Tests.Fakes;

namespace Tests;

/// <summary>
/// The signed-in person's session on the BaaS's tenant surface (2026-09-25), for the studio assistant on the page: the same
/// gates as the account's key, and nothing more. The key set Hanko would publish is a test key here.
/// </summary>
public class SessionTests
{
    private const string Tenant = "6f2a1c4e-1111-4bbb-9ccc-000000000001";
    private const string Issuer = "https://hanko.test";
    private const string Audience = "synion.test";
    private static readonly RsaSecurityKey Key = new(RSA.Create(2048)) { KeyId = "hanko-test" };

    private SessionBaasFactory _factory = null!;

    [SetUp]
    public void SetUp() => _factory = new SessionBaasFactory(new FakeDataReader
    {
        FakeUserProfile = new UserProfile { Id = Tenant, LicenseName = "Beta", Email = "a@example.com", Hash = "not-the-session" }
    });

    [TearDown]
    public void TearDown() => _factory.Dispose();

    [Test]
    public async Task A_signed_in_persons_session_reads_and_writes_their_own_account_like_its_key()
    {
        var client = Client(Session(Tenant));

        var catalogue = await client.GetAsync($"/api/best/tenants/{Tenant}/commands");
        Assert.That(catalogue.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var names = JsonDocument.Parse(await catalogue.Content.ReadAsStringAsync()).RootElement.GetProperty("commands").EnumerateArray().Select(c => c.GetProperty("schema").GetString()).ToList();
        Assert.That(names, Does.Contain("start-project"));
        Assert.That(names, Does.Not.Contain("purge-asset"), "a session sees the tenant's catalogue, not the platform's");

        var sent = await client.PostAsync($"/api/best/tenants/{Tenant}/commands", Envelope("start-project", "StartProject",
            new { CorrelationId = "aaaaaaaa-0000-4000-8000-00000000000a", TenantId = Tenant, Name = "From the page" }));
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), await sent.Content.ReadAsStringAsync());
    }

    [Test]
    public async Task A_session_opens_only_its_own_account()
    {
        var client = Client(Session(Tenant));

        Assert.That((await client.GetAsync("/api/best/tenants/tenant-b/commands")).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        var smuggled = await client.PostAsync($"/api/best/tenants/{Tenant}/commands", Envelope("start-project", "StartProject",
            new { CorrelationId = "aaaaaaaa-0000-4000-8000-00000000000b", TenantId = "tenant-b", Name = "Not mine" }));
        Assert.That(smuggled.IsSuccessStatusCode, Is.False, "a payload naming another tenant is refused, as for a key");
    }

    [Test]
    public async Task An_expired_or_forged_session_is_no_session()
    {
        var expired = Session(Tenant, expires: DateTime.UtcNow.AddMinutes(-10));
        var forged = Session(Tenant, key: new RsaSecurityKey(RSA.Create(2048)) { KeyId = "hanko-test" });
        var elsewhere = Session(Tenant, issuer: "https://someone-else.hanko.io");

        foreach (var token in new[] { expired, forged, elsewhere })
            Assert.That((await Client(token).GetAsync($"/api/best/tenants/{Tenant}/commands")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    [Test]
    public async Task A_session_cannot_send_what_the_accounts_key_cannot()
    {
        var client = Client(Session(Tenant));

        var purge = await client.PostAsync($"/api/best/tenants/{Tenant}/commands", Envelope("purge-asset", "PurgeAsset",
            new { CorrelationId = "aaaaaaaa-0000-4000-8000-00000000000c", TenantId = Tenant, AssetId = "asset://render/aaaaaaaa-0000-4000-8000-00000000000d" }));
        Assert.That(purge.IsSuccessStatusCode, Is.False, "a platform command stays the platform's");
    }

    [Test]
    public async Task Each_session_spends_its_own_accounts_allowance_not_its_addresss()
    {
        // Every call the studio assistant makes comes from the Api host's one address: by address, all its users would share one bucket.
        using var factory = new SessionBaasFactory(new FakeDataReader(), globalPermitLimit: 2);
        HttpClient As(string tenant) { var c = factory.CreateClient(); c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Session(tenant)); return c; }
        var (first, second) = (As(Tenant), As("6f2a1c4e-1111-4bbb-9ccc-000000000002"));

        for (var i = 0; i < 2; i++) Assert.That((await first.GetAsync($"/api/best/tenants/{Tenant}/commands")).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That((await first.GetAsync($"/api/best/tenants/{Tenant}/commands")).StatusCode, Is.EqualTo(HttpStatusCode.TooManyRequests));
        Assert.That((await second.GetAsync("/api/best/tenants/6f2a1c4e-1111-4bbb-9ccc-000000000002/commands")).StatusCode, Is.EqualTo(HttpStatusCode.OK),
            "another account, same address: its own allowance");
    }

    /// <summary>
    /// The Hanko project's App URL moves from synion.io to sudio.io (Synion.Docs#110), and the audience its sessions carry may move
    /// with it: the setting lists every audience, comma-separated as the admin lane's, so nobody is locked out during the move.
    /// </summary>
    [Test]
    public async Task A_session_carrying_any_audience_the_setting_lists_opens_the_account_and_no_other_audience_does()
    {
        using var both = new SessionBaasFactory(new FakeDataReader(), audience: "synion.io,sudio.io");
        async Task<HttpStatusCode> Read(SessionBaasFactory factory, string audience)
        {
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Session(Tenant, audience: audience));
            return (await client.GetAsync($"/api/best/tenants/{Tenant}/commands")).StatusCode;
        }

        Assert.That(await Read(both, "sudio.io"), Is.EqualTo(HttpStatusCode.OK), "the second audience of the list");
        Assert.That(await Read(both, "synion.io"), Is.EqualTo(HttpStatusCode.OK), "and the first");
        Assert.That(await Read(both, "someone-else.io"), Is.EqualTo(HttpStatusCode.Unauthorized), "an audience the list does not hold");
        Assert.That(await Read(_factory, Audience), Is.EqualTo(HttpStatusCode.OK), "one audience alone works as it always did");
        Assert.That(await Read(_factory, "sudio.io"), Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    /// <summary>The same on the Api host, where the page's own server sends the person's session (Synion.Docs#110).</summary>
    [Test]
    public async Task The_Api_host_takes_a_session_carrying_any_audience_the_setting_lists_and_no_other()
    {
        var reader = new FakeDataReader { FakeUserProfile = new UserProfile { Id = Tenant, LicenseName = "Beta", Email = "a@example.com" } };
        using var both = new SessionApiFactory(reader, "synion.io,sudio.io");
        using var one = new SessionApiFactory(reader, Audience);
        async Task<HttpStatusCode> Exists(SessionApiFactory factory, string audience)
        {
            using var client = factory.CreateClient();
            using var request = new HttpRequestMessage(HttpMethod.Head, $"/api/synion/tenants/{Tenant}");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Session(Tenant, audience: audience));
            return (await client.SendAsync(request)).StatusCode;
        }

        Assert.That(await Exists(both, "sudio.io"), Is.EqualTo(HttpStatusCode.NoContent), "the second audience of the list");
        Assert.That(await Exists(both, "synion.io"), Is.EqualTo(HttpStatusCode.NoContent), "and the first");
        Assert.That(await Exists(both, "someone-else.io"), Is.EqualTo(HttpStatusCode.Unauthorized), "an audience the list does not hold");
        Assert.That(await Exists(both, "synion.io,sudio.io"), Is.EqualTo(HttpStatusCode.Unauthorized), "the setting's text is no audience of its own");
        Assert.That(await Exists(one, Audience), Is.EqualTo(HttpStatusCode.NoContent), "one audience alone works as it always did");
        Assert.That(await Exists(one, "sudio.io"), Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    [Test]
    public void A_slow_Hanko_holds_the_first_session_for_seconds_at_most_and_never_one_that_has_keys()
    {
        var hang = new TaskCompletionSource<HttpResponseMessage>();
        var keys = new HankoKeys(new Contracts.Model.JwtSettings { JwksEndpoint = "http://hanko.test/.well-known/jwks.json" }, new OneClient(new Hanging(hang.Task)),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<HankoKeys>.Instance);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.That(keys.Get("hanko-test"), Is.Empty);
        Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(8)), "bounded, not the client's default 100 s");
        hang.SetCanceled(); // as the client's own timeout ends the read
        watch.Restart();
        Assert.That(keys.Get("hanko-test"), Is.Empty);
        Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(1)), "a read that ended is not tried again within the minute, and nobody waits");
    }

    /// <summary>
    /// The host starts the first read as it starts; a session that arrives while that read is still running waits for it, rather than
    /// finding no keys and answering 401 (Synion.Docs#79).
    /// </summary>
    [Test]
    public void A_session_arriving_during_the_read_the_host_started_waits_for_it()
    {
        using var rsa = RSA.Create(2048);
        var p = rsa.ExportParameters(false);
        var jwks = $$"""{"keys":[{"kty":"RSA","use":"sig","kid":"k1","n":"{{Microsoft.IdentityModel.Tokens.Base64UrlEncoder.Encode(p.Modulus)}}","e":"{{Microsoft.IdentityModel.Tokens.Base64UrlEncoder.Encode(p.Exponent)}}"}]}""";
        var answer = new TaskCompletionSource<HttpResponseMessage>();
        var keys = new HankoKeys(new Contracts.Model.JwtSettings { JwksEndpoint = "http://hanko.test/.well-known/jwks.json" }, new OneClient(new Hanging(answer.Task)),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<HankoKeys>.Instance);
        keys.Refresh(); // as HankoKeysAtStart does
        _ = Task.Delay(300).ContinueWith(_ => answer.SetResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(jwks, Encoding.UTF8, "application/json") }));

        Assert.That(keys.Get("k1").Select(k => k.KeyId), Is.EqualTo(new[] { "k1" }), "the first session waits for that read");
    }

    private sealed class Hanging(Task<HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => answer;
    }

    private sealed class OneClient(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
    }

    private HttpClient Client(string bearer)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return client;
    }

    private static string Session(string subject, DateTime? expires = null, RsaSecurityKey? key = null, string issuer = Issuer, string audience = Audience) =>
        new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = audience,
            Subject = new ClaimsIdentity([new Claim("sub", subject)]),
            NotBefore = (expires ?? DateTime.UtcNow.AddMinutes(10)).AddHours(-1),
            Expires = expires ?? DateTime.UtcNow.AddMinutes(10),
            SigningCredentials = new SigningCredentials(key ?? Key, SecurityAlgorithms.RsaSha256)
        });

    private static StringContent Envelope(string schema, string type, object data) =>
        new(JsonSerializer.Serialize(new
        {
            specversion = "1.0",
            id = Guid.NewGuid().ToString(),
            source = "synion-studio-assistant",
            type,
            datacontenttype = "application/json",
            dataschema = $"{schema}/1.0",
            data
        }), Encoding.UTF8, "application/json");

    /// <summary>The BaaS under test with Hanko's settings pointed at a test issuer, and its key set replaced by the test key.</summary>
    private sealed class SessionBaasFactory(FakeDataReader reader, int globalPermitLimit = 0, string audience = Audience) : BaasServerFactory(reader)
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            if (globalPermitLimit > 0) builder.UseSetting("RateLimit:GlobalPermitLimit", globalPermitLimit.ToString());
            builder.UseSetting("JwtSettings:Issuer", Issuer);
            builder.UseSetting("JwtSettings:Audience", audience);
            builder.UseSetting("JwtSettings:JwksEndpoint", "http://127.0.0.1:9/.well-known/jwks.json");
            builder.ConfigureServices(services =>
            {
                foreach (var d in services.Where(d => d.ServiceType == typeof(IHankoKeys)).ToList()) services.Remove(d);
                services.AddSingleton<IHankoKeys>(new TestKeys());
            });
        }
    }

    /// <summary>The Api host under test (environment Test, so its authorization holds) with Hanko's audience as given, and the test key.</summary>
    private sealed class SessionApiFactory(FakeDataReader reader, string audience) : ApiServerFactory(reader)
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("JwtSettings:Issuer", Issuer);
            builder.UseSetting("JwtSettings:Audience", audience);
            builder.ConfigureServices(services => services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme,
                options => options.TokenValidationParameters.IssuerSigningKeyResolver = (_, _, _, _) => [Key]));
        }
    }

    private sealed class TestKeys : IHankoKeys
    {
        public IEnumerable<SecurityKey> Get(string? keyId) => [Key];
    }
}
