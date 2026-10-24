using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using Windlet.Contracts;
using Windlet.Contracts.Model;

namespace Windlet.Bus.RabbitMq;

/// <summary>
/// A node's readings on the readings exchange (<see cref="AppSettings.ReadingsExchange"/>, fan-out, durable): telemetry, so each
/// message is transient and nothing waits for a consumer. Windlet.Telemetry binds its own queue to it. The body names the node and
/// carries its readings verbatim, with when the edge took them (the node's own clock is not the platform's).
/// </summary>
public sealed class RabbitMqReadingsBus(AppSettings settings, ILogger<RabbitMqReadingsBus> logger) : IReadingsBus
{
    private static readonly ConcurrentDictionary<string, Lazy<Task<IConnection>>> Connections = new();

    /// <summary>The message a reading is: its body and properties, as Windlet.Telemetry reads them.</summary>
    public static (BasicProperties Properties, byte[] Body) Message(NodeReadings readings)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(new JsonObject
        {
            ["tenantId"] = readings.TenantId,
            ["nodeId"] = readings.NodeId,
            ["node"] = readings.Node,
            ["driver"] = readings.Driver,
            ["devices"] = readings.Devices.DeepClone(),
            ["receivedAt"] = readings.ReceivedAt.ToUniversalTime().ToString("O")
        });
        return (new BasicProperties { Persistent = false, ContentType = "application/json", Type = "NodeReadings" }, body);
    }

    public async Task PublishAsync(NodeReadings readings)
    {
        if (string.IsNullOrWhiteSpace(settings.BUS_LINK))
            throw new InvalidOperationException("BUS_LINK is not set: no reading can reach the telemetry.");
        try
        {
            var connection = await RabbitMqCommandBus.SharedAsync(Connections, settings.BUS_LINK,
                () => new ConnectionFactory { Uri = new Uri(settings.BUS_LINK), AutomaticRecoveryEnabled = true, ClientProvidedName = "windlet-api-readings" }.CreateConnectionAsync());
            await using var channel = await connection.CreateChannelAsync();
            await channel.ExchangeDeclareAsync(settings.ReadingsExchange, ExchangeType.Fanout, durable: true);
            var (properties, body) = Message(readings);
            await channel.BasicPublishAsync(settings.ReadingsExchange, string.Empty, mandatory: false, basicProperties: properties, body: body);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not publish node {Node}'s readings to '{Exchange}' on {Host}", readings.NodeId, settings.ReadingsExchange, RabbitMqCommandBus.HostOf(settings.BUS_LINK));
            throw;
        }
    }
}
