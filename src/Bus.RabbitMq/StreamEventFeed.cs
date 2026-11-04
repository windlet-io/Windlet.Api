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

    /// <summary>How long a read of the newest events waits for one more once it has reached where the stream ended when it began: the rest of that chunk comes at once.</summary>
    public static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(400);
    /// <summary>The longest a read of the newest events reads before it says it could not reach the end.</summary>
    public static readonly TimeSpan Longest = TimeSpan.FromSeconds(30);
    /// <summary>How long a stream that says it holds nothing is given to show a message before it is taken as empty.</summary>
    public static readonly TimeSpan EmptyWithin = TimeSpan.FromSeconds(1);

    /// <summary>What a read of the newest events holds for a delivery of another account: only its place in the stream counts.</summary>
    private static readonly JsonObject Elsewhere = [];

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
        var account = Account(tenantId);
        var (channel, events, _) = await ConsumeAsync([account], after is { } offset ? offset + 1 : "next", delivery => Read(delivery, account), ct);
        return new Subscription(channel, events);
    }

    /// <summary>
    /// The account's newest events: the stream read from its first kept offset, filtered to the account, to where it ended when
    /// the read began; the last <paramref name="limit"/>, newest first. A filtered reader is told nothing of the chunks it skips, so
    /// silence does not say it reached the end: it also asks for the account of the stream's last message, whose chunk it is then
    /// sure to be sent, and that message's place says it is there.
    /// </summary>
    public async Task<IReadOnlyList<ToldEvent>> NewestAsync(string tenantId, int limit, CancellationToken ct, Func<JsonObject, bool>? where = null)
    {
        if (await EndAsync(ct) is not { } end) return [];
        var account = Account(tenantId);
        var (channel, events, _) = await ConsumeAsync([account, end.Account], "first", delivery => Read(delivery, account) ?? OfElsewhere(delivery), ct);
        try { return await ToTheEndAsync(events.Reader, end.Offset, limit, where, Quiet, Longest, ct); }
        finally { await CloseAsync(channel, events); }
    }

    /// <summary>
    /// What a read has been sent, to the place <paramref name="end"/> and for <paramref name="quiet"/> after it: the last
    /// <paramref name="limit"/> events it accepts, newest first. Stopped before that place by <paramref name="longest"/> or by the stream
    /// closing, it throws, since what it holds is then not all there is.
    /// </summary>
    public static async Task<IReadOnlyList<ToldEvent>> ToTheEndAsync(ChannelReader<ToldEvent> events, long end, int limit, Func<JsonObject, bool>? where, TimeSpan quiet, TimeSpan longest, CancellationToken ct)
    {
        var newest = new Queue<ToldEvent>();
        var reached = false;
        using var over = CancellationTokenSource.CreateLinkedTokenSource(ct);
        over.CancelAfter(longest);
        while (true)
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(over.Token);
            if (reached) wait.CancelAfter(quiet);
            ToldEvent told;
            try { told = await events.ReadAsync(wait.Token); }
            catch (Exception e) when (e is ChannelClosedException || (e is OperationCanceledException && !ct.IsCancellationRequested))
            {
                if (reached) break;
                throw new EventsNotReadException($"The stream was not read to its end within {longest.TotalSeconds:0} seconds, so what it holds for this account cannot be said: ask again in a moment.");
            }
            reached |= told.Id >= end;
            if (ReferenceEquals(told.Envelope, Elsewhere) || (where is not null && !where(told.Envelope))) continue;
            newest.Enqueue(told);
            if (newest.Count > limit) newest.Dequeue();
        }
        return newest.Reverse().ToList();
    }

    /// <summary>Where the stream ends now: the place of the first message of its last chunk and the account it is of; none when it holds no message.</summary>
    private async Task<(long Offset, string Account)?> EndAsync(CancellationToken ct)
    {
        var (channel, events, held) = await ConsumeAsync([], "last", delivery => OffsetOf(delivery) is { } offset && JsonNode.Parse(delivery.Body.Span) is JsonObject message ? new ToldEvent(offset, message) : null, ct);
        try
        {
            using var within = CancellationTokenSource.CreateLinkedTokenSource(ct);
            within.CancelAfter(held == 0 ? EmptyWithin : Longest);
            while (true)
            {
                ToldEvent told;
                try { told = await events.Reader.ReadAsync(within.Token); }
                catch (Exception e) when (e is ChannelClosedException || (e is OperationCanceledException && !ct.IsCancellationRequested))
                {
                    if (held == 0) return null;
                    throw new EventsNotReadException("The end of the stream could not be read, so what it holds for this account cannot be said: ask again in a moment.");
                }
                if (told.Envelope["tenantId"] is JsonValue t && t.TryGetValue<string>(out var tenant)) return (told.Id, Account(tenant));
            }
        }
        catch (JsonException)
        {
            throw new EventsNotReadException("The end of the stream could not be read, so what it holds for this account cannot be said: ask again in a moment.");
        }
        finally { await CloseAsync(channel, events); }
    }

    private static string Account(string tenantId) => tenantId.Trim().ToLowerInvariant();

    private static long? OffsetOf(BasicDeliverEventArgs delivery) =>
        delivery.BasicProperties.Headers?.TryGetValue("x-stream-offset", out var o) == true && o is long offset ? offset : null;

    private static ToldEvent? OfElsewhere(BasicDeliverEventArgs delivery) => OffsetOf(delivery) is { } offset ? new ToldEvent(offset, Elsewhere) : null;

    private static async Task CloseAsync(IChannel channel, Channel<ToldEvent> events)
    {
        events.Writer.TryComplete();
        try { await channel.CloseAsync(); } catch (Exception) { /* already gone with its connection */ }
        await channel.DisposeAsync();
    }

    private async Task<(IChannel Channel, Channel<ToldEvent> Events, uint Held)> ConsumeAsync(string[] accounts, object offset, Func<BasicDeliverEventArgs, ToldEvent?> read, CancellationToken ct)
    {
        var channel = await (await ConnectionAsync(ct)).CreateChannelAsync(cancellationToken: ct);
        try
        {
            var declared = await channel.QueueDeclareAsync(Stream, durable: true, exclusive: false, autoDelete: false, arguments: Arguments(), cancellationToken: ct);
            await channel.BasicQosAsync(0, Prefetch, false, ct);
            var events = Channel.CreateBounded<ToldEvent>(new BoundedChannelOptions(Prefetch) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
            var consumer = new AsyncEventingBasicConsumer(channel);
            consumer.ReceivedAsync += async (_, delivery) =>
            {
                try
                {
                    if (read(delivery) is { } told) await events.Writer.WriteAsync(told);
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
            var arguments = new Dictionary<string, object?> { ["x-stream-offset"] = offset };
            if (accounts.Length > 0)
            {
                arguments["x-stream-filter"] = accounts.Distinct().ToList<object>();
                arguments["x-stream-match-unfiltered"] = false;
            }
            await channel.BasicConsumeAsync(Stream, autoAck: false, consumerTag: string.Empty, noLocal: false, exclusive: false, arguments: arguments, consumer: consumer, cancellationToken: ct);
            return (channel, events, declared.MessageCount);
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
            if (OffsetOf(delivery) is not { } offset) return null;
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
