using System.Net;
using System.Security.Cryptography;
using System.Text;
using Contracts;
using Contracts.Model.Accounting;
using Microsoft.IdentityModel.Tokens;
using Tests.Fakes;

namespace Tests;

/// <summary>
/// The Api host keeps Hanko's signing keys (2026-10-07, Synion.Docs#5): every signed-in request used to fetch the key set, blocking a
/// thread on Hanko. Read once and kept; a key id not seen yet reads again, at most once a minute.
/// </summary>
public class ApiHankoKeysTests
{
    /// <summary>Hanko answering each read with the next key set given, the last one from then on.</summary>
    private sealed class CountingHanko(params string[] answers) : HttpMessageHandler
    {
        public int Reads;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var n = Interlocked.Increment(ref Reads);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answers[Math.Min(n, answers.Length) - 1], Encoding.UTF8, "application/json") });
        }
    }

    /// <summary>Hanko answering once the test says so: the read the host started is still running when a request arrives.</summary>
    private sealed class AnsweringLater(Task<string> jwks) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            new(HttpStatusCode.OK) { Content = new StringContent(await jwks, Encoding.UTF8, "application/json") };
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static Api.Auth.HankoKeys Keys(HttpMessageHandler hanko, TimeProvider? clock = null) =>
        new(new Contracts.Model.JwtSettings { JwksEndpoint = "http://hanko.test/.well-known/jwks.json" }, new OneClient(hanko),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Api.Auth.HankoKeys>.Instance, clock);

    private sealed class OneClient(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private static string Jwks(string kid)
    {
        using var rsa = RSA.Create(2048);
        var p = rsa.ExportParameters(false);
        return $$"""{"keys":[{"kty":"RSA","use":"sig","kid":"{{kid}}","n":"{{Base64UrlEncoder.Encode(p.Modulus)}}","e":"{{Base64UrlEncoder.Encode(p.Exponent)}}"}]}""";
    }

    [Test]
    public void The_keys_are_read_once_and_kept_and_an_unknown_key_id_reads_again_at_most_once_a_minute()
    {
        var hanko = new CountingHanko(Jwks("k1"), Jwks("k2"));
        var clock = new Clock();
        var keys = Keys(hanko, clock);

        Assert.That(keys.Get("k1").Select(k => k.KeyId), Is.EqualTo(new[] { "k1" }), "the first request waits for the one read");
        for (var i = 0; i < 20; i++) Assert.That(keys.Get("k1").Count(), Is.EqualTo(1));
        Assert.That(hanko.Reads, Is.EqualTo(1), "twenty more requests, no read: the keys are kept");

        Assert.That(keys.Get("k2").Select(k => k.KeyId), Is.EqualTo(new[] { "k1" }), "an unknown key id answers with what is kept");
        Assert.That(hanko.Reads, Is.EqualTo(1), "and reads again at most once a minute");

        clock.Now += TimeSpan.FromSeconds(61);
        Assert.That(keys.Get("k2").Select(k => k.KeyId), Is.EqualTo(new[] { "k1" }), "a minute on, it starts a read and is answered with what is kept meanwhile");
        Assert.That(SpinWait.SpinUntil(() => keys.Get("k2").Any(k => k.KeyId == "k2"), TimeSpan.FromSeconds(6)), Is.True, "the read it started brings the new key");
        Assert.That(hanko.Reads, Is.EqualTo(2), "with one more read");
    }

    /// <summary>
    /// The host starts the first read as it starts; a request that arrives while that read is still running waits for it, rather than
    /// finding no keys and answering 401 (Copilot review, 2026-10-07).
    /// </summary>
    [Test]
    public void A_request_arriving_during_the_read_the_host_started_waits_for_it()
    {
        var jwks = new TaskCompletionSource<string>();
        var keys = Keys(new AnsweringLater(jwks.Task));
        keys.Refresh(); // as HankoKeysAtStart does
        _ = Task.Delay(300).ContinueWith(_ => jwks.SetResult(Jwks("k1")));

        Assert.That(keys.Get("k1").Select(k => k.KeyId), Is.EqualTo(new[] { "k1" }), "the first session waits for that read");
    }

    /// <summary>
    /// The owner's production read checks the project TYPED, as the guest surface does (Synion.Docs#5): a production read under another
    /// project of the same account is not found, and under its own it is.
    /// </summary>
    [Test]
    public async Task The_owners_production_read_answers_only_under_the_productions_own_project()
    {
        const string tenant = "6f2a1c4e-1111-4bbb-9ccc-0000000000aa", key = "sk-test-owner-key";
        const string mine = "aaaaaaaa-0000-4000-8000-0000000000a1", other = "aaaaaaaa-0000-4000-8000-0000000000a2", production = "bbbbbbbb-0000-4000-8000-0000000000b1";
        var reader = new FakeDataReader
        {
            FakeUserProfile = new UserProfile { Id = tenant, LicenseName = "Beta", Email = "a@example.com", Hash = Api.Auth.AuthConstants.Sha256Hex(key) },
            Projects = [new Contracts.Model.Composing.ProjectDto { Id = mine, TenantId = tenant, Name = "Mine" }, new Contracts.Model.Composing.ProjectDto { Id = other, TenantId = tenant, Name = "Other" }],
            Productions = [new Contracts.Model.Composing.ProductionDto { Id = production, TenantId = tenant, ProjectId = mine, Name = "One", Purpose = "tutorial" }]
        };
        using var factory = new ApiServerFactory(reader);
        using var http = factory.CreateClient();
        Task<HttpResponseMessage> Get(string project)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, $"/api/synion/tenants/{tenant}/projects/{project}/productions/{production}");
            request.Headers.Add(Api.Auth.AuthConstants.ApiKeyHeaderName, key);
            return http.SendAsync(request);
        }
        Assert.That((await Get(other)).StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "another project's production is not found here");
        Assert.That((await Get(mine)).StatusCode, Is.EqualTo(HttpStatusCode.OK), "under its own project it is");
    }
}
