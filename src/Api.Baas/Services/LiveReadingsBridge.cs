using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using Contracts.Model;
using Microsoft.AspNetCore.SignalR.Client;
using Services;

namespace Api.Baas.Services;

/// <summary>
/// The BaaS on the Api's live hub (Sudio.Docs#144), as DotQuant's LiveBarsBridge joins TradeHub: the server client type with the
/// internal credential (the platform's key), connected when the first events stream asks and kept, reconnecting by itself. It follows
/// an account while at least one of its streams is open (FollowAccount, counted), follows again after a reconnect, and routes each
/// <c>ProgressRead</c> to that account's streams. A stream that cannot follow goes on with the stored changes alone.
/// </summary>
public sealed class LiveReadingsBridge(AppSettings settings, ILogger<LiveReadingsBridge> logger) : ILiveReadings, IAsyncDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(3);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<Subscription, byte>> _followers = new(StringComparer.Ordinal);
    private HubConnection? _hub;

    public async Task<IReadingSubscription?> FollowAsync(string tenantId, CancellationToken ct)
    {
        var tenant = tenantId.Trim().ToLowerInvariant();
        try
        {
            var hub = await ConnectedAsync(ct);
            var subscription = new Subscription(this, tenant);
            var streams = _followers.GetOrAdd(tenant, _ => new());
            streams[subscription] = 0;
            if (streams.Count == 1 && !await hub.InvokeAsync<bool>("FollowAccount", tenant, ct)) { await Release(subscription); return null; }
            return subscription;
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning("Live hub: an account's readings cannot be followed now ({Reason}); its stream carries the stored changes alone", e.GetBaseException().Message);
            return null;
        }
    }

    private async Task<HubConnection> ConnectedAsync(CancellationToken ct)
    {
        if (_hub is { State: HubConnectionState.Connected } ready) return ready;
        await _gate.WaitAsync(ct);
        try
        {
            if (_hub is null)
            {
                _hub = new HubConnectionBuilder()
                    .WithUrl($"{settings.LiveHubUrl.TrimEnd('/')}?clientType=server", o => o.Headers["X-Internal-Secret"] = settings.PlatformApiKey)
                    .WithAutomaticReconnect()
                    .Build();
                _hub.On<JsonElement>("ProgressRead", Route);
                // The hub forgets a connection's groups when it drops: every account still followed is followed again.
                _hub.Reconnected += async _ =>
                {
                    foreach (var tenant in _followers.Where(f => !f.Value.IsEmpty).Select(f => f.Key).ToList())
                        try { await _hub.InvokeAsync<bool>("FollowAccount", tenant); }
                        catch (Exception e) { logger.LogWarning("Live hub: an account could not be followed again ({Reason})", e.GetBaseException().Message); }
                };
            }
            if (_hub.State == HubConnectionState.Disconnected)
            {
                using var start = CancellationTokenSource.CreateLinkedTokenSource(ct);
                start.CancelAfter(Wait);
                await _hub.StartAsync(start.Token);
                logger.LogInformation("Live hub: the BaaS is connected as the studio's server client");
            }
            return _hub;
        }
        finally { _gate.Release(); }
    }

    private void Route(JsonElement reading)
    {
        if (!reading.TryGetProperty("tenantId", out var t) || t.GetString() is not { } tenant || !_followers.TryGetValue(tenant, out var streams)) return;
        var told = new ToldChange("ProgressRead", reading, Offset: null, At: DateTime.UtcNow);
        foreach (var stream in streams.Keys) stream.Writer.TryWrite(told);
    }

    private async Task Release(Subscription subscription)
    {
        if (!_followers.TryGetValue(subscription.Tenant, out var streams) || !streams.TryRemove(subscription, out _) || !streams.IsEmpty) return;
        try { if (_hub is { State: HubConnectionState.Connected } hub) await hub.InvokeAsync("UnfollowAccount", subscription.Tenant); }
        catch (Exception e) { logger.LogInformation("Live hub: an account could not be let go ({Reason}); the hub lets it go when this connection drops", e.GetBaseException().Message); }
    }

    public async ValueTask DisposeAsync()
    {
        if (_hub is not null) await _hub.DisposeAsync();
    }

    private sealed class Subscription(LiveReadingsBridge bridge, string tenant) : IReadingSubscription
    {
        private readonly Channel<ToldChange> _channel = Channel.CreateBounded<ToldChange>(new BoundedChannelOptions(64) { FullMode = BoundedChannelFullMode.DropOldest });
        public string Tenant { get; } = tenant;
        public ChannelWriter<ToldChange> Writer => _channel.Writer;
        public ChannelReader<ToldChange> Readings => _channel.Reader;

        public async ValueTask DisposeAsync()
        {
            _channel.Writer.TryComplete();
            await bridge.Release(this);
        }
    }
}
