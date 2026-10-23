using System.Text.Json;
using System.Threading.Channels;
using Contracts.Model;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Services;

namespace Api.Baas.Services;

/// <summary>
/// The events stream's adapter (Synion.Docs#100): reads the Synchroniser's change stream (RabbitMQ stream <c>synion-changes</c>), one
/// channel per open events stream on one connection per host, from the next change or from the offset after the agent's last.
/// The broker's stream filter sends the account's chunks only; every change is checked against the account again here (a filter
/// is approximate). A slow reader slows its own delivery (a prefetch of <see cref="Prefetch"/>), never anyone else's.
/// </summary>
public sealed class StreamEventFeed(AppSettings settings, ILogger<StreamEventFeed> logger) : IEventFeed, IAsyncDisposable
{
    /// <summary>The stream's name and shape, as its writer declares it (Synion.Synchroniser's Services/ChangeStream.cs).</summary>
    public const string Stream = "synion-changes";
    public const int Prefetch = 100;

    public static Dictionary<string, object?> Arguments() => new()
    {
        ["x-queue-type"] = "stream",
        ["x-max-age"] = "24h",
        ["x-max-length-bytes"] = 512L * 1024 * 1024,
        ["x-stream-max-segment-size-bytes"] = 16 * 1024 * 1024
    };

    private readonly SemaphoreSlim _connecting = new(1, 1);
    private IConnection? _connection;

    public bool IsOn => !string.IsNullOrWhiteSpace(settings.BusLink);

    public async Task<IEventSubscription> OpenAsync(string tenantId, long? after, CancellationToken ct)
    {
        var account = tenantId.Trim().ToLowerInvariant();
        var channel = await (await ConnectionAsync(ct)).CreateChannelAsync(cancellationToken: ct);
        try
        {
            await channel.QueueDeclareAsync(Stream, durable: true, exclusive: false, autoDelete: false, arguments: Arguments(), cancellationToken: ct);
            await channel.BasicQosAsync(0, Prefetch, false, ct);
            var changes = Channel.CreateBounded<ToldChange>(new BoundedChannelOptions(Prefetch) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
            var consumer = new AsyncEventingBasicConsumer(channel);
            consumer.ReceivedAsync += async (_, delivery) =>
            {
                try
                {
                    if (Read(delivery, account) is { } change) await changes.Writer.WriteAsync(change);
                    await channel.BasicAckAsync(delivery.DeliveryTag, multiple: false);
                }
                catch (ChannelClosedException)
                {
                    // The events stream closed while this change was on its way: nobody reads it any more.
                }
            };
            // Interrupted (the broker restarted, the connection dropped): the events stream ends, and the agent opens it again
            // from its last id. Never resumed here: a recovered consumer would start over from where this one was opened.
            channel.ChannelShutdownAsync += (_, _) => { changes.Writer.TryComplete(); return Task.CompletedTask; };
            // The broker cancelling the consumer (the stream deleted, a leader moved) leaves the channel open: it ends here too.
            consumer.UnregisteredAsync += (_, _) => { changes.Writer.TryComplete(); return Task.CompletedTask; };
            consumer.ShutdownAsync += (_, _) => { changes.Writer.TryComplete(); return Task.CompletedTask; };
            await channel.BasicConsumeAsync(Stream, autoAck: false, consumerTag: string.Empty, noLocal: false, exclusive: false,
                arguments: new Dictionary<string, object?>
                {
                    ["x-stream-offset"] = after is { } offset ? offset + 1 : "next",
                    ["x-stream-filter"] = account,
                    ["x-stream-match-unfiltered"] = false
                }, consumer: consumer, cancellationToken: ct);
            return new Subscription(channel, changes);
        }
        catch
        {
            await channel.DisposeAsync();
            throw;
        }
    }

    /// <summary>A delivery as a told change of this account, or null when it is another account's (or not a change at all).</summary>
    public static ToldChange? Read(BasicDeliverEventArgs delivery, string account)
    {
        try
        {
            using var json = JsonDocument.Parse(delivery.Body);
            var type = json.RootElement.TryGetProperty("type", out var t) ? t.GetString() : null;
            if (type is null || !json.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object) return null;
            var of = data.TryGetProperty("tenantId", out var tenant) ? tenant.GetString()?.Trim().ToLowerInvariant() : null;
            if (!string.Equals(of, account, StringComparison.Ordinal)) return null;
            long? offset = delivery.BasicProperties.Headers?.TryGetValue("x-stream-offset", out var o) == true && o is long n ? n : null;
            DateTime? at = delivery.BasicProperties.IsTimestampPresent() ? DateTimeOffset.FromUnixTimeSeconds(delivery.BasicProperties.Timestamp.UnixTime).UtcDateTime : null;
            return new ToldChange(type, data.Clone(), offset, at);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task<IConnection> ConnectionAsync(CancellationToken ct)
    {
        if (_connection is { IsOpen: true } open) return open;
        await _connecting.WaitAsync(ct);
        try
        {
            if (_connection is { IsOpen: true } again) return again;
            if (_connection is not null) await _connection.DisposeAsync();
            // Recovery off: an interrupted stream ends (its reader opens it again from its last id); the next open connects anew.
            _connection = await new ConnectionFactory { Uri = new Uri(settings.BusLink), AutomaticRecoveryEnabled = false, ClientProvidedName = "synion-baas-events" }
                .CreateConnectionAsync(ct);
            logger.LogInformation("Events stream: reading {Stream}", Stream);
            return _connection;
        }
        finally
        {
            _connecting.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_connection is not null) await _connection.DisposeAsync();
    }

    private sealed class Subscription(IChannel channel, Channel<ToldChange> changes) : IEventSubscription
    {
        public ChannelReader<ToldChange> Changes => changes.Reader;

        public async ValueTask DisposeAsync()
        {
            changes.Writer.TryComplete();
            try { await channel.CloseAsync(); } catch (Exception) { /* already gone with its connection */ }
            await channel.DisposeAsync();
        }
    }
}
