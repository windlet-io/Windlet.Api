using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Windlet.Contracts;
using Windlet.Contracts.Model;

namespace Windlet.Bus.RabbitMq;

/// <summary>
/// The logs exchange read back (<see cref="AppSettings.LogsExchange"/>, Windlet.Ui#161): a queue of this host's own, named by the broker,
/// exclusive and deleted with its channel, bound to the fan-out beside Windlet.Telemetry's, so every host reads every order's logs and
/// none keeps one it did not read. Telemetry: no acknowledgement, and a reader that falls behind loses the oldest, never the newest;
/// what it loses Windlet.Telemetry still keeps.
/// </summary>
public sealed class RabbitMqLogsFeed(AppSettings settings) : ILogsFeed
{
    private static readonly ConcurrentDictionary<string, Lazy<Task<IConnection>>> Connections = new();

    /// <summary>The most messages held for a reader that falls behind: a message is one order's report, a few hundred KB at most.</summary>
    private const int Held = 128;

    public bool IsOn => !string.IsNullOrWhiteSpace(settings.BUS_LINK);

    public async Task<ILogsSubscription> OpenAsync(CancellationToken ct)
    {
        if (!IsOn) throw new InvalidOperationException("BUS_LINK is not set: no log can be read back.");
        var connection = await RabbitMqCommandBus.SharedAsync(Connections, settings.BUS_LINK,
            () => new ConnectionFactory { Uri = new Uri(settings.BUS_LINK), AutomaticRecoveryEnabled = true, ClientProvidedName = "windlet-api-logs-feed" }.CreateConnectionAsync());
        var channel = await connection.CreateChannelAsync(cancellationToken: ct);
        try
        {
            await channel.ExchangeDeclareAsync(settings.LogsExchange, ExchangeType.Fanout, durable: true, cancellationToken: ct);
            var queue = await channel.QueueDeclareAsync(string.Empty, durable: false, exclusive: true, autoDelete: true, cancellationToken: ct);
            await channel.QueueBindAsync(queue.QueueName, settings.LogsExchange, string.Empty, cancellationToken: ct);
            var logs = Channel.CreateBounded<JobLogs>(new BoundedChannelOptions(Held) { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest });
            var consumer = new AsyncEventingBasicConsumer(channel);
            consumer.ReceivedAsync += (_, delivery) =>
            {
                if (delivery.BasicProperties.Type == RabbitMqLogsBus.LogsType && Read(delivery.Body.Span) is { } read) logs.Writer.TryWrite(read);
                return Task.CompletedTask;
            };
            channel.ChannelShutdownAsync += (_, _) => { logs.Writer.TryComplete(); return Task.CompletedTask; };
            consumer.UnregisteredAsync += (_, _) => { logs.Writer.TryComplete(); return Task.CompletedTask; };
            consumer.ShutdownAsync += (_, _) => { logs.Writer.TryComplete(); return Task.CompletedTask; };
            await channel.BasicConsumeAsync(queue.QueueName, autoAck: true, consumer: consumer, cancellationToken: ct);
            return new Subscription(channel, logs);
        }
        catch
        {
            await channel.DisposeAsync();
            throw;
        }
    }

    /// <summary>A message's body as one order's logs, as <see cref="RabbitMqLogsBus.Message"/> writes it; null when it does not read, and a chunk that does not read left out.</summary>
    public static JobLogs? Read(ReadOnlySpan<byte> body)
    {
        try
        {
            if (JsonNode.Parse(body) is not JsonObject m) return null;
            static string? Text(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
            if (Text(m["tenantId"]) is not { } tenant || Text(m["order"]) is not { } order) return null;
            var chunks = new List<LogChunk>();
            foreach (var c in (m["chunks"] as JsonArray ?? []).OfType<JsonObject>())
            {
                if (c["seq"] is not JsonValue seq || !seq.TryGetValue<long>(out var n) || Text(c["stream"]) is not { } stream || Text(c["text"]) is not { } text) continue;
                if (!DateTime.TryParse(Text(c["at"]), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at)) continue;
                var dropped = c["droppedBytes"] is JsonValue d && d.TryGetValue<long>(out var bytes) ? bytes : 0;
                chunks.Add(new LogChunk(n, stream, at, text, dropped, c["last"] is JsonValue l && l.TryGetValue<bool>(out var last) && last));
            }
            return new JobLogs(tenant, order, chunks);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private sealed class Subscription(IChannel channel, Channel<JobLogs> logs) : ILogsSubscription
    {
        public ChannelReader<JobLogs> Logs => logs.Reader;

        public async ValueTask DisposeAsync()
        {
            logs.Writer.TryComplete();
            try
            {
                await channel.CloseAsync();
            }
            catch (Exception)
            {
                // Already closed with its connection.
            }
            await channel.DisposeAsync();
        }
    }
}
