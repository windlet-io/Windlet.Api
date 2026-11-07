using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Windlet.Services.Platform;
using Windlet.Services.Queries;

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
        return await Validated(raw);
    }

    private static async Task<JsonWebToken> Validated(string raw)
    {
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
        Assert.That(registry.GetProperty("login").GetProperty("password").GetString(), Does.Contain("best credential <connection>"));
        Assert.That(registry.GetProperty("quota_bytes").GetInt64(), Is.EqualTo(50L * 1024 * 1024 * 1024));
        Assert.That(registry.GetProperty("untagged").GetString(), Does.Contain("every Sunday from 03:30 UTC"));

        var catalogue = await Testbed.Json(await agent.GetAsync($"/api/best/tenants/{person}/queries"));
        Assert.That(catalogue.ToString(), Does.Contain("get-registry"));
        Assert.That(catalogue.ToString(), Does.Contain("more than an hour").And.Contain("Content-Range").And.Contain("closing PUT"),
            "it says what bounds one upload and that a layer is pushed in parts, chunked PATCHes, when the link cannot send it in that (spec#286)");
        Assert.That((await _http.GetAsync("/api/best/public/queries/get-registry")).StatusCode, Is.Not.EqualTo(HttpStatusCode.OK), "an account's, not the public's");
    }

    private static Task<HttpResponseMessage> RunJob(HttpClient agent, string tenant, string image, string? order = null) =>
        agent.PostAsync($"/api/best/tenants/{tenant}/commands",
            Testbed.Envelope("run-job", "RunJob", new { CorrelationId = order ?? Guid.NewGuid().ToString(), TenantId = tenant, Size = "small", Image = image, Args = Array.Empty<string>() }));

    [Test]
    public async Task An_order_runs_an_image_of_the_registry_only_from_its_own_accounts_namespace()
    {
        var person = Guid.NewGuid().ToString();
        var other = Guid.NewGuid().ToString();
        using var agent = _factory.WithKey(await Testbed.KeyFor(_factory, person));
        var host = WindletServerFactory.RegistryHost;

        foreach (var image in new[] { $"{host}/{person}/qwen-coder:1", $"{host}/{person}/tools/train@sha256:{new string('a', 64)}", $"{host.ToUpperInvariant()}/{person}/x:1" })
        {
            var taken = await RunJob(agent, person, image);
            Assert.That(taken.StatusCode, Is.EqualTo(HttpStatusCode.Created), $"{image}: {await taken.Content.ReadAsStringAsync()}");
        }
        foreach (var image in new[] { $"{host}/{other}/qwen-coder:1", $"{host}/{person}:1", $"{host}/{person}x/a:1", $"{host}/library/busybox:1" })
        {
            var refused = await RunJob(agent, person, image);
            Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), image);
            var body = await refused.Content.ReadAsStringAsync();
            Assert.That(body, Does.Contain("Image").And.Contain($"{host}/{person}/"), "the refusal names the field and the namespace to push to");
        }
    }

    [Test]
    public async Task The_platforms_registry_on_a_local_address_is_its_own_not_a_local_one()
    {
        using var factory = new WindletServerFactory();
        factory.Settings["Registry:Host"] = "localhost:5187";
        using var http = factory.CreateClient();
        var person = Guid.NewGuid().ToString();
        using var agent = factory.WithKey(await Testbed.KeyFor(factory, person));

        var taken = await RunJob(agent, person, $"localhost:5187/{person}/smoke:1");
        Assert.That(taken.StatusCode, Is.EqualTo(HttpStatusCode.Created), await taken.Content.ReadAsStringAsync());
        Assert.That((await RunJob(agent, person, $"localhost:5188/{person}/smoke:1")).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "another local registry is still refused");
    }

    /// <summary>An order of a fresh account's, placed on lab-a of a fresh operator's; its image from <paramref name="image"/>, given the renter's id.</summary>
    private async Task<(string Renter, string Operator, string Node, string NodeKey, string Order)> PlacedOrder(Func<string, string> image)
    {
        var renter = Guid.NewGuid().ToString();
        var @operator = Guid.NewGuid().ToString();
        using var agent = _factory.WithKey(await Testbed.KeyFor(_factory, renter));
        var (key, node, _) = await Testbed.NodeKeyFor(_factory, @operator, "lab-a");
        var order = Guid.NewGuid().ToString();
        var ordered = await RunJob(agent, renter, image(renter), order);
        Assert.That(ordered.StatusCode, Is.EqualTo(HttpStatusCode.Created), await ordered.Content.ReadAsStringAsync());
        _factory.Market.Place(order, @operator, node);
        return (renter, @operator, node, key, order);
    }

    private static Task<HttpResponseMessage> PullCredential(HttpClient who, string tenant, string order) =>
        who.GetAsync($"/api/best/tenants/{tenant}/queries/get-pull-credential?order={order}");

    [Test]
    public async Task The_node_an_order_is_placed_on_is_given_a_pull_of_that_orders_repository_alone()
    {
        var (renter, @operator, node, key, order) = await PlacedOrder(renter => $"{WindletServerFactory.RegistryHost}/{renter}/qwen-coder:1");
        using var nodeClient = _factory.WithKey(key);

        var answer = await PullCredential(nodeClient, @operator, order);
        Assert.That(answer.StatusCode, Is.EqualTo(HttpStatusCode.OK), await answer.Content.ReadAsStringAsync());
        Assert.That(answer.Headers.CacheControl!.NoStore, Is.True, "a credential is kept by no cache");
        var body = await Testbed.Json(answer);
        var token = await Validated(body.GetProperty("token").GetString()!);
        Assert.That(body.GetProperty("registry").GetString(), Is.EqualTo(WindletServerFactory.RegistryHost));
        Assert.That(body.GetProperty("expires_in").GetInt32(), Is.EqualTo(6 * 60 * 60), "as long as a node allows a pull to run, since the engine cannot ask for another partway");
        Assert.That(token.ValidTo, Is.EqualTo(DateTime.UtcNow.AddHours(6)).Within(TimeSpan.FromMinutes(1)));
        Assert.That(Access(token), Is.EquivalentTo(new[] { ($"{renter}/qwen-coder", new[] { "pull" }) }), "pull, never push, and that one repository");
        Assert.That(token.Subject, Is.EqualTo($"node:{@operator}/{node}"));

        var catalogue = await Testbed.Json(await nodeClient.GetAsync($"/api/best/tenants/{@operator}/queries"));
        Assert.That(catalogue.ToString(), Does.Contain("get-pull-credential"));
    }

    [Test]
    public async Task A_node_that_asks_before_its_order_reads_as_placed_is_answered_once_it_does()
    {
        var renter = Guid.NewGuid().ToString();
        var @operator = Guid.NewGuid().ToString();
        using var agent = _factory.WithKey(await Testbed.KeyFor(_factory, renter));
        var (key, node, _) = await Testbed.NodeKeyFor(_factory, @operator, "lab-a");
        using var nodeClient = _factory.WithKey(key);
        var order = Guid.NewGuid().ToString();
        var ordered = await RunJob(agent, renter, $"{WindletServerFactory.RegistryHost}/{renter}/qwen-coder:1", order);
        Assert.That(ordered.StatusCode, Is.EqualTo(HttpStatusCode.Created), await ordered.Content.ReadAsStringAsync());

        var asked = PullCredential(nodeClient, @operator, order);
        await Task.Delay(500);
        _factory.Market.Place(order, @operator, node);
        var answer = await asked;
        Assert.That(answer.StatusCode, Is.EqualTo(HttpStatusCode.OK), await answer.Content.ReadAsStringAsync());
    }

    [Test]
    public async Task No_other_node_nor_the_account_nor_an_ended_order_is_given_one()
    {
        var (renter, @operator, _, key, order) = await PlacedOrder(renter => $"{WindletServerFactory.RegistryHost}/{renter}/qwen-coder:1");
        using var nodeClient = _factory.WithKey(key);
        var (otherKey, _, _) = await Testbed.NodeKeyFor(_factory, @operator, "lab-b");
        using var otherNode = _factory.WithKey(otherKey);
        var (strangerKey, _, _) = await Testbed.NodeKeyFor(_factory, Guid.NewGuid().ToString(), "lab-a");
        using var stranger = _factory.WithKey(strangerKey);
        using var agent = _factory.WithKey(await Testbed.KeyFor(_factory, renter));

        Assert.That((await PullCredential(otherNode, @operator, order)).StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "another node of the same operator");
        Assert.That((await PullCredential(nodeClient, @operator, Guid.NewGuid().ToString())).StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "an order that is not there");
        Assert.That((await PullCredential(agent, renter, order)).StatusCode, Is.Not.EqualTo(HttpStatusCode.OK), "the account pulls with its own login, not this");
        var strangers = await stranger.GetAsync($"/api/best/tenants/{@operator}/queries/get-pull-credential?order={order}");
        Assert.That(strangers.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), "a node's key opens its own account's route only");

        _factory.Market.End(order, "finished", "exit 0");
        Assert.That((await PullCredential(nodeClient, @operator, order)).StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "an ended order pulls nothing");
    }

    [Test]
    public async Task An_order_whose_image_is_not_on_the_registry_needs_no_credential()
    {
        var (_, @operator, _, key, order) = await PlacedOrder(_ => "nvidia/cuda:13.0-base");
        using var nodeClient = _factory.WithKey(key);

        var refused = await PullCredential(nodeClient, @operator, order);
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await refused.Content.ReadAsStringAsync(), Does.Contain("NOT_ON_REGISTRY"));
    }

    private const string SpeedTest = "stacks/speed-test@sha256:5e2bf57d3f40c4b6df69daf1936cb766f832374b4fc0259a7cbff06e2f70f269";

    [Test]
    public async Task A_node_is_given_the_layer_it_measures_its_link_by_and_a_pull_of_that_repository_alone()
    {
        using var factory = new WindletServerFactory();
        factory.Settings["Registry:SpeedTest"] = SpeedTest;
        using var http = factory.CreateClient();
        var @operator = Guid.NewGuid().ToString();
        var (key, node, _) = await Testbed.NodeKeyFor(factory, @operator, "lab-a");
        using var nodeClient = factory.WithKey(key);

        var answer = await nodeClient.GetAsync($"/api/best/tenants/{@operator}/queries/get-speed-test");
        Assert.That(answer.StatusCode, Is.EqualTo(HttpStatusCode.OK), await answer.Content.ReadAsStringAsync());
        Assert.That(answer.Headers.CacheControl!.NoStore, Is.True, "a credential is kept by no cache");
        var body = await Testbed.Json(answer);
        Assert.That(body.GetProperty("url").GetString(), Is.EqualTo($"https://{WindletServerFactory.RegistryHost}/v2/stacks/speed-test/blobs/sha256:5e2bf57d3f40c4b6df69daf1936cb766f832374b4fc0259a7cbff06e2f70f269"));
        Assert.That((body.GetProperty("seconds").GetInt32(), body.GetProperty("max_bytes").GetInt64()), Is.EqualTo((RegistryQueries.SpeedTestSeconds, RegistryQueries.SpeedTestBytes)));
        var token = await Validated(body.GetProperty("token").GetString()!);
        Assert.That(Access(token), Is.EquivalentTo(new[] { ("stacks/speed-test", new[] { "pull" }) }), "pull, never push, and that one repository");
        Assert.That(token.Subject, Is.EqualTo($"node:{@operator}/{node}"));

        var person = Guid.NewGuid().ToString();
        using var agent = factory.WithKey(await Testbed.KeyFor(factory, person));
        Assert.That((await agent.GetAsync($"/api/best/tenants/{person}/queries/get-speed-test")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "an account's key is given none");
    }

    [Test]
    public async Task A_node_is_told_there_is_nothing_to_measure_when_no_layer_is_named_and_a_local_registry_is_plain_http()
    {
        using (var factory = new WindletServerFactory())
        {
            factory.Settings["Registry:SpeedTest"] = "";
            using var http = factory.CreateClient();
            var @operator = Guid.NewGuid().ToString();
            var (key, _, _) = await Testbed.NodeKeyFor(factory, @operator, "lab-a");
            using var nodeClient = factory.WithKey(key);
            var none = await nodeClient.GetAsync($"/api/best/tenants/{@operator}/queries/get-speed-test");
            Assert.That(none.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That(await none.Content.ReadAsStringAsync(), Does.Contain("NOTHING_TO_MEASURE"));
        }
        using (var factory = new WindletServerFactory())
        {
            factory.Settings["Registry:Host"] = "localhost:5187";
            factory.Settings["Registry:SpeedTest"] = SpeedTest;
            using var http = factory.CreateClient();
            var @operator = Guid.NewGuid().ToString();
            var (key, _, _) = await Testbed.NodeKeyFor(factory, @operator, "lab-a");
            using var nodeClient = factory.WithKey(key);
            var body = await Testbed.Json(await nodeClient.GetAsync($"/api/best/tenants/{@operator}/queries/get-speed-test"));
            Assert.That(body.GetProperty("url").GetString(), Does.StartWith("http://localhost:5187/v2/stacks/speed-test/blobs/"), "the testbed's registry, as Docker speaks to it");
        }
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
        Assert.That((await Testbed.Json(await agent.GetAsync($"/api/best/tenants/{person}/workflows"))).ToString(), Does.Not.Contain(PushAndRun), "a recipe whose query this host does not answer is not published");
    }

    private const string PushAndRun = "io.windlet.workflows.push-and-run-an-image";

    [Test]
    public async Task The_push_and_run_recipe_leads_from_the_login_to_the_orders_logs_through_live_operations()
    {
        var person = Guid.NewGuid().ToString();
        using var agent = _factory.WithKey(await Testbed.KeyFor(_factory, person));

        var recipe = await Testbed.Json(await agent.GetAsync($"/api/best/tenants/{person}/workflows/{PushAndRun}"));
        var steps = recipe.GetProperty("steps").EnumerateArray().Select(s => s.GetProperty("dataschema").GetString()!).ToList();
        Assert.That(steps.Select(s => s.Split('/')[^2]), Is.EqualTo(new[] { "get-runtimes", "get-registry", "get-menu", "run-job", "get-order", "get-job-logs" }));
        foreach (var url in steps)
            Assert.That((await agent.GetAsync(url)).StatusCode, Is.EqualTo(HttpStatusCode.OK), url);
        var registry = await agent.GetAsync($"/api/best/tenants/{person}/queries/get-registry/1.0");
        Assert.That(await registry.Content.ReadAsStringAsync(), Does.Contain(PushAndRun), "get-registry links the recipe it is a step of");
        Assert.That(await registry.Content.ReadAsStringAsync(), Does.Contain("get-runtimes"), "and the runtimes to build on");
    }
}
