using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using Windlet.Contracts;
using Windlet.Contracts.Model;

namespace Windlet.Bus.RabbitMq;

/// <summary>
/// The jobs' logs on their own exchange (<see cref="AppSettings.LogsExchange"/>, fan-out, durable), one message per order, so
/// nothing that reads the readings sees their volume: telemetry, never an event. Each message is persistent, as a job's output
/// is not sent again once its node has dropped it; Windlet.Telemetry binds its queue to the exchange and keeps them.
/// </summary>
public sealed class RabbitMqLogsBus(AppSettings settings, ILogger<RabbitMqLogsBus> logger) : ILogsBus
{
    private static readonly ConcurrentDictionary<string, Lazy<Task<IConnection>>> Connections = new();

    public const string LogsType = "JobLogs";

    /// <summary>The message one order's logs are: its body and properties, as Windlet.Telemetry's LogsMessage reads them.</summary>
    public static (BasicProperties Properties, byte[] Body) Message(JobLogs logs)
    {
        var chunks = new JsonArray();
        foreach (var c in logs.Chunks)
            chunks.Add(new JsonObject
            {
                ["seq"] = c.Seq, ["stream"] = c.Stream, ["at"] = c.At.ToUniversalTime().ToString("O"), ["text"] = c.Text,
                ["droppedBytes"] = c.DroppedBytes, ["last"] = c.Last
            });
        var message = new JsonObject { ["tenantId"] = logs.TenantId, ["order"] = logs.Order, ["chunks"] = chunks };
        if (logs.TrainingDays is { } days) message["trainingDays"] = days;
        var body = JsonSerializer.SerializeToUtf8Bytes(message);
        return (new BasicProperties { Persistent = true, ContentType = "application/json", Type = LogsType }, body);
    }

    public async Task PublishAsync(JobLogs logs)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(settings.BUS_LINK))
                throw new InvalidOperationException("BUS_LINK is not set: no log can reach the telemetry.");
            var connection = await RabbitMqCommandBus.SharedAsync(Connections, settings.BUS_LINK,
                () => new ConnectionFactory { Uri = new Uri(settings.BUS_LINK), AutomaticRecoveryEnabled = true, ClientProvidedName = "windlet-api-logs" }.CreateConnectionAsync());
            await using var channel = await connection.CreateChannelAsync();
            await channel.ExchangeDeclareAsync(settings.LogsExchange, ExchangeType.Fanout, durable: true);
            var (properties, body) = Message(logs);
            await channel.BasicPublishAsync(settings.LogsExchange, string.Empty, mandatory: false, basicProperties: properties, body: body);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not publish order {Order}'s logs to '{Exchange}' on {Host}", logs.Order, settings.LogsExchange, RabbitMqCommandBus.HostOf(settings.BUS_LINK));
            throw;
        }
    }
}
