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
/// The key uses exchange read back (<see cref="AppSettings.KeyUsesExchange"/>, Windlet.Ui#164): a queue of this host's own, named by the
/// broker, exclusive and deleted with its channel, bound to the fan-out beside Windlet.Telemetry's, so every host reads every key's use.
/// Telemetry: no acknowledgement, and a reader that falls behind loses the oldest; what it loses Windlet.Telemetry still keeps.
/// </summary>
public sealed class RabbitMqKeyUsesFeed(AppSettings settings) : IKeyUsesFeed
{
    private static readonly ConcurrentDictionary<string, Lazy<Task<IConnection>>> Connections = new();

    /// <summary>The most uses held for a reader that falls behind: each key is told at most once a minute a host.</summary>
    private const int Held = 1024;

    public bool IsOn => !string.IsNullOrWhiteSpace(settings.BUS_LINK);

    public async Task<IKeyUsesSubscription> OpenAsync(CancellationToken ct)
    {
        if (!IsOn) throw new InvalidOperationException("BUS_LINK is not set: no key's use can be read back.");
        var connection = await RabbitMqCommandBus.SharedAsync(Connections, settings.BUS_LINK,
            () => new ConnectionFactory { Uri = new Uri(settings.BUS_LINK), AutomaticRecoveryEnabled = true, ClientProvidedName = "windlet-api-key-uses-feed" }.CreateConnectionAsync());
        var channel = await connection.CreateChannelAsync(cancellationToken: ct);
        try
        {
            await channel.ExchangeDeclareAsync(settings.KeyUsesExchange, ExchangeType.Fanout, durable: true, cancellationToken: ct);
            var queue = await channel.QueueDeclareAsync(string.Empty, durable: false, exclusive: true, autoDelete: true, cancellationToken: ct);
            await channel.QueueBindAsync(queue.QueueName, settings.KeyUsesExchange, string.Empty, cancellationToken: ct);
            var uses = Channel.CreateBounded<KeyUse>(new BoundedChannelOptions(Held) { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest });
            var consumer = new AsyncEventingBasicConsumer(channel);
            consumer.ReceivedAsync += (_, delivery) =>
            {
                if (delivery.BasicProperties.Type == RabbitMqKeyUseBus.KeyUseType && Read(delivery.Body.Span) is { } read) uses.Writer.TryWrite(read);
                return Task.CompletedTask;
            };
            channel.ChannelShutdownAsync += (_, _) => { uses.Writer.TryComplete(); return Task.CompletedTask; };
            consumer.UnregisteredAsync += (_, _) => { uses.Writer.TryComplete(); return Task.CompletedTask; };
            consumer.ShutdownAsync += (_, _) => { uses.Writer.TryComplete(); return Task.CompletedTask; };
            await channel.BasicConsumeAsync(queue.QueueName, autoAck: true, consumer: consumer, cancellationToken: ct);
            return new Subscription(channel, uses);
        }
        catch
        {
            await channel.DisposeAsync();
            throw;
        }
    }

    /// <summary>A message's body as one key's use, as <see cref="RabbitMqKeyUseBus.Message"/> writes it; null when it does not read.</summary>
    public static KeyUse? Read(ReadOnlySpan<byte> body)
    {
        try
        {
            if (JsonNode.Parse(body) is not JsonObject m) return null;
            static string? Text(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;
            if (Text(m["tenantId"]) is not { } tenant || Text(m["keyId"]) is not { } key) return null;
            if (!DateTime.TryParse(Text(m["usedAt"]), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at)) return null;
            return new KeyUse(tenant, key, at);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private sealed class Subscription(IChannel channel, Channel<KeyUse> uses) : IKeyUsesSubscription
    {
        public ChannelReader<KeyUse> Uses => uses.Reader;

        public async ValueTask DisposeAsync()
        {
            uses.Writer.TryComplete();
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
