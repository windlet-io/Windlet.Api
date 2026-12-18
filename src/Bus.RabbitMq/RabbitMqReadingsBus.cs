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
/// message is transient and nothing waits for a consumer. Windlet.Telemetry and market-pm bind their own queues to it. The body
/// names the node and carries its readings verbatim, with when the edge took them (the node's own clock is not the platform's).
/// The edge's pulse goes on the same exchange, its type <see cref="PulseType"/>, so a reader tells it from a reading by its type.
/// </summary>
public sealed class RabbitMqReadingsBus(AppSettings settings, ILogger<RabbitMqReadingsBus> logger) : IReadingsBus
{
    private static readonly ConcurrentDictionary<string, Lazy<Task<IConnection>>> Connections = new();

    public const string ReadingsType = "NodeReadings";
    public const string PulseType = "EdgePulse";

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
            ["hostMemoryBytes"] = readings.HostMemoryBytes,
            ["build"] = readings.Build,
            ["downloadBytesPerSecond"] = readings.DownloadBytesPerSecond,
            ["downloadMeasuredAt"] = readings.DownloadMeasuredAt?.ToUniversalTime().ToString("O"),
            ["linkMbps"] = readings.LinkMbps,
            ["freeDiskBytes"] = readings.FreeDiskBytes,
            ["imageBoundBytes"] = readings.ImageBoundBytes,
            ["imageRoomBytes"] = readings.ImageRoomBytes,
            ["settings"] = readings.Settings?.DeepClone(),
            ["draining"] = readings.Draining,
            ["jobNetwork"] = readings.JobNetwork,
            ["jobPort"] = readings.JobPort,
            ["jobLand"] = readings.JobLand,
            ["fetching"] = readings.Fetching?.DeepClone(),
            ["pulling"] = readings.Pulling?.DeepClone(),
            ["starting"] = readings.Starting?.DeepClone(),
            ["wantedBuild"] = readings.WantedBuild,
            ["contract"] = readings.Contract,
            ["held"] = readings.Held,
            ["failedBuild"] = readings.FailedBuild,
            ["receivedAt"] = readings.ReceivedAt.ToUniversalTime().ToString("O")
        });
        return (new BasicProperties { Persistent = false, ContentType = "application/json", Type = ReadingsType }, body);
    }

    /// <summary>The message the edge's pulse is: when it was sent, typed so no reader takes it for a reading.</summary>
    public static (BasicProperties Properties, byte[] Body) PulseMessage(DateTime at) =>
        (new BasicProperties { Persistent = false, ContentType = "application/json", Type = PulseType },
            JsonSerializer.SerializeToUtf8Bytes(new JsonObject { ["pulseAt"] = at.ToUniversalTime().ToString("O") }));

    public async Task PublishAsync(NodeReadings readings)
    {
        try
        {
            await SendAsync(Message(readings));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not publish node {Node}'s readings to '{Exchange}' on {Host}", readings.NodeId, settings.ReadingsExchange, RabbitMqCommandBus.HostOf(settings.BUS_LINK));
            throw;
        }
    }

    /// <summary>The caller logs a failure: the pulse is sent on a timer, which says once that it stopped, not every time.</summary>
    public Task PublishPulseAsync(DateTime at) => SendAsync(PulseMessage(at));

    private async Task SendAsync((BasicProperties Properties, byte[] Body) message)
    {
        if (string.IsNullOrWhiteSpace(settings.BUS_LINK))
            throw new InvalidOperationException("BUS_LINK is not set: no reading can reach the telemetry.");
        var connection = await RabbitMqCommandBus.SharedAsync(Connections, settings.BUS_LINK,
            () => new ConnectionFactory { Uri = new Uri(settings.BUS_LINK), AutomaticRecoveryEnabled = true, ClientProvidedName = "windlet-api-readings" }.CreateConnectionAsync());
        await using var channel = await connection.CreateChannelAsync();
        await channel.ExchangeDeclareAsync(settings.ReadingsExchange, ExchangeType.Fanout, durable: true);
        await channel.BasicPublishAsync(settings.ReadingsExchange, string.Empty, mandatory: false, basicProperties: message.Properties, body: message.Body);
    }
}
