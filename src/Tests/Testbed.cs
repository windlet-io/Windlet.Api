using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Windlet.Api.Auth;
using Windlet.Contracts;
using Windlet.Services.Platform;

namespace Windlet.Tests;

/// <summary>
/// The host under test: the real pipeline (auth schemes, filters, rate limiter, the one entry point, the router) over fakes of
/// the components and what the Synchroniser folds of them: Windlet.Accounting and its store (<see cref="FakeAccounting"/>),
/// Windlet.Market and its index (<see cref="FakeMarket"/>), the change stream (<see cref="FakeEventFeed"/>). The schema
/// catalogue is the real src/Api/Schemas files; Hanko's settings point at two test issuers, the people's and the administrators', whose key set is a test key.
/// </summary>
public class WindletServerFactory : WebApplicationFactory<Api.Program>
{
    public const string Issuer = "https://hanko.test";
    public const string Audience = "windlet.test";
    public const string AdminIssuer = "https://hanko-admin.test";
    public const string AdminAudience = "admin.windlet.test";
    public const string PlatformKey = "test-platform-key";
    public const string TokenSecret = "test-best-token-signing-secret";

    // The fakes fold a change at once (unless a test lags the market's index): the streams' menu need not wait for an index to take it.
    static WindletServerFactory()
    {
        Windlet.Services.LiveTelemetryFeeder.Settle = TimeSpan.FromMilliseconds(100);
        Windlet.Services.LiveTelemetryFeeder.Confirm = TimeSpan.FromMilliseconds(800);
        Windlet.Services.LiveTelemetryFeeder.Reopen = TimeSpan.FromMilliseconds(400);
        // A followed get-job-logs asks again every 50 ms, set once for the process, since the fixtures run in parallel (Windlet.Ui#193).
        Windlet.Services.Queries.JobQueries.FollowEvery = TimeSpan.FromMilliseconds(50);
    }
    public static readonly RsaSecurityKey Key = new(RSA.Create(2048)) { KeyId = "hanko-test" };
    public const string RegistryHost = "registry.windlet.test";
    /// <summary>The key the registry's tokens are signed with, and the file the host reads it from.</summary>
    public static readonly ECDsa RegistryKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private static readonly Lazy<string> RegistryKeyFile = new(() =>
    {
        var path = Path.Combine(Path.GetTempPath(), $"windlet-registry-test-{Environment.ProcessId}.pem");
        File.WriteAllText(path, RegistryKey.ExportPkcs8PrivateKeyPem());
        return path;
    });

    public Dictionary<string, string?> Settings { get; } = new();

    /// <summary>Windlet.Accounting and its store, faked behind the API's two seams to them.</summary>
    public FakeAccounting Accounting { get; } = new();
    /// <summary>Windlet.Market, its index and the clock that places and ends orders: the test's.</summary>
    public FakeMarket Market { get; } = new();
    public FakeStorage Storage { get; }
    public FakeObjectStore Objects { get; } = new();
    public FakeImageSizes Images { get; } = new();
    public FakeNodeReleases Releases { get; } = new();
    /// <summary>The payment provider, behind its seam.</summary>
    public FakePayments Payments { get; } = new();
    /// <summary>Windlet.Memorising and the memories its facts fold into (Windlet.Ui#277).</summary>
    public FakeMemorising Memorising { get; } = new();

    public WindletServerFactory() { Storage = new FakeStorage(Accounting, Market); }

    /// <summary>Windlet.Telemetry's logs and readings history.</summary>
    public FakeTelemetry Telemetry { get; } = new();
    /// <summary>The change stream the market's facts are told on.</summary>
    public FakeEventFeed Events => Market.Feed;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Test");
        builder.UseSetting("Schema:PathRoot", Testbed.SchemasDir());
        builder.UseSetting("MenuPath", Testbed.MenuPath());
        builder.UseSetting("StacksPath", Testbed.StacksPath());
        builder.UseSetting("Onboarding:PollIntervalSeconds", "1");
        builder.UseSetting("Console:EncryptionKey", Convert.ToBase64String(new byte[32]));
        builder.UseSetting("Onboarding:VerificationUri", "https://windlet.test/activate");
        builder.UseSetting("SiteUrl", "https://windlet.test");
        builder.UseSetting("Gateway:Url", "https://run.windlet.test");
        builder.UseSetting("PlatformApiKey", PlatformKey);
        builder.UseSetting("BestAuth:TokenSigningSecret", TokenSecret);
        builder.UseSetting("JwtSettings:Issuer", Issuer);
        builder.UseSetting("JwtSettings:Audience", Audience);
        builder.UseSetting("JwtSettings:JwksEndpoint", "http://127.0.0.1:9/.well-known/jwks.json");
        builder.UseSetting("AdminJwtSettings:Issuer", AdminIssuer);
        builder.UseSetting("AdminJwtSettings:Audience", AdminAudience);
        builder.UseSetting("AdminJwtSettings:JwksEndpoint", "http://127.0.0.1:9/admin/.well-known/jwks.json");
        builder.UseSetting("RateLimit:GlobalPermitLimit", "5000");
        builder.UseSetting("RateLimit:WritePermitLimit", "5000");
        builder.UseSetting("RateLimit:NodePermitLimit", "5000");
        builder.UseSetting("RateLimit:AccountNodesPermitLimit", "50000");
        builder.UseSetting("RateLimit:PublicWritePermitLimit", "500");
        builder.UseSetting("RateLimit:PublicReadPermitLimit", "5000");
        builder.UseSetting("SettleSeconds", "2");
        builder.UseSetting("Registry:Host", RegistryHost);
        builder.UseSetting("Storage:Endpoint", "https://store.test");
        builder.UseSetting("Storage:Bucket", "windlet-test");
        builder.UseSetting("Registry:SigningKeyFile", RegistryKeyFile.Value);
        builder.UseSetting("Payments:ApiKey", "rk_test_fake");
        builder.UseSetting("Payments:WebhookSecret", "whsec_test_fake");
        foreach (var (k, v) in Settings) builder.UseSetting(k, v);
        builder.ConfigureServices(services =>
        {
            // Hanko is a dependency behind two seams: its key set is the test key, and its people answer a fixed email. No network.
            foreach (var d in services.Where(d => d.ServiceType == typeof(IHankoKeys) || d.ServiceType == typeof(IHankoPeople)).ToList()) services.Remove(d);
            services.AddSingleton<IHankoKeys>(new TestKeys());
            services.AddSingleton<IHankoPeople>(new TestPeople());
            // The components' queues, the index their facts are folded into and the change stream: the fakes, applied at once.
            // No broker, no Elasticsearch.
            foreach (var d in services.Where(d => d.ServiceType == typeof(ICommandBus) || d.ServiceType == typeof(IAccountStore)
                         || d.ServiceType == typeof(IMarketStore) || d.ServiceType == typeof(IEventFeed) || d.ServiceType == typeof(IReadingsBus) || d.ServiceType == typeof(IReadingsFeed)
                         || d.ServiceType == typeof(ILogsBus) || d.ServiceType == typeof(ILogsFeed) || d.ServiceType == typeof(IKeyUseBus) || d.ServiceType == typeof(IKeyUsesFeed) || d.ServiceType == typeof(IPlatformLogsFeed) || d.ServiceType == typeof(INodeLogs) || d.ServiceType == typeof(ITelemetryReader)).ToList()) services.Remove(d);
            services.AddSingleton<ICommandBus>(new FakeQueues(Accounting, Market, Memorising));
            foreach (var d in services.Where(d => d.ServiceType == typeof(IMemoryStore)).ToList()) services.Remove(d);
            services.AddSingleton<IMemoryStore>(Memorising);
            services.AddSingleton<IAccountStore>(Accounting);
            services.AddSingleton<IMarketStore>(Market);
            services.AddSingleton<IReadingsBus>(Market);
            services.AddSingleton<IReadingsFeed>(Market);
            services.AddSingleton<ILogsBus>(Telemetry);
            services.AddSingleton<ILogsFeed>(Telemetry);
            services.AddSingleton<IKeyUseBus>(Telemetry);
            services.AddSingleton<IKeyUsesFeed>(Telemetry);
            services.AddSingleton<IPlatformLogsFeed>(Telemetry);
            services.AddSingleton<INodeLogs>(Telemetry);
            services.AddSingleton<ITelemetryReader>(Telemetry);
            services.AddSingleton<IEventFeed>(Market.Feed);
            foreach (var d in services.Where(d => d.ServiceType == typeof(IStorageStore) || d.ServiceType == typeof(IObjectStore) || d.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService) && d.ImplementationType == typeof(Windlet.Services.Storage.UploadSweeper)).ToList()) services.Remove(d);
            services.AddSingleton<IStorageStore>(Storage);
            services.AddSingleton<IObjectStore>(Objects);
            foreach (var d in services.Where(d => d.ServiceType == typeof(IImageSizes)).ToList()) services.Remove(d);
            services.AddSingleton<IImageSizes>(Images);
            foreach (var d in services.Where(d => d.ServiceType == typeof(INodeReleases)).ToList()) services.Remove(d);
            services.AddSingleton<INodeReleases>(Releases);
            foreach (var d in services.Where(d => d.ServiceType == typeof(IPaymentProvider)).ToList()) services.Remove(d);
            services.AddSingleton<IPaymentProvider>(Payments);
        });
    }

    public const string Email = "ada@example.test";

    private sealed class TestKeys : IHankoKeys
    {
        public IEnumerable<SecurityKey> Get(string? issuer, string? keyId) => [Key];
    }

    private sealed class TestPeople : IHankoPeople
    {
        public Task<(bool Read, string? Email)> PrimaryEmailAsync(string sessionToken, CancellationToken ct) => Task.FromResult((true, (string?)Email));
    }

    /// <summary>A client with the account's key in X-Api-Key.</summary>
    public HttpClient WithKey(string key)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Add(AuthConstants.ApiKeyHeaderName, key);
        return client;
    }

    /// <summary>A client with the person's Hanko session.</summary>
    public HttpClient WithSession(string subject)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Testbed.Session(subject));
        return client;
    }

    /// <summary>A client with an administrator's Hanko session: a person of the administrators' own project.</summary>
    public HttpClient WithAdminSession(string subject, DateTime? expires = null, string? email = null)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Testbed.AdminSession(subject, expires, email: email));
        return client;
    }

    public HttpClient AsPlatform() => WithKey(PlatformKey);
}

public static partial class Testbed
{
    public static string SrcDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Windlet.Api.slnx"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("src not found above " + AppContext.BaseDirectory);
    }

    public static string SchemasDir() => Path.Combine(SrcDir(), "Api", "Schemas");
    public static string MenuPath() => Path.Combine(SrcDir(), "Api", "menu.json");
    public static string StacksPath() => Path.Combine(SrcDir(), "Api", "stacks.json");

    public static string Session(string subject, DateTime? expires = null, RsaSecurityKey? key = null, string issuer = WindletServerFactory.Issuer, string audience = WindletServerFactory.Audience, string? email = null) =>
        new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = audience,
            Subject = new ClaimsIdentity(email is null ? [new Claim("sub", subject)] : [new Claim("sub", subject), new Claim("email", email)]),
            NotBefore = (expires ?? DateTime.UtcNow.AddMinutes(10)).AddHours(-1),
            Expires = expires ?? DateTime.UtcNow.AddMinutes(10),
            SigningCredentials = new SigningCredentials(key ?? WindletServerFactory.Key, SecurityAlgorithms.RsaSha256)
        });

    public static string AdminSession(string subject, DateTime? expires = null, string audience = WindletServerFactory.AdminAudience, string? email = null) =>
        Session(subject, expires, issuer: WindletServerFactory.AdminIssuer, audience: audience, email: email);

    private static readonly JsonSerializerOptions NoNulls = new() { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    public static StringContent Envelope(string schema, string type, object data, string? dataschema = null) =>
        new(JsonSerializer.Serialize(new
        {
            specversion = "1.0",
            id = Guid.NewGuid().ToString(),
            source = "tests",
            type,
            datacontenttype = "application/json",
            dataschema = dataschema ?? $"{schema}/1.0",
            data
        }, NoNulls), Encoding.UTF8, "application/cloudevents+json");

    public static async Task<JsonElement> Json(HttpResponseMessage r) => JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;

    public static FormUrlEncodedContent Form(params (string Key, string Value)[] pairs) => new(pairs.ToDictionary(p => p.Key, p => p.Value));

    public sealed record SseEvent(string? Id, JsonElement Data);

    /// <summary>Waits until something holds on this host, such as a stream listening, and fails when it does not within 15 seconds.</summary>
    public static async Task Until(Func<bool> holds)
    {
        for (var i = 0; !holds(); i++)
        {
            if (i == 600) throw new TimeoutException("What the test waits for did not come to hold within 15 seconds.");
            await Task.Delay(25);
        }
    }

    /// <summary>
    /// Reads the account's event stream until <paramref name="until"/> is satisfied or the time runs out: the events read, in order.
    /// </summary>
    /// <summary>The stream's facts, as they come; with <paramref name="telemetry"/>, the telemetry between them too (the menu, the readings: an event with no id).
    /// With <paramref name="quiet"/>, once <paramref name="until"/> holds it reads on for that long, so an event that should not come
    /// after it is still caught, and returns then rather than at the timeout (Windlet.Ui#193). <paramref name="opened"/> is set once the stream
    /// has told its first event (with <paramref name="opensOn"/>, the first that holds it), so a test acts after it is attached rather than
    /// after a guess at how long that takes.</summary>
    public static async Task<List<SseEvent>> ReadStreamAsync(HttpClient client, string url, Func<List<SseEvent>, bool> until, TimeSpan timeout, string? lastEventId = null, bool telemetry = false, TimeSpan? quiet = null, TaskCompletionSource? opened = null, Func<SseEvent, bool>? opensOn = null)
    {
        var tail = false;
        var events = new List<SseEvent>();
        using var cts = new CancellationTokenSource(timeout);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (lastEventId is not null) request.Headers.Add("Last-Event-ID", lastEventId);
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            if (response.StatusCode != System.Net.HttpStatusCode.OK)
                throw new InvalidOperationException($"stream answered {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync(cts.Token)}");
            await using var stream = await response.Content.ReadAsStreamAsync(cts.Token);
            using var reader = new StreamReader(stream);
            string? id = null;
            string? data = null;
            while (!cts.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(cts.Token);
                if (line is null) break;
                if (line.StartsWith("id: ", StringComparison.Ordinal)) id = line[4..];
                else if (line.StartsWith("data: ", StringComparison.Ordinal)) data = line[6..];
                else if (line.Length == 0)
                {
                    if (data is not null && (telemetry || id is not null))
                    {
                        events.Add(new SseEvent(id, JsonDocument.Parse(data).RootElement));
                        if (opensOn?.Invoke(events[^1]) ?? true) opened?.TrySetResult();
                        if (!tail && until(events))
                        {
                            if (quiet is not { } q) break;
                            tail = true;
                            cts.CancelAfter(q);
                        }
                    }
                    id = null;
                    data = null;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        return events;
    }

    public static string? Type(this SseEvent e) => e.Data.GetProperty("type").GetString();

    /// <summary>Polls until the predicate holds or the time runs out; true when it held.</summary>
    public static async Task<bool> Eventually(Func<Task<bool>> condition, TimeSpan timeout)
    {
        var until = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < until)
        {
            if (await condition()) return true;
            await Task.Delay(50);
        }
        return await condition();
    }
}
