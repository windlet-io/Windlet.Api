using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Windlet.Contracts;
using Windlet.Contracts.Model;

namespace Windlet.Bus.RabbitMq;

/// <summary>
/// The readings exchange read back (<see cref="AppSettings.ReadingsExchange"/>): a queue of this host's own, named by the broker,
/// exclusive and deleted with its channel, bound to the fan-out, so every host reads every reading and none keeps one it did not
/// read. Telemetry: no acknowledgement, and a reader that falls behind loses the oldest, never the newest.
/// </summary>
public sealed class RabbitMqReadingsFeed(AppSettings settings) : IReadingsFeed
{
    private static readonly ConcurrentDictionary<string, Lazy<Task<IConnection>>> Connections = new();
    private const int Held = 1024;

    public bool IsOn => !string.IsNullOrWhiteSpace(settings.BUS_LINK);

    public async Task<IReadingsSubscription> OpenAsync(CancellationToken ct)
    {
        if (!IsOn) throw new InvalidOperationException("BUS_LINK is not set: no reading can be read back.");
        var connection = await RabbitMqCommandBus.SharedAsync(Connections, settings.BUS_LINK,
            () => new ConnectionFactory { Uri = new Uri(settings.BUS_LINK), AutomaticRecoveryEnabled = true, ClientProvidedName = "windlet-api-readings-feed" }.CreateConnectionAsync());
        var channel = await connection.CreateChannelAsync(cancellationToken: ct);
        try
        {
            await channel.ExchangeDeclareAsync(settings.ReadingsExchange, ExchangeType.Fanout, durable: true, cancellationToken: ct);
            var queue = await channel.QueueDeclareAsync(string.Empty, durable: false, exclusive: true, autoDelete: true, cancellationToken: ct);
            await channel.QueueBindAsync(queue.QueueName, settings.ReadingsExchange, string.Empty, cancellationToken: ct);
            var readings = Channel.CreateBounded<NodeReadings>(new BoundedChannelOptions(Held) { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest });
            var consumer = new AsyncEventingBasicConsumer(channel);
            consumer.ReceivedAsync += (_, delivery) =>
            {
                if (Read(delivery) is { } reading) readings.Writer.TryWrite(reading);
                return Task.CompletedTask;
            };
            // Interrupted: the read ends and its reader opens it again. A queue of its own never outlives its channel, so nothing is resumed.
            channel.ChannelShutdownAsync += (_, _) => { readings.Writer.TryComplete(); return Task.CompletedTask; };
            consumer.UnregisteredAsync += (_, _) => { readings.Writer.TryComplete(); return Task.CompletedTask; };
            consumer.ShutdownAsync += (_, _) => { readings.Writer.TryComplete(); return Task.CompletedTask; };
            await channel.BasicConsumeAsync(queue.QueueName, autoAck: true, consumer: consumer, cancellationToken: ct);
            return new Subscription(channel, readings);
        }
        catch
        {
            await channel.DisposeAsync();
            throw;
        }
    }

    /// <summary>A delivery as a node's readings, as <see cref="RabbitMqReadingsBus.Message"/> writes one; null for the edge's pulse or anything that does not read.</summary>
    public static NodeReadings? Read(BasicDeliverEventArgs delivery)
    {
        if (delivery.BasicProperties.Type != RabbitMqReadingsBus.ReadingsType) return null;
        try
        {
            if (JsonNode.Parse(delivery.Body.Span) is not JsonObject m) return null;
            string? Text(string name) => m[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
            long? Number(string name) => m[name] is JsonValue v && v.TryGetValue<long>(out var n) ? n : null;
            if (Text("tenantId") is not { } tenant || Text("nodeId") is not { } nodeId || Text("node") is not { } node) return null;
            DateTime? Instant(string name) => DateTime.TryParse(Text(name), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var at) ? at : null;
            if (Instant("receivedAt") is not { } received) return null;
            var devices = m["devices"] is JsonArray d ? (JsonArray)d.DeepClone() : [];
            return new NodeReadings(tenant, nodeId, node, Text("driver"), devices, received, Number("hostMemoryBytes"), Text("build"),
                Number("downloadBytesPerSecond"), Instant("downloadMeasuredAt"), Number("linkMbps"), Number("freeDiskBytes"), Number("imageBoundBytes"), m["draining"] is JsonValue drains && drains.TryGetValue<bool>(out var draining) && draining,
                m["contract"] is JsonValue c && c.TryGetValue<int>(out var contract) ? contract : null, m["held"] is JsonValue h && h.TryGetValue<bool>(out var held) && held, Text("failedBuild"),
                m["jobNetwork"] is JsonValue offers && offers.TryGetValue<bool>(out var jobNetwork) && jobNetwork,
                m["jobPort"] is JsonValue ports && ports.TryGetValue<bool>(out var jobPort) && jobPort,
                m["jobLand"] is JsonValue lands && lands.TryGetValue<bool>(out var jobLand) && jobLand,
                m["fetching"] is JsonArray fetching ? (JsonArray)fetching.DeepClone() : null, Number("imageRoomBytes"),
                m["settings"] is JsonObject settings ? (JsonObject)settings.DeepClone() : null,
                m["pulling"] is JsonArray pulling ? (JsonArray)pulling.DeepClone() : null,
                m["starting"] is JsonArray starting ? (JsonArray)starting.DeepClone() : null, Text("wantedBuild"));
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private sealed class Subscription(IChannel channel, Channel<NodeReadings> readings) : IReadingsSubscription
    {
        public ChannelReader<NodeReadings> Readings => readings.Reader;

        public async ValueTask DisposeAsync()
        {
            readings.Writer.TryComplete();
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
