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
/// The platform logs exchange read back (<see cref="AppSettings.PlatformLogsExchange"/>, Windlet.Ui#161): the log collector publishes a copy of
/// every line it sends the log store there, as OTLP JSON under <see cref="AppSettings.PlatformLogsRoutingKey"/>, to a direct exchange
/// this host declares; a queue of this host's own, named by the broker, exclusive and deleted with its channel, is bound to it, so every
/// host reads every line and none keeps one it did not read. Telemetry: no acknowledgement, and a reader that falls behind loses the
/// oldest, never the newest; what it loses the log store still keeps.
/// </summary>
public sealed class RabbitMqPlatformLogsFeed(AppSettings settings) : IPlatformLogsFeed
{
    private static readonly ConcurrentDictionary<string, Lazy<Task<IConnection>>> Connections = new();

    /// <summary>The most messages held for a reader that falls behind: a message is one export of the collector, a few hundred lines at most.</summary>
    private const int Held = 128;

    public bool IsOn => !string.IsNullOrWhiteSpace(settings.BUS_LINK) && !string.IsNullOrWhiteSpace(settings.PlatformLogsExchange);

    public async Task<IPlatformLogsSubscription> OpenAsync(CancellationToken ct)
    {
        if (!IsOn) throw new InvalidOperationException("BUS_LINK or PlatformLogsExchange is not set: no platform log line can be read back.");
        var connection = await RabbitMqCommandBus.SharedAsync(Connections, settings.BUS_LINK,
            () => new ConnectionFactory { Uri = new Uri(settings.BUS_LINK), AutomaticRecoveryEnabled = true, ClientProvidedName = "windlet-api-platform-logs-feed" }.CreateConnectionAsync());
        var channel = await connection.CreateChannelAsync(cancellationToken: ct);
        try
        {
            // The collector declares nothing: the exchange is this host's to make, and stays when no host reads it.
            await channel.ExchangeDeclareAsync(settings.PlatformLogsExchange, ExchangeType.Direct, durable: true, cancellationToken: ct);
            var queue = await channel.QueueDeclareAsync(string.Empty, durable: false, exclusive: true, autoDelete: true, cancellationToken: ct);
            await channel.QueueBindAsync(queue.QueueName, settings.PlatformLogsExchange, settings.PlatformLogsRoutingKey, cancellationToken: ct);
            var lines = Channel.CreateBounded<IReadOnlyList<LogLine>>(new BoundedChannelOptions(Held) { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest });
            var consumer = new AsyncEventingBasicConsumer(channel);
            consumer.ReceivedAsync += (_, delivery) =>
            {
                if (Read(delivery.Body.Span) is { Count: > 0 } read) lines.Writer.TryWrite(read);
                return Task.CompletedTask;
            };
            channel.ChannelShutdownAsync += (_, _) => { lines.Writer.TryComplete(); return Task.CompletedTask; };
            consumer.UnregisteredAsync += (_, _) => { lines.Writer.TryComplete(); return Task.CompletedTask; };
            consumer.ShutdownAsync += (_, _) => { lines.Writer.TryComplete(); return Task.CompletedTask; };
            await channel.BasicConsumeAsync(queue.QueueName, autoAck: true, consumer: consumer, cancellationToken: ct);
            return new Subscription(channel, lines);
        }
        catch
        {
            await channel.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// An OTLP JSON export of logs as the lines list-log-lines reads from the log store, each named as the store's ECS mapping names it:
    /// the service and the pod, node and image from the resource, the level from the severity, the message from the body, the correlation
    /// id and command type from the attributes a host's log scope gives, the error from the exception's attributes, the logger as the
    /// collector set it or the scope's name. A record with no time or no service is left out; a body that does not read is no line.
    /// </summary>
    public static IReadOnlyList<LogLine> Read(ReadOnlySpan<byte> body)
    {
        try
        {
            if (JsonNode.Parse(body) is not JsonObject export) return [];
            var read = new List<LogLine>();
            foreach (var resourceLogs in (export["resourceLogs"] as JsonArray ?? []).OfType<JsonObject>())
            {
                var resource = Attributes(resourceLogs["resource"]?["attributes"]);
                if (Text(resource, "service.name") is not { } service) continue;
                var image = Text(resource, "container.image.name") is { } name
                    ? Text(resource, "container.image.tags") is { } tag ? $"{name}:{tag}" : name
                    : null;
                foreach (var scopeLogs in (resourceLogs["scopeLogs"] as JsonArray ?? []).OfType<JsonObject>())
                {
                    var scope = scopeLogs["scope"]?["name"] is JsonValue s && s.TryGetValue<string>(out var scopeName) && scopeName.Length > 0 ? scopeName : null;
                    foreach (var record in (scopeLogs["logRecords"] as JsonArray ?? []).OfType<JsonObject>())
                    {
                        if (At(record) is not { } at) continue;
                        var attributes = Attributes(record["attributes"]);
                        read.Add(new LogLine(
                            at,
                            service,
                            Level(record),
                            Text(attributes, "windlet.correlationId"),
                            Text(attributes, "windlet.commandType"),
                            AnyText(record["body"]) ?? string.Empty,
                            Text(attributes, "exception.type") ?? Text(attributes, "error.type"),
                            Text(attributes, "exception.message") ?? Text(attributes, "error.message"),
                            Text(attributes, "error.stack_trace") ?? Text(attributes, "exception.stacktrace"),
                            Text(attributes, "log.logger") ?? scope,
                            Text(resource, "k8s.pod.name"),
                            Text(resource, "k8s.node.name"),
                            image));
                    }
                }
            }
            return read;
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or InvalidOperationException)
        {
            // Not JSON, or JSON whose parts are not the kinds OTLP gives them (an object where an array is, and so on).
            return [];
        }
    }

    private static DateTime? At(JsonObject record)
    {
        foreach (var field in new[] { "timeUnixNano", "observedTimeUnixNano" })
            if (record[field] is JsonValue v && (v.TryGetValue<string>(out var text) ? long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var nanos) : v.TryGetValue(out nanos)) && nanos > 0)
                return DateTime.UnixEpoch.AddTicks(nanos / 100);
        return null;
    }

    /// <summary>The level as a host names it (Information, Warning, Error, Critical), else from the severity's number.</summary>
    private static string Level(JsonObject record)
    {
        if (record["severityText"] is JsonValue t && t.TryGetValue<string>(out var text) && text.Length > 0) return text;
        var number = record["severityNumber"] is JsonValue n && n.TryGetValue<int>(out var severity) ? severity : 0;
        return number switch { >= 21 => "Critical", >= 17 => "Error", >= 13 => "Warning", >= 9 => "Information", >= 5 => "Debug", > 0 => "Trace", _ => "unknown" };
    }

    private static Dictionary<string, JsonNode?> Attributes(JsonNode? list)
    {
        var attributes = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        foreach (var a in (list as JsonArray ?? []).OfType<JsonObject>())
            if (a["key"] is JsonValue k && k.TryGetValue<string>(out var key)) attributes[key] = a["value"];
        return attributes;
    }

    private static string? Text(Dictionary<string, JsonNode?> attributes, string key) => attributes.TryGetValue(key, out var value) ? AnyText(value) : null;

    /// <summary>An OTLP any-value as text: a string as it is, a number or a bool as written, an array's first value (an image's tags).</summary>
    private static string? AnyText(JsonNode? value)
    {
        if (value is not JsonObject any) return null;
        if (any["stringValue"] is JsonValue s && s.TryGetValue<string>(out var text)) return text;
        foreach (var field in new[] { "intValue", "doubleValue", "boolValue" })
            if (any[field] is JsonValue v) return v.ToJsonString().Trim('"');
        if (any["arrayValue"]?["values"] is JsonArray values && values.Count > 0) return AnyText(values[0]);
        return null;
    }

    private sealed class Subscription(IChannel channel, Channel<IReadOnlyList<LogLine>> lines) : IPlatformLogsSubscription
    {
        public ChannelReader<IReadOnlyList<LogLine>> Lines => lines.Reader;

        public async ValueTask DisposeAsync()
        {
            lines.Writer.TryComplete();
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
