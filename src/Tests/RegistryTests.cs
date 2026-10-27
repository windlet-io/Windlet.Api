using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Windlet.Api.Auth;

namespace Windlet.Tests;

/// <summary>
/// The account's image registry (spec#144): the token endpoint the registry sends a client to grants an account pull and push
/// on the repositories under its own id, logged in with its id and key, and nothing of another account's; get-registry tells
/// the account's agent how to log in, what it may keep and when untagged images go.
/// </summary>
[TestFixture]
public class RegistryTests
{
    private const string Path = "/api/best/auth/registry-token";
    private WindletServerFactory _factory = null!;
    private HttpClient _http = null!;

    [SetUp]
    public void SetUp()
    {
        _factory = new WindletServerFactory();
        _http = _factory.CreateClient();
    }

    [TearDown]
    public void TearDown()
    {
        _http.Dispose();
        _factory.Dispose();
    }

    private Task<HttpResponseMessage> Login(string user, string password, params string[] scopes)
    {
        var query = string.Join("&", new[] { $"service={WindletServerFactory.RegistryHost}" }.Concat(scopes.Select(s => "scope=" + Uri.EscapeDataString(s))));
        var request = new HttpRequestMessage(HttpMethod.Get, $"{Path}?{query}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{password}")));
        return _http.SendAsync(request);
    }

    private static async Task<JsonWebToken> Verified(HttpResponseMessage response)
    {
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), await response.Content.ReadAsStringAsync());
        Assert.That(response.Headers.CacheControl!.NoStore, Is.True);
        var body = await Testbed.Json(response);
        var raw = body.GetProperty("token").GetString()!;
        Assert.That(body.GetProperty("access_token").GetString(), Is.EqualTo(raw));
        var publicKey = new ECDsaSecurityKey(ECDsa.Create(WindletServerFactory.RegistryKey.ExportParameters(false)));
        var result = await new JsonWebTokenHandler().ValidateTokenAsync(raw, new TokenValidationParameters
        {
            ValidIssuer = "windlet.io",
            ValidAudience = WindletServerFactory.RegistryHost,
            IssuerSigningKey = publicKey,
            ValidAlgorithms = [SecurityAlgorithms.EcdsaSha256]
        });
        Assert.That(result.IsValid, Is.True, result.Exception?.Message);
        return (JsonWebToken)result.SecurityToken;
    }

    private static (string Name, string[] Actions)[] Access(JsonWebToken token) =>
        JsonDocument.Parse(Base64UrlEncoder.Decode(token.EncodedPayload)).RootElement.GetProperty("access").EnumerateArray()
            .Select(a =>
            {
                Assert.That(a.GetProperty("type").GetString(), Is.EqualTo("repository"));
                return (a.GetProperty("name").GetString()!, a.GetProperty("actions").EnumerateArray().Select(x => x.GetString()!).ToArray());
            }).ToArray();

    [Test]
    public async Task An_account_logs_in_with_its_key_and_is_granted_its_own_repositories_alone()
    {
        var person = Guid.NewGuid().ToString();
        var other = Guid.NewGuid().ToString();
        var key = await Testbed.KeyFor(_factory, person);

        var token = await Verified(await Login(person, key,
            $"repository:{person}/qwen-coder:pull,push", $"repository:{other}/secret:pull", "registry:catalog:*", $"repository:{person}/tools/train:pull"));

        Assert.That(token.Subject, Is.EqualTo(person));
        Assert.That(Access(token), Is.EquivalentTo(new[] { ($"{person}/qwen-coder", new[] { "pull", "push" }), ($"{person}/tools/train", new[] { "pull" }) }));
        Assert.That(token.ValidTo - token.IssuedAt, Is.EqualTo(TimeSpan.FromSeconds(900)));
    }

    [Test]
    public async Task The_token_names_its_key_by_its_RFC_7638_thumbprint_as_the_registry_finds_it()
    {
        var person = Guid.NewGuid().ToString();
        var token = await Verified(await Login(person, await Testbed.KeyFor(_factory, person)));

        var p = WindletServerFactory.RegistryKey.ExportParameters(false);
        var canonical = $"{{\"crv\":\"P-256\",\"kty\":\"EC\",\"x\":\"{Base64UrlEncoder.Encode(p.Q.X)}\",\"y\":\"{Base64UrlEncoder.Encode(p.Q.Y)}\"}}";
        Assert.That(token.Kid, Is.EqualTo(Base64UrlEncoder.Encode(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)))));
        Assert.That(token.Alg, Is.EqualTo("ES256"));
        Assert.That(Access(token), Is.Empty, "a login asks for no scope and is granted none");
    }

    [Test]
    public async Task A_wrong_key_or_another_accounts_key_is_refused_as_docker_login_reads_it()
    {
        var person = Guid.NewGuid().ToString();
        var other = Guid.NewGuid().ToString();
        await Testbed.KeyFor(_factory, person);
        var othersKey = await Testbed.KeyFor(_factory, other);

        foreach (var (user, password) in new[] { (person, "not-the-key"), (person, othersKey), (Guid.NewGuid().ToString(), othersKey) })
        {
            var refused = await Login(user, password, $"repository:{person}/x:pull");
            Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
            Assert.That(refused.Headers.WwwAuthenticate.ToString(), Does.StartWith("Basic"));
            Assert.That(await refused.Content.ReadAsStringAsync(), Does.Not.Contain(password));
        }
        var anonymous = await _http.GetAsync($"{Path}?service={WindletServerFactory.RegistryHost}&scope=repository:{person}/x:pull");
        Assert.That(anonymous.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), "no anonymous pull");
    }

    [Test]
    public async Task Containerd_asks_with_the_password_grant_and_is_answered_the_same()
    {
        var person = Guid.NewGuid().ToString();
        var key = await Testbed.KeyFor(_factory, person);

        var token = await Verified(await _http.PostAsync(Path, Testbed.Form(("grant_type", "password"), ("service", WindletServerFactory.RegistryHost),
            ("scope", $"repository:{person}/a:pull repository:{person}/b:push,pull"), ("username", person), ("password", key), ("client_id", "containerd-client"))));
        Assert.That(Access(token), Is.EquivalentTo(new[] { ($"{person}/a", new[] { "pull" }), ($"{person}/b", new[] { "pull", "push" }) }));

        var other = await _http.PostAsync(Path, Testbed.Form(("grant_type", "refresh_token"), ("refresh_token", "x")));
        Assert.That(other.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(other.Headers.CacheControl?.NoStore, Is.True, "every answer of a token endpoint is no-store");
    }

    [Test]
    public void A_signing_key_file_that_is_not_there_stops_the_host_at_its_start()
    {
        using var factory = new WindletServerFactory();
        factory.Settings["Registry:SigningKeyFile"] = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"windlet-no-such-key-{Guid.NewGuid()}.pem");
        Assert.Throws<FileNotFoundException>(() => factory.CreateClient());
    }

    [Test]
    public async Task A_token_for_another_service_is_refused()
    {
        var person = Guid.NewGuid().ToString();
        var request = new HttpRequestMessage(HttpMethod.Get, $"{Path}?service=registry.example.com");
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{person}:{await Testbed.KeyFor(_factory, person)}")));
        Assert.That((await _http.SendAsync(request)).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
    }

    [TestCase("repository:acct/:pull")]
    [TestCase("repository:acct:pull")]
    [TestCase("repository:acctx/a:pull")]
    [TestCase("repository:other/acct/a:pull")]
    [TestCase("repository:acct/a:delete")]
    [TestCase("repository:acct/a:*")]
    [TestCase("repository:acct/a")]
    [TestCase("repository(plugin):acct/a:pull")]
    [TestCase("registry:catalog:*")]
    [TestCase("")]
    public void Nothing_outside_the_accounts_namespace_nor_beyond_pull_and_push_is_granted(string scope) =>
        Assert.That(RegistryTokens.Grant("acct", [scope]), Is.Empty);

    [Test]
    public void Scopes_on_one_repository_are_merged()
    {
        var access = RegistryTokens.Grant("acct", ["repository:acct/a:pull", "repository:acct/a:push,delete repository:acct/b:pull", null]);
        Assert.That(access.Select(a => (a.Name, a.Actions)), Is.EquivalentTo(new[] { ("acct/a", new[] { "pull", "push" }), ("acct/b", new[] { "pull" }) }));
    }

    [Test]
    public async Task Get_registry_tells_the_agent_how_to_log_in_what_it_may_keep_and_when_untagged_images_go()
    {
        var person = Guid.NewGuid().ToString();
        using var agent = _factory.WithKey(await Testbed.KeyFor(_factory, person));

        var read = await agent.GetAsync($"/api/best/tenants/{person}/queries/get-registry");
        Assert.That(read.StatusCode, Is.EqualTo(HttpStatusCode.OK), await read.Content.ReadAsStringAsync());
        var registry = await Testbed.Json(read);
        Assert.That(registry.GetProperty("host").GetString(), Is.EqualTo(WindletServerFactory.RegistryHost));
        Assert.That(registry.GetProperty("namespace").GetString(), Is.EqualTo(person));
        Assert.That(registry.GetProperty("login").GetProperty("command").GetString(), Is.EqualTo($"docker login {WindletServerFactory.RegistryHost} --username {person} --password-stdin"));
        Assert.That(registry.GetProperty("quota_bytes").GetInt64(), Is.EqualTo(50L * 1024 * 1024 * 1024));
        Assert.That(registry.GetProperty("untagged").GetString(), Does.Contain("every Sunday from 03:30 UTC"));

        var catalogue = await Testbed.Json(await agent.GetAsync($"/api/best/tenants/{person}/queries"));
        Assert.That(catalogue.ToString(), Does.Contain("get-registry"));
        Assert.That((await _http.GetAsync("/api/best/public/queries/get-registry")).StatusCode, Is.Not.EqualTo(HttpStatusCode.OK), "an account's, not the public's");
    }

    [Test]
    public async Task Without_a_signing_key_there_is_no_registry()
    {
        using var factory = new WindletServerFactory();
        factory.Settings["Registry:SigningKeyFile"] = "";
        using var http = factory.CreateClient();
        var person = Guid.NewGuid().ToString();
        var key = await Testbed.KeyFor(factory, person);

        var request = new HttpRequestMessage(HttpMethod.Get, Path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{person}:{key}")));
        Assert.That((await http.SendAsync(request)).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        using var agent = factory.WithKey(key);
        Assert.That((await agent.GetAsync($"/api/best/tenants/{person}/queries/get-registry")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }
}
