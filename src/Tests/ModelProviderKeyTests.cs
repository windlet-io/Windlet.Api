using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Windlet.Api.Middleware;
using Windlet.Contracts;
using Windlet.Contracts.Model;
using Windlet.Contracts.Model.Platform;
using Windlet.Services;
using Windlet.Services.Console;
using Windlet.Services.Platform;

namespace Windlet.Tests;

/// <summary>
/// A person's own model key on the surface: set and cleared by BEST commands, served only as its last four characters, never said
/// back or logged, and what the Console's next turn runs on.
/// </summary>
public class ModelProviderKeyTests
{
    private const string TheKey = "test-not-a-real-key-1234";
    private WindletServerFactory _factory = null!;
    private string _person = null!;

    [SetUp]
    public void Setup()
    {
        _person = Guid.NewGuid().ToString();
        _factory = new WindletServerFactory();
    }

    [TearDown]
    public void TearDown() => _factory.Dispose();

    private async Task<HttpClient> Agent(string? person = null) => _factory.WithKey(await Testbed.KeyFor(_factory, person ?? _person));

    private Task<HttpResponseMessage> Set(HttpClient client, string key, string? tenant = null) =>
        client.PostAsync($"/api/best/tenants/{tenant ?? _person}/commands",
            Testbed.Envelope("set-model-provider-key", "SetModelProviderKey", new { TenantId = tenant ?? _person, Provider = "openai", ProviderKey = key }));

    private Task<HttpResponseMessage> Clear(HttpClient client) =>
        client.PostAsync($"/api/best/tenants/{_person}/commands",
            Testbed.Envelope("clear-model-provider-key", "ClearModelProviderKey", new { TenantId = _person, Provider = "openai" }));

    private async Task<JsonElement> Read(HttpClient client)
    {
        var read = await client.GetAsync($"/api/best/tenants/{_person}/queries/get-model-keys");
        Assert.That(read.StatusCode, Is.EqualTo(HttpStatusCode.OK), await read.Content.ReadAsStringAsync());
        return (await Testbed.Json(read)).GetProperty("keys").EnumerateArray().Single();
    }

    [Test]
    public async Task The_recipe_walks_an_agent_through_setting_and_clearing_it()
    {
        using var agent = await Agent();
        var read = await agent.GetAsync($"/api/best/tenants/{_person}/workflows/io.windlet.workflows.use-your-own-model-key");
        Assert.That(read.StatusCode, Is.EqualTo(HttpStatusCode.OK), await read.Content.ReadAsStringAsync());
        Assert.That(await read.Content.ReadAsStringAsync(), Does.Contain("set-model-provider-key").And.Contain("get-model-keys").And.Contain("clear-model-provider-key"));
    }

    [Test]
    public async Task Set_it_shows_only_its_last_four_and_cleared_it_shows_none()
    {
        using var agent = await Agent();
        Assert.That((await Read(agent)).GetProperty("configured").GetBoolean(), Is.False);

        var set = await Set(agent, TheKey);
        Assert.That(set.StatusCode, Is.EqualTo(HttpStatusCode.Created), await set.Content.ReadAsStringAsync());
        var held = await Read(agent);
        Assert.Multiple(() =>
        {
            Assert.That(held.GetProperty("configured").GetBoolean(), Is.True);
            Assert.That(held.GetProperty("key_hint").GetString(), Is.EqualTo("1234"));
            Assert.That(held.ToString(), Does.Not.Contain(TheKey));
            Assert.That(held.ToString(), Does.Not.Contain("fake-ciphertext"));
        });

        Assert.That((await Clear(agent)).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        var gone = await Read(agent);
        Assert.That((gone.GetProperty("configured").GetBoolean(), gone.GetProperty("key_hint").ValueKind), Is.EqualTo((false, JsonValueKind.Null)));
    }

    [Test]
    public async Task A_key_on_a_file_read_with_its_line_end_is_taken_trimmed()
    {
        using var agent = await Agent();
        var set = await Set(agent, TheKey + "\r\n");
        Assert.That(set.StatusCode, Is.EqualTo(HttpStatusCode.Created), await set.Content.ReadAsStringAsync());
        Assert.That((await Read(agent)).GetProperty("key_hint").GetString(), Is.EqualTo("1234"));
    }

    [TestCase("two words here that are long enough")]
    [TestCase("line\nbreak-in-it that is long enough")]
    [TestCase("abcd")]
    [TestCase("nineteen-characters")]
    public async Task What_is_not_one_line_is_a_400_naming_the_field_that_does_not_say_the_key_back(string key)
    {
        using var agent = await Agent();
        var refused = await Set(agent, key);
        var body = await refused.Content.ReadAsStringAsync();
        Assert.Multiple(() =>
        {
            Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That(body, Does.Contain("ProviderKey"));
            Assert.That(body, Does.Not.Contain(key));
            Assert.That(body, Does.Not.Contain(JsonSerializer.Serialize(key).Trim('"')));
        });
        Assert.That(_factory.Accounting.Sent.Where(r => r.DataSchema!.ToString() == "set-model-provider-key/1.0"), Is.Empty);
    }

    [Test]
    public async Task A_key_too_long_for_the_schema_is_refused_without_saying_it_back()
    {
        using var agent = await Agent();
        var tooLong = new string('k', 513);
        var refused = await Set(agent, tooLong);
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await refused.Content.ReadAsStringAsync(), Does.Not.Contain(tooLong));
    }

    [Test]
    public async Task Another_accounts_key_is_neither_set_nor_read()
    {
        using var agent = await Agent();
        var other = Guid.NewGuid().ToString();
        using var _ = await Agent(other);

        Assert.That((await Set(agent, TheKey, other)).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That((await agent.GetAsync($"/api/best/tenants/{other}/queries/get-model-keys")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    [Test]
    public void The_request_log_never_keeps_the_key()
    {
        var logged = RequestLoggingMiddleware.SafeBody(JsonSerializer.Serialize(new { data = new { Provider = "openai", ProviderKey = TheKey } }));
        Assert.That(logged, Does.Not.Contain(TheKey));
        Assert.That(logged, Does.Contain("openai"));
    }

    // ── What the Console's next turn runs on ──

    private static readonly string Cipher = Convert.ToBase64String(new byte[32]);

    private static string Encrypt(string text)
    {
        var plain = Encoding.UTF8.GetBytes(text);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var tag = new byte[16];
        var body = new byte[plain.Length];
        using (var aes = new AesGcm(new byte[32], 16)) aes.Encrypt(nonce, plain, body, tag);
        return Convert.ToBase64String([.. nonce, .. tag, .. body]);
    }

    private static (ConsoleModels Models, List<(string Key, string Model)> Made) Models(FakeAccounting store, string platformKey = "the-platform-key")
    {
        var made = new List<(string Key, string Model)>();
        var settings = new AppSettings();
        settings.Console.OpenAiApiKey = platformKey;
        settings.Console.EncryptionKey = Cipher;
        return (new ConsoleModels(store, settings, (key, model) => { made.Add((key, model)); return new NoModel(); }, _ => false, NullLogger<ConsoleModels>.Instance), made);
    }

    private sealed class NoModel : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    [Test]
    public async Task A_person_with_a_key_runs_on_it_and_one_without_on_the_platforms_kept_client()
    {
        var store = new FakeAccounting();
        store.HoldModelKey("own", new ModelProviderKey { Provider = "openai", Ciphertext = Encrypt(TheKey), Hint = "1234" });
        var (models, made) = Models(store);

        store.Readable = false;
        Assert.That(async () => await models.ForAsync("own"), Throws.TypeOf<PlatformUnavailableException>(), "a store that does not answer never falls back to the platform's key or the default limits");
        Assert.That(made, Is.Empty);
        store.Readable = true;

        var own = await models.ForAsync("own");
        var platform = await models.ForAsync("other");
        var again = await models.ForAsync("other");

        Assert.Multiple(() =>
        {
            Assert.That(own!.OwnKey, Is.True);
            Assert.That(platform!.OwnKey, Is.False);
            Assert.That(again!.Client, Is.SameAs(platform.Client));
            Assert.That(made.Select(m => m.Key), Is.EqualTo(new[] { TheKey, "the-platform-key" }));
        });
    }

    [Test]
    public async Task A_key_that_cannot_be_read_falls_back_with_a_sentence_and_with_no_platform_key_the_Console_is_off()
    {
        var store = new FakeAccounting();
        store.HoldModelKey("own", new ModelProviderKey { Provider = "openai", Ciphertext = "not-what-was-encrypted", Hint = "1234" });

        var fallback = await Models(store).Models.ForAsync("own");
        Assert.That((fallback!.OwnKey, fallback.Notice), Is.EqualTo((false, "Your own key could not be read, so this turn runs on the platform's. Set it again on the account page.")));

        Assert.That(await Models(store, platformKey: "").Models.ForAsync("own"), Is.Null);
    }

    [Test]
    public async Task With_no_platform_key_a_person_with_their_own_still_runs()
    {
        var store = new FakeAccounting();
        store.HoldModelKey("own", new ModelProviderKey { Provider = "openai", Ciphertext = Encrypt(TheKey), Hint = "1234" });

        Assert.That((await Models(store, platformKey: "").Models.ForAsync("own"))!.OwnKey, Is.True);
        Assert.That(await Models(store, platformKey: "").Models.ForAsync("other"), Is.Null);
    }

    [Test]
    public async Task The_model_and_the_turns_are_the_platform_settings_of_the_moment()
    {
        var store = new FakeAccounting();
        var (models, made) = Models(store);
        var first = await models.ForAsync("other");
        store.HoldPlatformSetting("console.model", "gpt-next");
        store.HoldPlatformSetting("console.turns_per_day", "7");
        var second = await models.ForAsync("other");

        Assert.Multiple(() =>
        {
            Assert.That(first!.TurnsPerDay, Is.EqualTo(100));
            Assert.That(second!.TurnsPerDay, Is.EqualTo(7));
            Assert.That(made.Select(m => m.Model), Is.EqualTo(new[] { "gpt-5.6-luna", "gpt-next" }));
        });
    }
}
