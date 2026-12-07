using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Windlet.Contracts;
using Windlet.Contracts.Model;
using Windlet.Contracts.Model.Platform;
using Windlet.Services;
using Windlet.Services.Platform;

namespace Windlet.Tests;

/// <summary>A key's use: told once in its time for each key, never a request's cost, and what cannot be told never fails a request.</summary>
public class KeyUsesTests
{
    private sealed class Bus : IKeyUseBus
    {
        public List<(string Tenant, string Key, DateTime At)> Told { get; } = [];
        public bool Down { get; set; }

        public Task PublishAsync(string tenantId, string keyId, DateTime usedAt)
        {
            if (Down) throw new InvalidOperationException("down");
            Told.Add((tenantId, keyId, usedAt));
            return Task.CompletedTask;
        }
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public void Advance(TimeSpan by) => now += by;
        public override DateTimeOffset GetUtcNow() => now;
    }

    private Bus _bus = null!;
    private Clock _clock = null!;
    private KeyUses _uses = null!;

    [SetUp]
    public void SetUp()
    {
        _bus = new Bus();
        _clock = new Clock(new DateTimeOffset(2026, 11, 4, 1, 0, 0, TimeSpan.Zero));
        _uses = new KeyUses(_bus, new AppSettings { KeyUseSeconds = 60 }, _clock, NullLogger<KeyUses>.Instance);
    }

    [Test]
    public async Task A_key_is_told_once_in_its_time_however_many_requests_and_another_on_its_own()
    {
        for (var i = 0; i < 50; i++) await _uses.Note("t-1", "hash-a");
        await _uses.Note("t-1", "hash-b");
        Assert.That(_bus.Told.Select(t => t.Key), Is.EqualTo(new[] { Account.UseIdOf("hash-a"), Account.UseIdOf("hash-b") }));

        _clock.Advance(TimeSpan.FromSeconds(59));
        await _uses.Note("t-1", "hash-a");
        Assert.That(_bus.Told, Has.Count.EqualTo(2));

        _clock.Advance(TimeSpan.FromSeconds(1));
        await _uses.Note("t-1", "hash-a");
        Assert.That(_bus.Told, Has.Count.EqualTo(3));
        Assert.That(_bus.Told[^1].At, Is.EqualTo(_clock.GetUtcNow().UtcDateTime));
    }

    [Test]
    public async Task A_use_that_cannot_be_told_fails_nothing()
    {
        _bus.Down = true;
        await _uses.Note("t-1", "hash-a");
        Assert.That(_bus.Told, Is.Empty);
    }

    [Test]
    public async Task A_key_used_shows_its_last_use_on_get_account_and_another_of_the_account_stays_unchanged()
    {
        await using var factory = new WindletServerFactory();
        var account = "key-uses-" + Guid.NewGuid().ToString("N");
        var used = await Testbed.KeyFor(factory, account, "used");
        await Testbed.KeyFor(factory, account, "other");
        using var agent = factory.WithKey(used);

        JsonElement[] keys = [];
        Assert.That(await Testbed.Eventually(async () =>
        {
            var read = await agent.GetAsync($"/api/best/tenants/{account}/queries/get-account");
            keys = (await Testbed.Json(read)).GetProperty("keys").EnumerateArray().Where(k => k.GetProperty("kind").GetString() == "agent").Select(k => k.Clone()).ToArray();
            return keys.Single(k => k.GetProperty("label").GetString() == "used").GetProperty("last_used_at").ValueKind == JsonValueKind.String;
        }, TimeSpan.FromSeconds(10)), Is.True, "the key used shows its use");
        Assert.That(keys.Single(k => k.GetProperty("label").GetString() == "other").GetProperty("last_used_at").ValueKind, Is.EqualTo(JsonValueKind.Null), "the other is unchanged");
    }

    [Test]
    public async Task A_key_used_is_told_on_its_accounts_stream_by_its_id_as_get_account_names_it_and_no_one_elses()
    {
        await using var factory = new WindletServerFactory();
        var account = "key-uses-" + Guid.NewGuid().ToString("N");
        var other = "key-uses-" + Guid.NewGuid().ToString("N");
        using var watcher = factory.WithKey(await Testbed.KeyFor(factory, account, "watcher"));
        var usedKey = await Testbed.KeyFor(factory, account, "used");
        using var stranger = factory.WithKey(await Testbed.KeyFor(factory, other));
        var keys = (await Testbed.Json(await watcher.GetAsync($"/api/best/tenants/{account}/queries/get-account"))).GetProperty("keys").EnumerateArray().ToList();
        var usedId = keys.Single(k => k.GetProperty("label").GetString() == "used").GetProperty("id").GetString();

        var mine = Testbed.ReadStreamAsync(watcher, $"/api/best/tenants/{account}/events/stream", e => e.Any(x => x.Type() == LiveTelemetry.KeyUsedType && x.Data.GetProperty("data").GetProperty("key").GetString() == usedId), TimeSpan.FromSeconds(8), telemetry: true);
        var theirs = Testbed.ReadStreamAsync(stranger, $"/api/best/tenants/{other}/events/stream", _ => false, TimeSpan.FromSeconds(3), telemetry: true);
        var live = factory.Services.GetRequiredService<LiveTelemetry>();
        for (var waited = 0; waited < 200 && !live.WantsKeyUse(account, "any-use", DateTime.UtcNow); waited++) await Task.Delay(25);   // the stream listens
        using (var used = factory.WithKey(usedKey)) await used.GetAsync($"/api/best/tenants/{account}/queries/get-menu");

        var told = (await mine).Where(e => e.Type() == LiveTelemetry.KeyUsedType).Select(e => e.Data.GetProperty("data")).Where(d => d.GetProperty("key").GetString() == usedId).ToList();
        Assert.That(told, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(told[0].EnumerateObject().Select(p => p.Name), Is.EquivalentTo(new[] { "key", "last_used_at" }), "the key's id and when, never its hash");
            Assert.That(told[0].GetProperty("last_used_at").ValueKind, Is.EqualTo(JsonValueKind.String));
        });
        Assert.That((await theirs).Where(e => e.Type() == LiveTelemetry.KeyUsedType).Select(e => e.Data.GetProperty("data").GetProperty("key").GetString()),
            Has.None.EqualTo(usedId), "another account hears none of this account's keys (its stream opening is a use of its own key, which it may hear)");
        Assert.That(BestEvents.Types, Does.Contain(LiveTelemetry.KeyUsedType));
        Assert.That(BestEvents.AdminTypes, Does.Not.Contain(LiveTelemetry.KeyUsedType));
        Assert.That(BestEvents.Described, Does.Contain(LiveTelemetry.KeyUsedDescribed));
    }

    [Test]
    public void A_keys_use_is_told_to_its_account_alone_at_most_once_a_minute_and_wanted_only_where_a_stream_of_it_listens()
    {
        var live = new LiveTelemetry();
        var now = DateTime.UtcNow;
        Assert.That(live.WantsKeyUse("acct", "u-1", now), Is.False, "no stream listens");
        using var mine = live.Listen(admin: false, account: "acct");
        using var admin = live.Listen(admin: true);
        using var other = live.Listen(admin: false, account: "other");
        Assert.That(live.WantsKeyUse("acct", "u-1", now), Is.True);
        Assert.That(live.TellKeyUsed("acct", "u-1", "k-1", now, now), Is.True);
        Assert.That(live.WantsKeyUse("acct", "u-1", now.AddSeconds(30)), Is.False);
        Assert.That(live.TellKeyUsed("acct", "u-1", "k-1", now.AddSeconds(30), now.AddSeconds(30)), Is.False, "once a minute a key");
        Assert.That(live.TellKeyUsed("acct", "u-2", "k-2", now, now.AddSeconds(30)), Is.True, "another key has its own minute");
        Assert.That(live.WantsKeyUse("acct", "u-1", now - TimeSpan.FromSeconds(1)), Is.False, "an older use, arriving late, is not told");
        var minuteOn = now + LiveTelemetry.KeyUseEvery;
        Assert.That(live.WantsKeyUse("acct", "u-1", minuteOn), Is.True);
        Assert.That(live.TellKeyUsed("acct", "u-1", "k-1", minuteOn, now.AddSeconds(59.9)), Is.True,
            "a use a minute after the last told is told though the bus brought it sooner, so a busy key is told each minute, not each other");
        static List<string> Keys(ILiveListener l)
        {
            var keys = new List<string>();
            while (l.Envelopes.TryRead(out var e)) if (e["type"]!.GetValue<string>() == LiveTelemetry.KeyUsedType) keys.Add(e["data"]!["key"]!.GetValue<string>());
            return keys;
        }
        Assert.That(Keys(mine), Is.EqualTo(new[] { "k-1", "k-2", "k-1" }));
        Assert.That(Keys(admin).Concat(Keys(other)), Is.Empty);
    }

    [Test]
    public void The_key_uses_exchange_read_back_gives_each_use_as_the_bus_wrote_it_and_nothing_that_does_not_read()
    {
        var at = new DateTime(2026, 11, 7, 12, 0, 0, 250, DateTimeKind.Utc);
        var (properties, body) = Windlet.Bus.RabbitMq.RabbitMqKeyUseBus.Message("acct", "abc123", at);
        Assert.That(properties.Type, Is.EqualTo(Windlet.Bus.RabbitMq.RabbitMqKeyUseBus.KeyUseType));
        Assert.That(Windlet.Bus.RabbitMq.RabbitMqKeyUsesFeed.Read(body), Is.EqualTo(new KeyUse("acct", "abc123", at)));
        Assert.That(Windlet.Bus.RabbitMq.RabbitMqKeyUsesFeed.Read("not json"u8), Is.Null);
        Assert.That(Windlet.Bus.RabbitMq.RabbitMqKeyUsesFeed.Read("{\"tenantId\":\"acct\",\"keyId\":\"k\"}"u8), Is.Null, "no time, no use");
    }

    [Test]
    public async Task An_account_is_read_though_its_keys_uses_cannot_be()
    {
        await using var factory = new WindletServerFactory();
        var account = "key-uses-" + Guid.NewGuid().ToString("N");
        using var agent = factory.WithKey(await Testbed.KeyFor(factory, account));
        var known = await Testbed.Json(await agent.GetAsync($"/api/best/tenants/{account}/queries/get-account"));
        Assert.That(known.GetProperty("last_use_known").GetBoolean(), Is.True);

        factory.Telemetry.Readable = false;
        var read = await agent.GetAsync($"/api/best/tenants/{account}/queries/get-account");
        Assert.That(read.IsSuccessStatusCode, Is.True, await read.Content.ReadAsStringAsync());
        Assert.That((await Testbed.Json(read)).GetProperty("last_use_known").GetBoolean(), Is.False, "a null then says nothing");
    }

    [Test]
    public async Task An_account_answers_in_its_time_though_the_read_of_its_keys_uses_never_does()
    {
        await using var factory = new WindletServerFactory();
        var account = "key-uses-" + Guid.NewGuid().ToString("N");
        using var agent = factory.WithKey(await Testbed.KeyFor(factory, account));
        factory.Telemetry.KeyUsesStall = true;
        var read = await agent.GetAsync($"/api/best/tenants/{account}/queries/get-account").WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(read.IsSuccessStatusCode, Is.True, await read.Content.ReadAsStringAsync());
        Assert.That((await Testbed.Json(read)).GetProperty("last_use_known").GetBoolean(), Is.False);
        Assert.That(await Testbed.Eventually(() => Task.FromResult(factory.Telemetry.KeyUsesReadCancelled), TimeSpan.FromSeconds(5)), Is.True, "the read is let go of, not left to pile up");
    }

    [Test]
    public async Task Asking_which_accounts_a_key_opens_is_a_use_of_it()
    {
        await using var factory = new WindletServerFactory();
        var account = "key-uses-" + Guid.NewGuid().ToString("N");
        var key = await Testbed.KeyFor(factory, account, "listing");
        using var agent = factory.WithKey(key);
        var listed = await agent.GetAsync("/api/best/tenants");
        Assert.That(listed.IsSuccessStatusCode, Is.True, await listed.Content.ReadAsStringAsync());
        Assert.That(await ReadsAsUsed(factory, account, key, "listing"), Is.True);
    }

    [Test]
    [NonParallelizable] // it changes a process-wide static the other fixtures read (Windlet.Ui#193)
    public async Task A_stream_held_open_keeps_its_key_in_use_though_nothing_else_is_asked()
    {
        var was = Windlet.Api.Controllers.EventsController.KeepAlive;
        Windlet.Api.Controllers.EventsController.KeepAlive = TimeSpan.FromMilliseconds(100);
        try
        {
            await using var factory = new WindletServerFactory();
            var account = "key-uses-" + Guid.NewGuid().ToString("N");
            var key = await Testbed.KeyFor(factory, account, "listening");
            var keyId = Account.UseIdOf(Windlet.Api.Auth.AuthConstants.Sha256Hex(key));
            factory.Services.GetRequiredService<AppSettings>().KeyUseSeconds = 1;
            using var agent = factory.WithKey(key);
            using var open = new CancellationTokenSource();
            using var stream = await agent.GetAsync($"/api/best/tenants/{account}/events/stream", HttpCompletionOption.ResponseHeadersRead, open.Token);
            Assert.That(stream.IsSuccessStatusCode, Is.True);
            var reading = Task.Run(async () =>
            {
                try
                {
                    await using var body = await stream.Content.ReadAsStreamAsync(open.Token);
                    var buffer = new byte[1024];
                    while (await body.ReadAsync(buffer, open.Token) > 0) { }
                }
                catch (OperationCanceledException) { }
            });
            Assert.That(await Testbed.Eventually(() => Task.FromResult(factory.Telemetry.KeyUsesOf(account, keyId) >= 2), TimeSpan.FromSeconds(10)), Is.True,
                "told again while the stream stays open");
            await open.CancelAsync();
            await reading;
        }
        finally { Windlet.Api.Controllers.EventsController.KeepAlive = was; }
    }

    private static async Task<bool> ReadsAsUsed(WindletServerFactory factory, string account, string key, string label)
    {
        using var person = factory.WithSession(account);
        return await Testbed.Eventually(async () =>
        {
            var keys = (await Testbed.Json(await person.GetAsync($"/api/best/tenants/{account}/queries/get-account"))).GetProperty("keys");
            return keys.EnumerateArray().Single(k => k.TryGetProperty("label", out var l) && l.GetString() == label).GetProperty("last_used_at").ValueKind == JsonValueKind.String;
        }, TimeSpan.FromSeconds(10));
    }

    [Test]
    public async Task A_keys_exchange_for_a_token_is_a_use_of_it()
    {
        await using var factory = new WindletServerFactory();
        var account = "key-uses-" + Guid.NewGuid().ToString("N");
        var key = await Testbed.KeyFor(factory, account, "exchanged");
        var http = factory.CreateClient();
        var exchanged = await http.PostAsync("/api/best/auth/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials", ["client_id"] = account, ["client_secret"] = key
        }));
        Assert.That(exchanged.IsSuccessStatusCode, Is.True, await exchanged.Content.ReadAsStringAsync());
        Assert.That(await ReadsAsUsed(factory, account, key, "exchanged"), Is.True);
    }

    [Test]
    public async Task A_docker_login_is_a_use_of_the_key()
    {
        await using var factory = new WindletServerFactory();
        var account = "key-uses-" + Guid.NewGuid().ToString("N");
        var key = await Testbed.KeyFor(factory, account, "docker");
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/best/auth/registry-token");
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{account}:{key}")));
        var login = await factory.CreateClient().SendAsync(request);
        Assert.That(login.IsSuccessStatusCode, Is.True, await login.Content.ReadAsStringAsync());
        Assert.That(await ReadsAsUsed(factory, account, key, "docker"), Is.True);
    }

    [Test]
    public void The_id_a_use_is_kept_under_opens_nothing_and_is_the_same_for_a_key_each_time()
    {
        Assert.That(Account.UseIdOf("hash-a"), Is.EqualTo(Account.UseIdOf("hash-a")));
        Assert.That(Account.UseIdOf("hash-a"), Is.Not.EqualTo(Account.UseIdOf("hash-b")));
        Assert.That(Account.UseIdOf("hash-a"), Has.Length.EqualTo(16));
        Assert.That(Account.UseIdOf("hash-a"), Does.Not.Contain("hash-a"));
    }
}
