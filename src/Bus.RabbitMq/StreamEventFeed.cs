using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Windlet.Contracts;
using Windlet.Contracts.Model;

namespace Windlet.Bus.RabbitMq;

/// <summary>
/// The events stream's adapter (behavioralstate/spec#124, as Sudio's): reads Windlet.Synchroniser's change stream (RabbitMQ
/// stream <c>windlet-changes</c>), one channel per open events stream on one connection per host, from the next event or from
/// the offset after the reader's last. The broker's stream filter sends the account's chunks only; every event is checked
/// against the account again here (a filter is approximate). An event's id is its offset in the stream. A slow reader slows
/// its own delivery (a prefetch of <see cref="Prefetch"/>), never anyone else's.
/// </summary>
public sealed class StreamEventFeed(AppSettings settings, ILogger<StreamEventFeed> logger) : IEventFeed, IAsyncDisposable
{
    /// <summary>The stream's name and shape, as its writer declares it (Windlet.Synchroniser's Services/ChangeStream.cs).</summary>
    public const string Stream = "windlet-changes";
    public const int Prefetch = 100;

    /// <summary>How long a read of the newest events waits for one more before it takes what it read as all the stream holds.</summary>
    public static TimeSpan Quiet { get; set; } = TimeSpan.FromMilliseconds(400);
    /// <summary>The longest a read of the newest events reads, however much the stream holds.</summary>
    public static TimeSpan Longest { get; set; } = TimeSpan.FromSeconds(5);

    public static Dictionary<string, object?> Arguments() => new()
    {
        ["x-queue-type"] = "stream",
        ["x-max-age"] = "24h",
        ["x-max-length-bytes"] = 512L * 1024 * 1024,
        ["x-stream-max-segment-size-bytes"] = 16 * 1024 * 1024
    };

    private readonly SemaphoreSlim _connecting = new(1, 1);
    private IConnection? _connection;

    public bool IsOn => !string.IsNullOrWhiteSpace(settings.BUS_LINK);

    public async Task<IEventSubscription> OpenAsync(string tenantId, long? after, CancellationToken ct)
    {
        var (channel, events) = await ConsumeAsync(tenantId, after is { } offset ? offset + 1 : "next", ct);
        return new Subscription(channel, events);
    }

    /// <summary>
    /// The account's newest events: the stream read from its first kept offset, filtered to the account, until it has been quiet
    /// for <see cref="Quiet"/> (all it holds is read) or <see cref="Longest"/> has passed; the last <paramref name="limit"/>, newest first.
    /// </summary>
    public async Task<IReadOnlyList<ToldEvent>> NewestAsync(string tenantId, int limit, CancellationToken ct, Func<JsonObject, bool>? where = null)
    {
        var (channel, events) = await ConsumeAsync(tenantId, "first", ct);
        var newest = new Queue<ToldEvent>();
        try
        {
            using var longest = CancellationTokenSource.CreateLinkedTokenSource(ct);
            longest.CancelAfter(Longest);
            while (true)
            {
                using var quiet = CancellationTokenSource.CreateLinkedTokenSource(longest.Token);
                quiet.CancelAfter(Quiet);
                ToldEvent told;
                try { told = await events.Reader.ReadAsync(quiet.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { break; }
                catch (ChannelClosedException) { break; }
                if (where is not null && !where(told.Envelope)) continue;
                newest.Enqueue(told);
                if (newest.Count > limit) newest.Dequeue();
            }
        }
        finally
        {
            events.Writer.TryComplete();
            try { await channel.CloseAsync(); } catch (Exception) { /* already gone with its connection */ }
            await channel.DisposeAsync();
        }
        return newest.Reverse().ToList();
    }

    private async Task<(IChannel Channel, Channel<ToldEvent> Events)> ConsumeAsync(string tenantId, object offset, CancellationToken ct)
    {
        var account = tenantId.Trim().ToLowerInvariant();
        var channel = await (await ConnectionAsync(ct)).CreateChannelAsync(cancellationToken: ct);
        try
        {
            await channel.QueueDeclareAsync(Stream, durable: true, exclusive: false, autoDelete: false, arguments: Arguments(), cancellationToken: ct);
            await channel.BasicQosAsync(0, Prefetch, false, ct);
            var events = Channel.CreateBounded<ToldEvent>(new BoundedChannelOptions(Prefetch) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
            var consumer = new AsyncEventingBasicConsumer(channel);
            consumer.ReceivedAsync += async (_, delivery) =>
            {
                try
                {
                    if (Read(delivery, account) is { } told) await events.Writer.WriteAsync(told);
                    await channel.BasicAckAsync(delivery.DeliveryTag, multiple: false);
                }
                catch (ChannelClosedException)
                {
                    // The events stream closed while this event was on its way: nobody reads it any more.
                }
                catch (Exception) when (!channel.IsOpen)
                {
                    // The channel closed under the delivery.
                }
            };
            // Interrupted (the broker restarted, the connection dropped): the events stream ends, and the reader opens it again
            // from its last id. Never resumed here: a recovered consumer would start over from where this one was opened.
            channel.ChannelShutdownAsync += (_, _) => { events.Writer.TryComplete(); return Task.CompletedTask; };
            consumer.UnregisteredAsync += (_, _) => { events.Writer.TryComplete(); return Task.CompletedTask; };
            consumer.ShutdownAsync += (_, _) => { events.Writer.TryComplete(); return Task.CompletedTask; };
            await channel.BasicConsumeAsync(Stream, autoAck: false, consumerTag: string.Empty, noLocal: false, exclusive: false,
                arguments: new Dictionary<string, object?>
                {
                    ["x-stream-offset"] = offset,
                    ["x-stream-filter"] = account,
                    ["x-stream-match-unfiltered"] = false
                }, consumer: consumer, cancellationToken: ct);
            return (channel, events);
        }
        catch
        {
            await channel.DisposeAsync();
            throw;
        }
    }

    /// <summary>A delivery as an event of this account, its id the stream's offset; null when it is another account's (or not an event at all).</summary>
    public static ToldEvent? Read(BasicDeliverEventArgs delivery, string account)
    {
        try
        {
            if (delivery.BasicProperties.Headers?.TryGetValue("x-stream-offset", out var o) != true || o is not long offset) return null;
            if (JsonNode.Parse(delivery.Body.Span) is not JsonObject message) return null;
            var of = message["tenantId"] is JsonValue t && t.TryGetValue<string>(out var tenant) ? tenant.Trim().ToLowerInvariant() : null;
            if (!string.Equals(of, account, StringComparison.Ordinal) || message["event"] is not JsonObject envelope) return null;
            envelope = (JsonObject)envelope.DeepClone();
            envelope["id"] = offset.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return new ToldEvent(offset, envelope);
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
            _connection = await new ConnectionFactory { Uri = new Uri(settings.BUS_LINK), AutomaticRecoveryEnabled = false, ClientProvidedName = "windlet-api-events" }
                .CreateConnectionAsync(ct);
            logger.LogInformation("Events stream: reading {Stream} on {Host}", Stream, RabbitMqCommandBus.HostOf(settings.BUS_LINK));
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

    private sealed class Subscription(IChannel channel, Channel<ToldEvent> events) : IEventSubscription
    {
        public ChannelReader<ToldEvent> Events => events.Reader;

        public async ValueTask DisposeAsync()
        {
            events.Writer.TryComplete();
            try { await channel.CloseAsync(); } catch (Exception) { /* already gone with its connection */ }
            await channel.DisposeAsync();
        }
    }
}
