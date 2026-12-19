using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Windlet.Api.Auth;
using Windlet.Services;

namespace Windlet.Tests;

/// <summary>
/// Signing in by a company's directory (Windlet.Ui#41) through the real pipeline: the provider is a fake behind the host's HTTP client that
/// signs real ID tokens, and Windlet.Accounting's facts are faked behind the API's seams.
/// </summary>
[TestFixture]
public class DirectorySignInTests
{
    private const string Entra = "11111111-2222-4333-8444-555555555555";
    private const string OtherEntra = "99999999-2222-4333-8444-555555555555";
    private const string PersonalMicrosoft = "9188040d-6c67-4c5b-b112-36a304b66dad";

    private Factory _factory = null!;
    private string _owner = null!, _workspace = null!;

    [SetUp]
    public async Task SetUp()
    {
        _factory = new Factory();
        _owner = Guid.NewGuid().ToString();
        using var owner = _factory.WithSession(_owner);
        await Testbed.KeyFor(_factory, _owner);
        _workspace = await Create(owner, _owner);
    }

    [TearDown]
    public void TearDown() => _factory.Dispose();

    // ── the fake provider ──

    private sealed class Provider : HttpMessageHandler
    {
        private static readonly RsaSecurityKey Key = new(RSA.Create(2048)) { KeyId = "directory-1" };
        public Dictionary<string, object> Claims { get; } = [];
        public string? Issuer { get; set; }
        public string Audience { get; set; } = "microsoft-client";
        public DateTime Expires { get; set; } = DateTime.UtcNow.AddHours(1);
        public RsaSecurityKey SignedWith { get; set; } = Key;
        public HttpStatusCode Answers { get; set; } = HttpStatusCode.OK;
        public Dictionary<string, string> Redeemed { get; private set; } = [];
        public List<string> Asked { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Asked.Add(request.RequestUri!.ToString());
            if (request.Method == HttpMethod.Get)
            {
                var jwk = JsonWebKeyConverter.ConvertFromRSASecurityKey(new RsaSecurityKey(Key.Rsa.ExportParameters(false)) { KeyId = Key.KeyId });
                return Json(HttpStatusCode.OK, new { keys = new[] { new { kty = jwk.Kty, use = "sig", kid = jwk.Kid, n = jwk.N, e = jwk.E } } });
            }
            Redeemed = QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(ct)).ToDictionary(p => p.Key, p => p.Value.ToString());
            if (Answers != HttpStatusCode.OK) return Json(Answers, new { error = "invalid_grant" });
            return Json(HttpStatusCode.OK, new
            {
                access_token = "unused",
                id_token = new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false }.CreateToken(new SecurityTokenDescriptor
                {
                    Issuer = Issuer, Audience = Audience, Claims = Claims, IssuedAt = Expires.AddHours(-2), NotBefore = Expires.AddHours(-2), Expires = Expires,
                    SigningCredentials = new SigningCredentials(SignedWith, SecurityAlgorithms.RsaSha256)
                })
            });
        }

        private static HttpResponseMessage Json(HttpStatusCode status, object body) =>
            new(status) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };

        public void Microsoft(string subject, string tenant = Entra, string? email = null, bool proven = false)
        {
            Claims.Clear();
            (Claims["tid"], Claims["oid"], Claims["sub"]) = (tenant, subject, "pairwise-" + subject);
            if (email is not null) Claims["email"] = email;
            if (proven) Claims["xms_edov"] = true;
            (Issuer, Audience) = ($"https://login.microsoftonline.com/{tenant}/v2.0", "microsoft-client");
        }

        public void Google(string subject, string? domain, string email, bool verified = true)
        {
            Claims.Clear();
            (Claims["sub"], Claims["email"], Claims["email_verified"]) = (subject, email, verified);
            if (domain is not null) Claims["hd"] = domain;
            (Issuer, Audience) = ("https://accounts.google.com", "google-client");
        }
    }

    private sealed class Factory : WindletServerFactory
    {
        public Provider Provider { get; } = new();

        public Factory()
        {
            Settings["DirectorySignIn:Microsoft:ClientId"] = "microsoft-client";
            Settings["DirectorySignIn:Microsoft:ClientSecret"] = "microsoft-secret";
            Settings["DirectorySignIn:Google:ClientId"] = "google-client";
            Settings["DirectorySignIn:Google:ClientSecret"] = "google-secret";
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureServices(services => services.AddHttpClient(DirectoryProviders.ClientName).ConfigurePrimaryHttpMessageHandler(() => Provider).SetHandlerLifetime(Timeout.InfiniteTimeSpan));
        }

        public HttpClient With(string token)
        {
            var client = CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return client;
        }
    }

    // ── the browser ──

    private static string Route(string tenant) => $"/api/best/tenants/{tenant}";
    private static StringContent Body(object body) => new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    private static async Task<string> Create(HttpClient owner, string person, string name = "Acme Robotics")
    {
        var made = await owner.PostAsync($"{Route(person)}/commands", Testbed.Envelope("create-workspace", "CreateWorkspace", new { TenantId = person, Name = name }));
        Assert.That(made.StatusCode, Is.EqualTo(HttpStatusCode.Created), await made.Content.ReadAsStringAsync());
        return (await Testbed.Json(made)).GetProperty("id").GetString()!;
    }

    private async Task<(string Attempt, Dictionary<string, string> Asked, string Url)> Start(HttpClient client, string provider = "microsoft", string intent = "sign-in", string? workspace = null)
    {
        var started = await client.PostAsync("/api/best/auth/directory/start", Body(new { provider, intent, workspace }));
        Assert.That(started.StatusCode, Is.EqualTo(HttpStatusCode.OK), await started.Content.ReadAsStringAsync());
        var view = await Testbed.Json(started);
        var url = view.GetProperty("url").GetString()!;
        var asked = QueryHelpers.ParseQuery(new Uri(url).Query).ToDictionary(p => p.Key, p => p.Value.ToString());
        _factory.Provider.Claims["nonce"] = asked["nonce"];
        return (view.GetProperty("attempt").GetString()!, asked, url);
    }

    private static Task<HttpResponseMessage> Complete(HttpClient client, string attempt, string state, string code = "the-code") =>
        client.PostAsync("/api/best/auth/directory/complete", Body(new { attempt, state, code }));

    private async Task<HttpResponseMessage> SignIn(HttpClient? client = null, string provider = "microsoft", string intent = "sign-in", string? workspace = null)
    {
        using var nobody = _factory.CreateClient();
        var (attempt, asked, _) = await Start(client ?? nobody, provider, intent, workspace);
        return await Complete(client ?? nobody, attempt, asked["state"]);
    }

    private static async Task<(string Token, string Account, string Workspace)> Session(HttpResponseMessage response)
    {
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), await response.Content.ReadAsStringAsync());
        var view = await Testbed.Json(response);
        return (view.GetProperty("access_token").GetString()!, view.GetProperty("account_id").GetString()!, view.GetProperty("workspace_id").GetString()!);
    }

    private static async Task<string> Refused(HttpResponseMessage response, HttpStatusCode status = HttpStatusCode.BadRequest)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.That(response.StatusCode, Is.EqualTo(status), body);
        return JsonDocument.Parse(body).RootElement.GetProperty("error").GetProperty("message").GetString()!;
    }

    private async Task<string> ConnectMicrosoft()
    {
        using var owner = _factory.WithSession(_owner);
        _factory.Provider.Microsoft("owner-oid", email: "owner@acme.example");
        var (token, account, workspace) = await Session(await SignIn(owner, intent: "connect", workspace: _workspace));
        Assert.That((account, workspace), Is.EqualTo((_owner, _workspace)));
        return token;
    }

    private async Task<(string Token, string Account)> Maria()
    {
        _factory.Provider.Microsoft("maria-oid", email: "maria@acme.example");
        var (token, account, _) = await Session(await SignIn());
        return (token, account);
    }

    // ── the sign-in ──

    [Test]
    public async Task The_provider_is_asked_with_a_challenge_and_answers_one_browser_once()
    {
        using var nobody = _factory.CreateClient();
        var (_, asked, url) = await Start(nobody);
        Assert.That(url, Does.StartWith("https://login.microsoftonline.com/organizations/oauth2/v2.0/authorize?"));
        Assert.That((asked["client_id"], asked["redirect_uri"], asked["response_type"], asked["code_challenge_method"]), Is.EqualTo(("microsoft-client", "https://windlet.test/signin/callback", "code", "S256")));
        Assert.That(url, Does.Not.Contain("secret"));

        await ConnectMicrosoft();
        var (attempt, again, _) = await Start(nobody);
        _factory.Provider.Microsoft("maria-oid");
        _factory.Provider.Claims["nonce"] = again["nonce"];
        await Session(await Complete(nobody, attempt, again["state"]));
        Assert.That(Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(_factory.Provider.Redeemed["code_verifier"]))), Is.EqualTo(again["code_challenge"]));
        Assert.That(_factory.Provider.Redeemed["client_secret"], Is.EqualTo("microsoft-secret"));
    }

    [Test]
    public async Task The_owner_connects_their_directory_and_the_workspace_says_which_it_is()
    {
        var token = await ConnectMicrosoft();
        using var owner = _factory.With(token);
        var people = await Testbed.Json(await owner.GetAsync($"{Route(_workspace)}/queries/list-workspace-members"));
        Assert.That((people.GetProperty("directory").GetProperty("provider").GetString(), people.GetProperty("directory").GetProperty("id").GetString()), Is.EqualTo(("microsoft", Entra)));

        using var hanko = _factory.WithSession(_owner);
        var again = await hanko.PostAsync("/api/best/auth/directory/start", Body(new { provider = "google", intent = "connect", workspace = _workspace }));
        Assert.That(await Refused(again), Does.Contain("Disconnect it first"));
    }

    [Test]
    public async Task Only_the_workspaces_owner_connects_one_and_a_directory_opens_one_workspace()
    {
        using var nobody = _factory.CreateClient();
        var anonymous = await nobody.PostAsync("/api/best/auth/directory/start", Body(new { provider = "microsoft", intent = "connect", workspace = _workspace }));
        Assert.That(anonymous.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));

        var other = Guid.NewGuid().ToString();
        await Testbed.KeyFor(_factory, other);
        using var stranger = _factory.WithSession(other);
        var notTheirs = await stranger.PostAsync("/api/best/auth/directory/start", Body(new { provider = "microsoft", intent = "connect", workspace = _workspace }));
        Assert.That(await Refused(notTheirs, HttpStatusCode.Forbidden), Does.Contain("owner"));

        await ConnectMicrosoft();
        var second = await Create(stranger, other, "Second");
        _factory.Provider.Microsoft("stranger-oid");
        Assert.That(await Refused(await SignIn(stranger, intent: "connect", workspace: second)), Does.Contain("another workspace"));
    }

    [Test]
    public async Task Someone_of_the_directory_is_a_member_on_their_first_sign_in_and_the_same_person_on_the_next()
    {
        await ConnectMicrosoft();
        var (token, account) = await Maria();
        using var maria = _factory.With(token);
        Assert.That((await maria.GetAsync($"{Route(_workspace)}/queries/get-orders")).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That((await maria.GetAsync($"{Route(account)}/queries/list-workspaces")).StatusCode, Is.EqualTo(HttpStatusCode.OK), "their own account opens");
        Assert.That((await Maria()).Account, Is.EqualTo(account));
        Assert.That(account, Is.Not.EqualTo(_owner));
    }

    [Test]
    public async Task An_email_the_directory_does_not_prove_is_shown_to_its_workspace_and_never_put_on_the_account()
    {
        await ConnectMicrosoft();
        var (_, account) = await Maria();
        Assert.That(_factory.Accounting.Account(account)!.Email, Is.Null, "an administrator of a directory can write any address on a person, and an account's email answers invitations");

        _factory.Provider.Microsoft("ben-oid", email: "ben@acme.example", proven: true);
        var (_, ben, _) = await Session(await SignIn());
        Assert.That(_factory.Accounting.Account(ben)!.Email, Is.EqualTo("ben@acme.example"));
    }

    [Test]
    public async Task An_account_with_no_company_directory_is_refused_in_words()
    {
        _factory.Provider.Microsoft("someone", PersonalMicrosoft);
        Assert.That(await Refused(await SignIn()), Does.Contain("not in a company's directory"));
        _factory.Provider.Google("someone", null, "someone@gmail.com");
        Assert.That(await Refused(await SignIn(provider: "google")), Does.Contain("not in a company's Google Workspace"));
        _factory.Provider.Microsoft("someone", OtherEntra);
        Assert.That(await Refused(await SignIn()), Does.Contain("has not connected"));
    }

    [Test]
    public async Task A_token_that_does_not_hold_signs_nobody_in()
    {
        await ConnectMicrosoft();
        var provider = _factory.Provider;
        async Task<string> With(Action change, Action back)
        {
            using var nobody = _factory.CreateClient();
            provider.Microsoft("maria-oid");
            var (attempt, asked, _) = await Start(nobody);
            change();
            var said = await Refused(await Complete(nobody, attempt, asked["state"]));
            back();
            return said;
        }

        var genuine = provider.SignedWith;
        var expires = provider.Expires;
        Assert.That(await With(() => provider.Issuer = $"https://login.microsoftonline.com/{OtherEntra}/v2.0", () => { }), Does.Contain("did not confirm"), "issuer");
        Assert.That(await With(() => provider.Audience = "another-app", () => { }), Does.Contain("did not confirm"), "audience");
        Assert.That(await With(() => provider.SignedWith = new RsaSecurityKey(RSA.Create(2048)) { KeyId = "directory-1" }, () => provider.SignedWith = genuine), Does.Contain("did not confirm"), "signature");
        Assert.That(await With(() => provider.Expires = DateTime.UtcNow.AddMinutes(-10), () => provider.Expires = expires), Does.Contain("did not confirm"), "time");
        Assert.That(await With(() => provider.Claims["nonce"] = "another", () => { }), Does.Contain("did not confirm"), "nonce");
        Assert.That(await With(() => provider.Claims.Remove("nonce"), () => { }), Does.Contain("did not confirm"), "no nonce");
        Assert.That(await With(() => provider.Answers = HttpStatusCode.BadRequest, () => provider.Answers = HttpStatusCode.OK), Does.Contain("did not confirm"), "code");
    }

    [Test]
    public async Task A_sign_in_comes_back_to_the_browser_that_started_it()
    {
        await ConnectMicrosoft();
        using var nobody = _factory.CreateClient();
        _factory.Provider.Microsoft("maria-oid");
        var (attempt, asked, _) = await Start(nobody);
        Assert.That(await Refused(await Complete(nobody, attempt, "another-state")), Does.Contain("Try again"));
        Assert.That(await Refused(await Complete(nobody, attempt[..^4] + "AAAA", asked["state"])), Does.Contain("Try again"));

        var keys = new DirectoryKeys(WindletServerFactory.TokenSecret);
        var old = keys.Seal(new DirectoryAttempt("microsoft", "sign-in", "s", "v", "n", DateTimeOffset.UtcNow.AddSeconds(-1).ToUnixTimeSeconds()));
        Assert.That(keys.Open(old, "s", DateTimeOffset.UtcNow), Is.Null);
        Assert.That(new DirectoryKeys("another").Open(attempt, asked["state"], DateTimeOffset.UtcNow), Is.Null);

        using var owner = _factory.WithSession(_owner);
        var (link, linked, _) = await Start(owner, intent: "link");
        Assert.That(await Refused(await Complete(nobody, link, linked["state"])), Does.Contain("no longer signed in"), "a link finishes only as the person who started it");
    }

    // ── the workspace's door ──

    [Test]
    public async Task A_connected_workspace_opens_to_its_directorys_session_alone_and_agents_keys_go_on()
    {
        var key = await Testbed.KeyFor(_factory, _owner);
        await ConnectMicrosoft();
        using var hanko = _factory.WithSession(_owner);
        var refused = await hanko.GetAsync($"{Route(_workspace)}/queries/get-orders");
        Assert.That(await Refused(refused, HttpStatusCode.Forbidden), Does.Contain("sign in with Microsoft"));
        Assert.That((await Testbed.Json(refused)).GetProperty("error").GetProperty("details").GetProperty("sign_in_with").GetString(), Is.EqualTo("microsoft"));
        Assert.That((await hanko.GetAsync($"{Route(_owner)}/queries/get-account")).StatusCode, Is.EqualTo(HttpStatusCode.OK), "their own account still opens");

        var keys = new DirectoryKeys(WindletServerFactory.TokenSecret);
        string Of(string provider, string directory) => keys.Issue(_owner, new DirectoryIdentity(provider, directory, "x", null, null), TimeSpan.FromHours(1), DateTime.UtcNow);
        using var another = _factory.With(Of("microsoft", OtherEntra));
        Assert.That(await Refused(await another.GetAsync($"{Route(_workspace)}/queries/get-orders"), HttpStatusCode.Forbidden), Does.Contain("sign in with Microsoft"));
        using var forged = _factory.With(new DirectoryKeys("another secret").Issue(_owner, new DirectoryIdentity("microsoft", Entra, "x", null, null), TimeSpan.FromHours(1), DateTime.UtcNow));
        Assert.That((await forged.GetAsync($"{Route(_workspace)}/queries/get-orders")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        using var claimed = _factory.With(Testbed.Session(_owner, issuer: DirectorySession.Issuer, audience: DirectorySession.Audience));
        Assert.That((await claimed.GetAsync($"{Route(_workspace)}/queries/get-orders")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), "Hanko's key signs no session of Windlet's own");
        using var over = _factory.With(keys.Issue(_owner, new DirectoryIdentity("microsoft", Entra, "x", null, null), TimeSpan.FromHours(1), DateTime.UtcNow.AddHours(-3)));
        Assert.That((await over.GetAsync($"{Route(_workspace)}/queries/get-orders")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));

        using var agent = _factory.WithKey(key);
        Assert.That((await agent.GetAsync($"{Route(_workspace)}/queries/get-orders")).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        using var admin = _factory.With(Of("microsoft", Entra));
        Assert.That((await admin.GetAsync("/api/best/tenants/platform-001/queries/get-fleet")).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), "never an administrator's");
    }

    [Test]
    public async Task A_member_from_before_links_their_own_account_and_an_identity_keeps_the_account_it_has()
    {
        var ben = Guid.NewGuid().ToString();
        using var bensAgent = _factory.WithKey(await Testbed.KeyFor(_factory, ben));
        _factory.Accounting.SetEmail(ben, "ben@example.test");
        using var session = _factory.WithSession(ben);
        using var theOwner = _factory.WithSession(_owner);
        await theOwner.PostAsync($"{Route(_workspace)}/commands", Testbed.Envelope("invite-member", "InviteMember", new { TenantId = _workspace, Email = "ben@example.test" }));
        var invitation = (await Testbed.Json(await theOwner.GetAsync($"{Route(_workspace)}/queries/list-workspace-members"))).GetProperty("invitations")[0].GetProperty("invitation_id").GetString();
        var joined = await bensAgent.PostAsync($"{Route(ben)}/commands", Testbed.Envelope("accept-invitation", "AcceptInvitation", new { TenantId = ben, InvitationId = invitation }));
        Assert.That(joined.StatusCode, Is.EqualTo(HttpStatusCode.Created), await joined.Content.ReadAsStringAsync());
        await ConnectMicrosoft();
        _factory.Provider.Microsoft("ben-oid");
        var (_, linked, _) = await Session(await SignIn(session, intent: "link", workspace: _workspace));
        Assert.That(linked, Is.EqualTo(ben));
        Assert.That(_factory.Provider.Asked, Has.Some.Contain($"/{Entra}/oauth2/v2.0/token"), "the workspace's own directory, so its guests sign in as its guests");
        Assert.That((await Session(await SignIn())).Account, Is.EqualTo(ben), "and signs in to it from then on");

        using var owner = _factory.WithSession(_owner);
        Assert.That(await Refused(await SignIn(owner, intent: "link")), Does.Contain("another Windlet account"));
    }

    [Test]
    public async Task The_site_is_told_whose_session_it_holds_only_when_Windlet_signed_it()
    {
        var token = await ConnectMicrosoft();
        async Task<HttpResponseMessage> Ask(string held)
        {
            using var client = _factory.With(held);
            return await client.GetAsync("/api/best/auth/directory/session");
        }
        var mine = await Testbed.Json(await Ask(token));
        Assert.That((mine.GetProperty("account_id").GetString(), mine.GetProperty("email").GetString(), mine.GetProperty("provider").GetString()), Is.EqualTo((_owner, "owner@acme.example", "microsoft")));
        var parts = token.Split('.');
        var claims = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(Base64UrlEncoder.Decode(parts[1]))!;
        claims["sub"] = JsonSerializer.SerializeToElement(Guid.NewGuid().ToString());
        var edited = $"{parts[0]}.{Base64UrlEncoder.Encode(JsonSerializer.Serialize(claims))}.{parts[2]}";
        Assert.That((await Ask(edited)).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), "edited by hand");
        Assert.That((await Ask(Testbed.Session(_owner))).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), "Hanko's is not this one");
    }

    [Test]
    public async Task Which_company_a_workspace_is_of_is_told_to_its_people_alone()
    {
        using var owner = _factory.With(await ConnectMicrosoft());
        using var nobody = _factory.CreateClient();
        var other = Guid.NewGuid().ToString();
        await Testbed.KeyFor(_factory, other);
        using var stranger = _factory.WithSession(other);
        Assert.That((await Start(owner, intent: "link", workspace: _workspace)).Url, Does.Contain(Entra));
        Assert.That((await Start(nobody, workspace: _workspace)).Url, Does.Not.Contain(Entra));
        Assert.That((await Start(stranger, intent: "link", workspace: _workspace)).Url, Does.Not.Contain(Entra));
    }

    [Test]
    public async Task Someone_removed_is_let_back_in_once_they_are_invited_again()
    {
        using var owner = _factory.With(await ConnectMicrosoft());
        var (token, account) = await Maria();
        var removed = await owner.PostAsync($"{Route(_workspace)}/commands", Testbed.Envelope("remove-member", "RemoveMember", new { TenantId = _workspace, MemberId = account }));
        Assert.That(removed.StatusCode, Is.EqualTo(HttpStatusCode.Created), await removed.Content.ReadAsStringAsync());
        using var maria = _factory.With(token);
        Assert.That((await maria.GetAsync($"{Route(_workspace)}/queries/get-orders")).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), "at once, whatever is left of their session");
        Assert.That(await Refused(await SignIn()), Does.Contain("removed"));

        await owner.PostAsync($"{Route(_workspace)}/commands", Testbed.Envelope("invite-member", "InviteMember", new { TenantId = _workspace, Email = "maria@acme.example" }));
        Assert.That((await Maria()).Account, Is.EqualTo(account));

        await owner.PostAsync($"{Route(_workspace)}/commands", Testbed.Envelope("remove-member", "RemoveMember", new { TenantId = _workspace, MemberId = account }));
        _factory.Provider.Microsoft("maria-oid", email: "maria@acme.example");
        Assert.That(await Refused(await SignIn()), Does.Contain("removed"), "the invitation that brought them back once is spent");
    }

    [Test]
    public async Task A_workspace_that_takes_in_only_the_invited_refuses_everyone_else_of_the_company()
    {
        using var hanko = _factory.WithSession(_owner);
        Task<HttpResponseMessage> Choose(HttpClient client, string value) =>
            client.PostAsync($"{Route(_workspace)}/commands", Testbed.Envelope("set-setting", "SetSetting", new { TenantId = _workspace, Name = "directory.admits", Value = value }));
        Assert.That((await Choose(hanko, "invited")).StatusCode, Is.EqualTo(HttpStatusCode.Created), "before it is connected, so nobody slips in between");
        using var owner = _factory.With(await ConnectMicrosoft());

        _factory.Provider.Microsoft("maria-oid", email: "maria@acme.example");
        Assert.That(await Refused(await SignIn()), Does.Contain("only people it has invited").And.Contain("maria@acme.example"));
        _factory.Provider.Microsoft("no-mail-oid");
        Assert.That(await Refused(await SignIn()), Does.Contain("gives no email address"));

        await owner.PostAsync($"{Route(_workspace)}/commands", Testbed.Envelope("invite-member", "InviteMember", new { TenantId = _workspace, Email = "maria@acme.example" }));
        _factory.Provider.Microsoft("ben-oid", email: "ben@acme.example");
        Assert.That(await Refused(await SignIn()), Does.Contain("ben@acme.example"), "another's invitation is not his");
        _factory.Accounting.SettingsReadable = false;
        Assert.That((await SignIn()).StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable), "unread is not everyone");
        _factory.Accounting.SettingsReadable = true;
        var (_, account) = await Maria();
        var people = await Testbed.Json(await owner.GetAsync($"{Route(_workspace)}/queries/list-workspace-members"));
        Assert.That(people.GetProperty("members").EnumerateArray().Select(m => m.GetProperty("member_id").GetString()), Does.Contain(account));
        Assert.That(people.GetProperty("invitations").GetArrayLength(), Is.Zero, "taken up");
        Assert.That((await Maria()).Account, Is.EqualTo(account), "in, and asked no second invitation");
        await owner.PostAsync($"{Route(_workspace)}/commands", Testbed.Envelope("remove-member", "RemoveMember", new { TenantId = _workspace, MemberId = account }));
        _factory.Provider.Microsoft("maria-oid", email: "maria@acme.example");
        Assert.That(await Refused(await SignIn()), Does.Contain("removed"));

        Assert.That((await Choose(owner, "everyone")).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        _factory.Provider.Microsoft("ben-oid", email: "ben@acme.example");
        await Session(await SignIn());
    }

    [Test]
    public async Task Someone_invited_at_the_address_of_the_account_they_are_signed_in_to_is_let_in()
    {
        using var hanko = _factory.WithSession(_owner);
        await hanko.PostAsync($"{Route(_workspace)}/commands", Testbed.Envelope("set-setting", "SetSetting", new { TenantId = _workspace, Name = "directory.admits", Value = "invited" }));
        using var owner = _factory.With(await ConnectMicrosoft());
        var ben = Guid.NewGuid().ToString();
        await Testbed.KeyFor(_factory, ben);
        _factory.Accounting.SetEmail(ben, "ben@home.example");
        await owner.PostAsync($"{Route(_workspace)}/commands", Testbed.Envelope("invite-member", "InviteMember", new { TenantId = _workspace, Email = "ben@home.example" }));
        _factory.Provider.Microsoft("ben-oid", email: "ben@acme.example");
        Assert.That(await Refused(await SignIn()), Does.Contain("ben@acme.example"));
        using var his = _factory.WithSession(ben);
        Assert.That((await Session(await SignIn(his, intent: "link"))).Account, Is.EqualTo(ben));
    }

    [Test]
    public async Task Who_a_directory_lets_in_is_a_workspaces_setting_and_its_owners()
    {
        using var hanko = _factory.WithSession(_owner);
        async Task<string?[]> Names(string tenant) => (await Testbed.Json(await hanko.GetAsync($"{Route(tenant)}/queries/get-settings"))).GetProperty("settings").EnumerateArray().Select(s => s.GetProperty("name").GetString()).ToArray();
        Assert.That(await Names(_workspace), Does.Contain("directory.admits"));
        Assert.That(await Names(_owner), Does.Not.Contain("directory.admits"));
        var own = await hanko.PostAsync($"{Route(_owner)}/commands", Testbed.Envelope("set-setting", "SetSetting", new { TenantId = _owner, Name = "directory.admits", Value = "invited" }));
        Assert.That(own.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await own.Content.ReadAsStringAsync(), Does.Contain("workspace's setting"));

        await ConnectMicrosoft();
        var (token, _) = await Maria();
        using var maria = _factory.With(token);
        var hers = await maria.PostAsync($"{Route(_workspace)}/commands", Testbed.Envelope("set-setting", "SetSetting", new { TenantId = _workspace, Name = "directory.admits", Value = "invited" }));
        Assert.That(hers.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
    }

    [Test]
    public async Task An_invitation_from_before_a_removal_is_not_accepted_after_it()
    {
        using var owner = _factory.With(await ConnectMicrosoft());
        var ben = Guid.NewGuid().ToString();
        await Testbed.KeyFor(_factory, ben);
        _factory.Accounting.SetEmail(ben, "ben@acme.example");
        using var his = _factory.WithSession(ben);
        _factory.Provider.Microsoft("ben-oid", email: "ben.smith@acme.example");
        await Session(await SignIn(his, intent: "link", workspace: _workspace));
        var invited = await owner.PostAsync($"{Route(_workspace)}/commands", Testbed.Envelope("invite-member", "InviteMember", new { TenantId = _workspace, Email = "ben@acme.example" }));
        Assert.That(invited.StatusCode, Is.EqualTo(HttpStatusCode.Created), await invited.Content.ReadAsStringAsync());
        var people = await Testbed.Json(await owner.GetAsync($"{Route(_workspace)}/queries/list-workspace-members"));
        var invitation = people.GetProperty("invitations").EnumerateArray().Single().GetProperty("invitation_id").GetString();
        await owner.PostAsync($"{Route(_workspace)}/commands", Testbed.Envelope("remove-member", "RemoveMember", new { TenantId = _workspace, MemberId = ben }));
        var accepted = await his.PostAsync($"{Route(ben)}/commands", Testbed.Envelope("accept-invitation", "AcceptInvitation", new { TenantId = ben, InvitationId = invitation }));
        Assert.That(await Refused(accepted), Does.Contain("removed from that workspace"));
    }

    [Test]
    public async Task A_new_key_is_given_only_to_someone_who_could_enter_now_and_no_key_takes_the_directory_off()
    {
        var key = await Testbed.KeyFor(_factory, _owner);
        var token = await ConnectMicrosoft();
        Task<HttpResponseMessage> Mint(HttpClient client) => client.PostAsync($"{Route(_owner)}/commands", Testbed.Envelope("generate-api-key", "GenerateApiKey", new { TenantId = _owner }));
        using var hanko = _factory.WithSession(_owner);
        Assert.That(await Refused(await Mint(hanko), HttpStatusCode.Forbidden), Does.Contain("sign in with Microsoft there"));
        var approved = await hanko.PostAsync($"{Route(_owner)}/commands", Testbed.Envelope("approve-registration", "ApproveRegistration", new { TenantId = _owner, CorrelationId = Guid.NewGuid().ToString(), UserCode = "CDFG-HJKM" }));
        Assert.That(await Refused(approved, HttpStatusCode.Forbidden), Does.Contain("sign in with Microsoft there"), "before the code is looked at");
        using var entered = _factory.With(token);
        Assert.That((await Mint(entered)).StatusCode, Is.EqualTo(HttpStatusCode.Created));

        using var agent = _factory.WithKey(key);
        var ended = await agent.PostAsync($"{Route(_workspace)}/commands", Testbed.Envelope("disconnect-directory", "DisconnectDirectory", new { TenantId = _workspace }));
        Assert.That(await Refused(ended, HttpStatusCode.Forbidden), Does.Contain("by the person themselves"));
    }

    [Test]
    public async Task A_guest_claims_no_company_and_enters_only_where_their_workspace_names_it()
    {
        using var owner = _factory.WithSession(_owner);
        void Guest(string home) { _factory.Provider.Microsoft("guest-oid"); _factory.Provider.Claims["idp"] = home; }
        Guest($"https://sts.windows.net/{OtherEntra}/");
        Assert.That(await Refused(await SignIn(owner, intent: "connect", workspace: _workspace)), Does.Contain("guest"));
        await ConnectMicrosoft();
        Guest($"https://sts.windows.net/{OtherEntra}/");
        Assert.That(await Refused(await SignIn()), Does.Contain("guest"));
        Guest($"https://sts.windows.net/{Entra}/");
        await Session(await SignIn());
    }

    [Test]
    public async Task The_owner_disconnects_it_and_so_does_an_administrator()
    {
        using var owner = _factory.With(await ConnectMicrosoft());
        var (token, _) = await Maria();
        using var maria = _factory.With(token);
        var notHers = await maria.PostAsync($"{Route(_workspace)}/commands", Testbed.Envelope("disconnect-directory", "DisconnectDirectory", new { TenantId = _workspace }));
        Assert.That(notHers.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), await notHers.Content.ReadAsStringAsync());
        var ended = await owner.PostAsync($"{Route(_workspace)}/commands", Testbed.Envelope("disconnect-directory", "DisconnectDirectory", new { TenantId = _workspace }));
        Assert.That(ended.StatusCode, Is.EqualTo(HttpStatusCode.Created), await ended.Content.ReadAsStringAsync());
        using var hanko = _factory.WithSession(_owner);
        Assert.That((await hanko.GetAsync($"{Route(_workspace)}/queries/get-orders")).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await Refused(await SignIn()), Does.Contain("has not connected"));

        await ConnectMicrosoft();
        using var administrator = _factory.WithAdminSession("admin-1");
        Task<HttpResponseMessage> End(string workspace) =>
            administrator.PostAsync($"{Route("platform-001")}/commands", Testbed.Envelope("disconnect-workspace-directory", "DisconnectWorkspaceDirectory", new { WorkspaceId = workspace }));
        var byAdmin = await End(_workspace);
        Assert.That(byAdmin.StatusCode, Is.EqualTo(HttpStatusCode.Created), await byAdmin.Content.ReadAsStringAsync());
        Assert.That((await hanko.GetAsync($"{Route(_workspace)}/queries/get-orders")).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await Refused(await End(_workspace)), Does.Contain("no directory"));
        Assert.That(await Refused(await End(_owner)), Does.Contain("no open workspace"));
    }

    [Test]
    public async Task Nobody_sends_the_sign_ins_own_commands()
    {
        using var owner = _factory.WithSession(_owner);
        using var platform = _factory.AsPlatform();
        foreach (var client in new[] { owner, platform })
            foreach (var (schema, type) in new[] { ("connect-directory", "ConnectDirectory"), ("admit-member", "AdmitMember") })
            {
                var sent = await client.PostAsync($"{Route(_workspace)}/commands", Testbed.Envelope(schema, type,
                    new { TenantId = _workspace, CorrelationId = _workspace, Provider = "microsoft", Directory = Entra, Subject = "x", ConnectedBy = _owner, MemberId = _owner }));
                Assert.That(sent.IsSuccessStatusCode, Is.False, schema);
            }
        Assert.That(_factory.Accounting.Account(_workspace)!.Directory, Is.Null);
    }

    [Test]
    public async Task Google_names_the_companys_domain()
    {
        using var owner = _factory.WithSession(_owner);
        _factory.Provider.Google("owner-sub", "Acme.example", "owner@acme.example");
        await Session(await SignIn(owner, "google", "connect", _workspace));
        _factory.Provider.Google("maria-sub", "acme.example", "maria@acme.example");
        var (token, account, _) = await Session(await SignIn(provider: "google"));
        Assert.That(_factory.Accounting.Account(account)!.Email, Is.EqualTo("maria@acme.example"));
        using var maria = _factory.With(token);
        Assert.That((await maria.GetAsync($"{Route(_workspace)}/queries/get-orders")).StatusCode, Is.EqualTo(HttpStatusCode.OK));

        _factory.Provider.Google("ben-sub", "acme.example", "ben@elsewhere.example");
        var (_, ben, _) = await Session(await SignIn(provider: "google"));
        Assert.That(_factory.Accounting.Account(ben)!.Email, Is.Null, "an address outside the domain is not the domain's to prove");
    }

    [Test]
    public void Its_code_and_its_session_never_reach_the_log()
    {
        foreach (var path in new[] { "/start", "/complete", "/Complete/" })
            Assert.That(Windlet.Api.Middleware.RequestLoggingMiddleware.IsSecretBearing(Windlet.Api.Controllers.DirectorySignInController.Path + path), Is.True, path);
    }

    [Test]
    public async Task A_host_with_no_provider_offers_none()
    {
        using var bare = new WindletServerFactory();
        using var client = bare.CreateClient();
        Assert.That((await Testbed.Json(await client.GetAsync("/api/best/auth/directory"))).GetProperty("providers").GetArrayLength(), Is.Zero);
        Assert.That(await Refused(await client.PostAsync("/api/best/auth/directory/start", Body(new { provider = "microsoft" }))), Does.Contain("no company sign-in is offered"));
        using var both = _factory.CreateClient();
        Assert.That((await Testbed.Json(await both.GetAsync("/api/best/auth/directory"))).GetProperty("providers").EnumerateArray().Select(p => p.GetString()), Is.EqualTo(new[] { "microsoft", "google" }));
    }

    [Test]
    public async Task The_form_is_told_of_a_provider_only_while_some_workspace_is_connected_to_it()
    {
        using var nobody = _factory.CreateClient();
        async Task<string?[]> Connected() => (await Testbed.Json(await nobody.GetAsync("/api/best/auth/directory"))).GetProperty("connected").EnumerateArray().Select(p => p.GetString()).ToArray();
        Assert.That(await Connected(), Is.Empty);
        using var owner = _factory.With(await ConnectMicrosoft());
        Assert.That(await Connected(), Is.EqualTo(new[] { "microsoft" }));
        var ended = await owner.PostAsync($"{Route(_workspace)}/commands", Testbed.Envelope("disconnect-directory", "DisconnectDirectory", new { TenantId = _workspace }));
        Assert.That(ended.StatusCode, Is.EqualTo(HttpStatusCode.Created), await ended.Content.ReadAsStringAsync());
        Assert.That(await Connected(), Is.Empty);
        _factory.Accounting.Readable = false;
        Assert.That((await nobody.GetAsync("/api/best/auth/directory")).StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable), "not read is not none");
    }
}
