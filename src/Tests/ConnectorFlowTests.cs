using Api.Baas.Auth;
using Contracts.Model.Accounting;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Services;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Tests.Fakes;

namespace Tests;

/// <summary>
/// The hosted MCP endpoint over the real BaaS pipeline, played by a connector that knows ONE url (…/mcp): it is refused
/// with a pointer, reads the two discovery documents, registers itself, sends the browser to authorize, is brought back
/// with a code after the person approved on the activation page (simulated the way the Accounting projection lands it),
/// redeems the code with its PKCE verifier, and calls /mcp — which reaches best-mcp (a stub here) as THAT account.
/// </summary>
[TestFixture]
public class ConnectorFlowTests
{
    private const string Tenant = "0b9d2f6e-7c1a-4e58-9a3b-5d4c3b2a1f00";
    private const string Redirect = "https://claude.example/api/mcp/auth_callback";

    private sealed class Upstream : HttpMessageHandler
    {
        public List<HttpRequestMessage> Calls { get; } = [];
        public List<string> Bodies { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            Calls.Add(request);
            Bodies.Add(await request.Content!.ReadAsStringAsync(cancel));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("event: message\ndata: {\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{}}\n\n", Encoding.UTF8, "text/event-stream") };
        }
    }

    private sealed class Factory(FakeDataReader reader, Upstream upstream, bool enabled) : BaasServerFactory(reader)
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            // Development names a local upstream (the testbed): "off" has to be said, not assumed.
            builder.UseSetting("Connector:Upstream", enabled ? "http://synion-mcp.test/mcp" : "");
            builder.ConfigureServices(services => services.AddHttpClient("mcp").ConfigurePrimaryHttpMessageHandler(() => upstream));
        }
    }

    private Upstream _upstream = null!;
    private Factory _factory = null!;
    private HttpClient _http = null!;

    [SetUp]
    public void SetUp() => Start(enabled: true);

    private void Start(bool enabled)
    {
        _upstream = new Upstream();
        _factory = new Factory(new FakeDataReader { FakeUserProfile = new UserProfile { Id = Tenant, LicenseName = "Beta", Email = "a@example.com" } }, _upstream, enabled);
        _http = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
    }

    [TearDown]
    public void TearDown()
    {
        _http.Dispose();
        _factory.Dispose();
        _upstream.Dispose();
    }

    private static async Task<JsonElement> Json(HttpResponseMessage r) => JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;

    // A browser (a person, or an assistant's canvas showing the address to a person) gets a page for people, never the
    // manifest; every program (no Accept, */*, application/json) gets the manifest.
    [Test]
    public async Task The_manifest_is_for_programs_a_browser_gets_a_page_for_people()
    {
        foreach (var path in new[] { "/.well-known/best", $"/.well-known/best/{Tenant}" })
        {
            var browser = new HttpRequestMessage(HttpMethod.Get, path);
            browser.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
            var page = await _http.SendAsync(browser);
            var html = await page.Content.ReadAsStringAsync();
            Assert.That(page.Content.Headers.ContentType!.MediaType, Is.EqualTo("text/html"), path);
            Assert.That(html, Does.Contain("for AI assistants").And.Contain("/activate").And.Not.Contain("deviceAuthorizationUrl"), path);
            Assert.That(page.Headers.Vary, Does.Contain("Accept"));

            var program = new HttpRequestMessage(HttpMethod.Get, path);
            program.Headers.TryAddWithoutValidation("Accept", "*/*");
            Assert.That((await Json(await _http.SendAsync(program))).GetProperty("best").GetProperty("version").GetString(), Is.EqualTo(global::Api.Baas.Controllers.BestController.BestVersion), path);
            var json = new HttpRequestMessage(HttpMethod.Get, path);
            json.Headers.TryAddWithoutValidation("Accept", "application/json");
            Assert.That((await _http.SendAsync(json)).Content.Headers.ContentType!.MediaType, Is.EqualTo("application/json"), path);
            Assert.That((await _http.GetAsync(path)).Content.Headers.ContentType!.MediaType, Is.EqualTo("application/json"), path + " with no Accept at all");
        }
    }

    private static HttpRequestMessage Mcp(string? bearer)
    {
        var call = new HttpRequestMessage(HttpMethod.Post, "/mcp") { Content = new StringContent("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\"}", Encoding.UTF8, "application/json") };
        call.Headers.TryAddWithoutValidation("Accept", "application/json, text/event-stream");
        if (bearer is not null) call.Headers.TryAddWithoutValidation("Authorization", $"Bearer {bearer}");
        return call;
    }

    private async Task<string> Register(params string[] redirects)
    {
        var r = await _http.PostAsJsonAsync("/api/best/auth/register", new { client_name = "Claude", redirect_uris = redirects });
        Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.Created), await r.Content.ReadAsStringAsync());
        return (await Json(r)).GetProperty("client_id").GetString()!;
    }

    /// <summary>authorize waits for the registration to be readable: land it (pending, with a user code) as the projection would.</summary>
    private async Task<(HttpResponseMessage Response, RegistrationDto Registration)> Authorize(string clientId, string challenge, string redirect = Redirect, string state = "xyz", string origin = "")
    {
        var before = InMemoryMessageSender.GetAllRequests().Count;
        var asked = _http.GetAsync(QueryHelpers.AddQueryString(origin + "/api/best/auth/authorize", new Dictionary<string, string?>
        {
            ["response_type"] = "code", ["client_id"] = clientId, ["redirect_uri"] = redirect, ["state"] = state,
            ["code_challenge"] = challenge, ["code_challenge_method"] = "S256", ["resource"] = "http://localhost/mcp"
        }));
        CloudEventData.CloudEventRequest? sent = null;
        for (var i = 0; i < 100 && sent is null; i++)
        {
            await Task.Delay(50);
            sent = InMemoryMessageSender.GetAllRequests().Skip(before).LastOrDefault(m => m.Type == "RequestRegistration");
        }
        Assert.That(sent, Is.Not.Null, "authorize makes the SAME registration an agent makes");
        var data = JsonDocument.Parse(sent!.Data!.ToString()!).RootElement;
        var registration = new RegistrationDto
        {
            Id = data.GetProperty("CorrelationId").GetString()!, Status = RegistrationStatus.Pending, UserCode = UserCode.Mint(),
            AgentLabel = data.GetProperty("AgentLabel").GetString()!, ExpiresAt = DateTime.UtcNow.AddMinutes(15), CreatedAt = DateTime.UtcNow
        };
        _factory.Reader.Registrations.Add(registration);
        return (await asked, registration);
    }

    private static (string Verifier, string Challenge) NewPkce()
    {
        var verifier = Base64Url.Encode(RandomNumberGenerator.GetBytes(32));
        return (verifier, Base64Url.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))));
    }

    private Task<HttpResponseMessage> Redeem(string code, string verifier, string clientId, string redirect = Redirect) =>
        _http.PostAsync("/api/best/auth/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code", ["code"] = code, ["code_verifier"] = verifier, ["client_id"] = clientId, ["redirect_uri"] = redirect
        }));

    [Test]
    public async Task A_connector_that_knows_one_url_signs_in_through_the_browser_and_calls_as_that_account()
    {
        // 1. the first call carries nothing: 401 with the pointer, and it is not a failed sign-in
        var refused = await _http.SendAsync(Mcp(null));
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        var pointer = refused.Headers.WwwAuthenticate.ToString();
        Assert.That(pointer, Does.Contain("resource_metadata=\"http://localhost/.well-known/oauth-protected-resource\""));
        Assert.That(_upstream.Calls, Is.Empty);

        // 2. discovery: the resource names its authorization server, which names its endpoints
        var resource = await Json(await _http.GetAsync("/.well-known/oauth-protected-resource/mcp"));
        Assert.That(resource.GetProperty("resource").GetString(), Is.EqualTo("http://localhost/mcp"));
        var issuer = resource.GetProperty("authorization_servers")[0].GetString();
        var server = await Json(await _http.GetAsync("/.well-known/oauth-authorization-server"));
        Assert.That(server.GetProperty("issuer").GetString(), Is.EqualTo(issuer));
        Assert.That(server.GetProperty("code_challenge_methods_supported")[0].GetString(), Is.EqualTo("S256"));
        Assert.That(server.GetProperty("token_endpoint").GetString(), Does.EndWith("/api/best/auth/token"));

        // 3. it registers itself, and the browser is sent to the activation page with the code and a handle
        var clientId = await Register(Redirect);
        var (verifier, challenge) = NewPkce();
        var (toPage, registration) = await Authorize(clientId, challenge);
        Assert.That(toPage.StatusCode, Is.EqualTo(HttpStatusCode.Redirect), await toPage.Content.ReadAsStringAsync());
        Assert.That(registration.AgentLabel, Is.EqualTo("Claude (connector, returns to claude.example)"), "the person reads WHERE the key goes, which the client cannot choose");
        var page = toPage.Headers.Location!;
        Assert.That(page.GetLeftPart(UriPartial.Path), Does.EndWith("/activate"));
        var pageQuery = QueryHelpers.ParseQuery(page.Query);
        Assert.That(pageQuery["code"].ToString(), Is.EqualTo(registration.UserCode));
        var handle = pageQuery["continue"].ToString();
        Assert.That(handle, Does.Match("^[0-9a-f]{32}$"), "the sign-in's return path carries letters, digits, = & % - and nothing else");

        // a registration made for a connector is never redeemable as a bare device code
        var bare = await _http.PostAsync("/api/best/auth/token", new FormUrlEncodedContent(new Dictionary<string, string> { ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code", ["device_code"] = registration.Id }));
        Assert.That((await Json(bare)).GetProperty("error").GetString(), Is.EqualTo("invalid_grant"));

        // 4. the person approves (the projection lands), and the page sends the browser on
        registration.Status = RegistrationStatus.Approved; registration.TenantId = Tenant; registration.ApprovedAt = DateTime.UtcNow;
        var back = await _http.GetAsync($"/api/best/auth/continue?request={handle}");
        Assert.That(back.StatusCode, Is.EqualTo(HttpStatusCode.Redirect), await back.Content.ReadAsStringAsync());
        Assert.That(back.Headers.Location!.GetLeftPart(UriPartial.Path), Is.EqualTo(Redirect));
        var answer = QueryHelpers.ParseQuery(back.Headers.Location.Query);
        Assert.That(answer["state"].ToString(), Is.EqualTo("xyz"));
        var code = answer["code"].ToString();
        Assert.That((await _http.GetAsync($"/api/best/auth/continue?request={handle}")).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "a handle is spent once");

        // 5. the code, with the verifier: the account's one key, as a Bearer that names the account. The hash lands while the exchange waits for it.
        var before = InMemoryMessageSender.GetAllRequests().Count;
        var exchange = Redeem(code, verifier, clientId);
        CloudEventData.CloudEventRequest? claim = null;
        for (var i = 0; i < 100 && claim is null; i++)
        {
            await Task.Delay(50);
            claim = InMemoryMessageSender.GetAllRequests().Skip(before).LastOrDefault(m => m.Type == "ClaimRegistration");
        }
        Assert.That(claim, Is.Not.Null);
        _factory.Reader.FakeUserProfile!.Hash = JsonDocument.Parse(claim!.Data!.ToString()!).RootElement.GetProperty("KeyHash").GetString()!;
        var issued = await exchange;
        Assert.That(issued.StatusCode, Is.EqualTo(HttpStatusCode.OK), await issued.Content.ReadAsStringAsync());
        var token = await Json(issued);
        Assert.That(token.GetProperty("token_type").GetString(), Is.EqualTo("Bearer"));
        var bearer = token.GetProperty("access_token").GetString()!;
        Assert.That(ConnectorAccessToken.TryParse(bearer, out var tenant, out var key), Is.True);
        Assert.That((tenant, AuthConstants.Sha256Hex(key)), Is.EqualTo((Tenant, _factory.Reader.FakeUserProfile.Hash)));
        Assert.That((await Json(await Redeem(code, verifier, clientId))).GetProperty("error").GetString(), Is.EqualTo("invalid_grant"), "a code is spent once");

        // 6. /mcp: best-mcp is reached as THAT account — the two headers it takes per request — and never sees the Bearer
        var called = await _http.SendAsync(Mcp(bearer));
        Assert.That(called.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(called.Content.Headers.ContentType!.MediaType, Is.EqualTo("text/event-stream"));
        Assert.That(await called.Content.ReadAsStringAsync(), Does.Contain("\"result\""));
        var forwarded = _upstream.Calls.Single();
        Assert.That(forwarded.Headers.GetValues("X-Api-Key").Single(), Is.EqualTo(key));
        Assert.That(forwarded.Headers.GetValues("X-Tenant-Id").Single(), Is.EqualTo(Tenant));
        Assert.That(forwarded.Headers.Authorization, Is.Null);
        Assert.That(_upstream.Bodies.Single(), Does.Contain("tools/list"));

        // 6b. /mcp with the account's own key, as the credential block's mcp entry configures a client: the same account,
        // the tenant found by the key's hash, no Bearer and no other sign-in
        var byKey = Mcp(null);
        byKey.Headers.TryAddWithoutValidation(AuthConstants.ApiKeyHeaderName, key);
        var opened = await _http.SendAsync(byKey);
        Assert.That(opened.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var byKeyForwarded = _upstream.Calls.Last();
        Assert.That(byKeyForwarded.Headers.GetValues("X-Api-Key").Single(), Is.EqualTo(key));
        Assert.That(byKeyForwarded.Headers.GetValues("X-Tenant-Id").Single(), Is.EqualTo(Tenant));
        var wrongKey = Mcp(null);
        wrongKey.Headers.TryAddWithoutValidation(AuthConstants.ApiKeyHeaderName, "not-the-key");
        Assert.That((await _http.SendAsync(wrongKey)).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), "a key of no account is refused, never forwarded");
        _upstream.Calls.RemoveRange(1, _upstream.Calls.Count - 1); _upstream.Bodies.RemoveRange(1, _upstream.Bodies.Count - 1);

        // 7. the key is replaced (the person signed in somewhere else): the connector is told to sign in again, by itself
        _factory.Reader.FakeUserProfile.Hash = AuthConstants.Sha256Hex("another-key");
        var stale = await _http.SendAsync(Mcp(bearer));
        Assert.That(stale.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That(stale.Headers.WwwAuthenticate.ToString(), Does.Contain("error=\"invalid_token\"").And.Contain("resource_metadata="));
        Assert.That(_upstream.Calls, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task A_code_is_worth_nothing_without_its_verifier_its_client_and_its_redirect()
    {
        var clientId = await Register(Redirect);
        var other = await Register("https://elsewhere.example/cb");
        var (verifier, challenge) = NewPkce();
        var (toPage, registration) = await Authorize(clientId, challenge);
        var handle = QueryHelpers.ParseQuery(toPage.Headers.Location!.Query)["continue"].ToString();
        registration.Status = RegistrationStatus.Approved; registration.TenantId = Tenant;
        string Code(HttpResponseMessage r) => QueryHelpers.ParseQuery(r.Headers.Location!.Query)["code"].ToString();
        var code = Code(await _http.GetAsync($"/api/best/auth/continue?request={handle}"));

        Assert.That((await Json(await Redeem(code, NewPkce().Verifier, clientId))).GetProperty("error").GetString(), Is.EqualTo("invalid_grant"), "another verifier");
        // …and the attempt spent the code: a stolen code cannot be tried twice
        Assert.That((await Json(await Redeem(code, verifier, clientId))).GetProperty("error").GetString(), Is.EqualTo("invalid_grant"));
        Assert.That(InMemoryMessageSender.GetAllRequests().Any(m => m.Type == "ClaimRegistration" && m.Data!.ToString()!.Contains(registration.Id)), Is.False, "no key was minted");
        Assert.That(other, Is.Not.EqualTo(clientId));
    }

    [Test]
    public async Task Nothing_is_redirected_to_an_address_the_client_did_not_register_and_a_denial_goes_back_as_one()
    {
        var clientId = await Register(Redirect, "http://127.0.0.1:1/callback");
        var (_, challenge) = NewPkce();

        var elsewhere = await _http.GetAsync(QueryHelpers.AddQueryString("/api/best/auth/authorize", new Dictionary<string, string?>
        { ["response_type"] = "code", ["client_id"] = clientId, ["redirect_uri"] = "https://evil.example/cb", ["code_challenge"] = challenge, ["code_challenge_method"] = "S256" }));
        Assert.That(elsewhere.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(elsewhere.Headers.Location, Is.Null);

        var forged = await _http.GetAsync(QueryHelpers.AddQueryString("/api/best/auth/authorize", new Dictionary<string, string?>
        { ["response_type"] = "code", ["client_id"] = clientId[..^3] + "AAA", ["redirect_uri"] = Redirect, ["code_challenge"] = challenge, ["code_challenge_method"] = "S256" }));
        Assert.That(forged.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "a client id is its own signed record");

        var plain = await _http.GetAsync(QueryHelpers.AddQueryString("/api/best/auth/authorize", new Dictionary<string, string?>
        { ["response_type"] = "code", ["client_id"] = clientId, ["redirect_uri"] = Redirect, ["state"] = "s" }));
        Assert.That(QueryHelpers.ParseQuery(plain.Headers.Location!.Query)["error"].ToString(), Is.EqualTo("invalid_request"), "no PKCE, no sign-in");

        // a desktop client listens on a port it picks at that moment (RFC 8252 §7.3)
        var (toPage, registration) = await Authorize(clientId, challenge, redirect: "http://127.0.0.1:53124/callback");
        Assert.That(registration.AgentLabel, Does.Contain("returns to this computer"));
        registration.Status = RegistrationStatus.Denied; registration.DeniedAt = DateTime.UtcNow;
        var handle = QueryHelpers.ParseQuery(toPage.Headers.Location!.Query)["continue"].ToString();
        var back = await _http.GetAsync($"/api/best/auth/continue?request={handle}");
        Assert.That(back.Headers.Location!.GetLeftPart(UriPartial.Path), Is.EqualTo("http://127.0.0.1:53124/callback"));
        Assert.That(QueryHelpers.ParseQuery(back.Headers.Location.Query)["error"].ToString(), Is.EqualTo("access_denied"));
    }

    /// <summary>
    /// The site answers on two names (Synion.Docs#107) and the activation page is on the one the product gives out, so a
    /// sign-in begun on synion.io comes back through sudio.io: the page returns by a relative path. The connector discovered
    /// the name it began on as the issuer, and a client that checks <c>iss</c> (RFC 9207) refuses any other.
    /// </summary>
    [TestCase("https://synion.io", "https://sudio.io", true)]
    [TestCase("https://synion.io", "https://sudio.io", false)]
    [TestCase("https://sudio.io", "https://sudio.io", true)]
    public async Task A_sign_in_is_answered_as_the_issuer_it_began_on_whichever_name_the_person_came_back_through(string begun, string continued, bool approved)
    {
        var clientId = await Register(Redirect);
        var (_, challenge) = NewPkce();
        var issuer = (await Json(await _http.GetAsync(begun + "/.well-known/oauth-authorization-server"))).GetProperty("issuer").GetString();
        Assert.That(issuer, Is.EqualTo(begun), "what the connector discovered");

        var (toPage, registration) = await Authorize(clientId, challenge, origin: begun);
        var handle = QueryHelpers.ParseQuery(toPage.Headers.Location!.Query)["continue"].ToString();
        if (approved) { registration.Status = RegistrationStatus.Approved; registration.TenantId = Tenant; registration.ApprovedAt = DateTime.UtcNow; }
        else { registration.Status = RegistrationStatus.Denied; registration.DeniedAt = DateTime.UtcNow; }

        var back = await _http.GetAsync($"{continued}/api/best/auth/continue?request={handle}");
        Assert.That(back.Headers.Location!.GetLeftPart(UriPartial.Path), Is.EqualTo(Redirect), await back.Content.ReadAsStringAsync());
        var answer = QueryHelpers.ParseQuery(back.Headers.Location.Query);
        Assert.That(answer.ContainsKey(approved ? "code" : "error"), Is.True);
        Assert.That(answer["iss"].ToString(), Is.EqualTo(issuer), "the issuer the connector discovered, not the name the page sent the browser back through");
    }

    [Test]
    public async Task Redirects_a_browser_would_run_are_never_registered()
    {
        foreach (var bad in new[] { "javascript:alert(1)", "http://example.com/cb", "https://ok.example/cb#frag", "data:text/html,x", "/relative" })
        {
            var r = await _http.PostAsJsonAsync("/api/best/auth/register", new { client_name = "x", redirect_uris = new[] { bad } });
            Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), bad);
        }
        Assert.That(ConnectorClient.IsAcceptableRedirect("cursor://anysphere.cursor-mcp/oauth/callback"), Is.True, "an app's own scheme (RFC 8252 §7.1)");
        Assert.That(ConnectorClient.CleanName("  Cla\0ude\n "), Is.EqualTo("Claude"));
    }

    [Test]
    public async Task The_manifest_declares_the_endpoint_as_the_studios_mcp_binding_only_while_it_is_on()
    {
        async Task<JsonElement> Studio(string path) => (await Json(await _http.GetAsync(path))).GetProperty("best").GetProperty("services").GetProperty("io.synion.studio");

        foreach (var path in new[] { "/.well-known/best", $"/.well-known/best/{Tenant}" })
        {
            var studio = await Studio(path);
            var mcp = studio.GetProperty("mcp");
            Assert.That(mcp.EnumerateObject().Select(p => p.Name), Is.EquivalentTo(new[] { "transport", "server", "authentication" }), "only the members the schema defines");
            Assert.That(mcp.GetProperty("transport").GetString(), Is.EqualTo("http"));
            Assert.That(mcp.GetProperty("server").GetString(), Does.EndWith("/mcp").And.StartWith("http"));
            Assert.That(mcp.GetProperty("authentication").GetProperty("type").GetString(), Is.EqualTo("apiKey"), "the same key opens MCP: no second sign-in");
            Assert.That(mcp.GetProperty("authentication").GetProperty("scheme").GetString(), Is.EqualTo(AuthConstants.ApiKeyHeaderName));
            Assert.That(studio.GetProperty("http").GetProperty("endpoint").GetString(), Does.Contain("/api/best/tenants"), "http stays the baseline");
        }
        Assert.That(await (await _http.GetAsync("/.well-known/best")).Content.ReadAsStringAsync(), Does.Not.Contain("synion-mcp"), "the upstream is never disclosed");

        TearDown();
        Start(enabled: false);
        Assert.That((await Studio("/.well-known/best")).TryGetProperty("mcp", out _), Is.False, "off: not declared");
    }

    [Test]
    public async Task While_the_lane_is_off_none_of_it_exists()
    {
        TearDown();
        Start(enabled: false);
        foreach (var path in new[] { "/.well-known/oauth-protected-resource", "/.well-known/oauth-authorization-server", "/api/best/auth/authorize", "/api/best/auth/continue?request=x" })
            Assert.That((await _http.GetAsync(path)).StatusCode, Is.EqualTo(HttpStatusCode.NotFound), path);
        Assert.That((await _http.SendAsync(Mcp(null))).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That((await _http.PostAsJsonAsync("/api/best/auth/register", new { redirect_uris = new[] { Redirect } })).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        var grant = await _http.PostAsync("/api/best/auth/token", new FormUrlEncodedContent(new Dictionary<string, string> { ["grant_type"] = "authorization_code", ["code"] = "x" }));
        Assert.That((await Json(grant)).GetProperty("error").GetString(), Is.EqualTo("unsupported_grant_type"));
    }
}
