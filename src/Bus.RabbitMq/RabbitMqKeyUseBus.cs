using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using RabbitMQ.Client;
using Windlet.Contracts;
using Windlet.Contracts.Model;

namespace Windlet.Bus.RabbitMq;

/// <summary>
/// Agent keys' uses on their own exchange (<see cref="AppSettings.KeyUsesExchange"/>, fan-out, durable): telemetry, never an event.
/// Each message is not persistent, as a later use says more; Windlet.Telemetry binds its queue to the exchange and keeps them.
/// </summary>
public sealed class RabbitMqKeyUseBus(AppSettings settings) : IKeyUseBus
{
    private static readonly ConcurrentDictionary<string, Lazy<Task<IConnection>>> Connections = new();

    public const string KeyUseType = "KeyUsed";

    /// <summary>The message one use is, as Windlet.Telemetry's KeyUseMessage reads it.</summary>
    public static (BasicProperties Properties, byte[] Body) Message(string tenantId, string keyId, DateTime usedAt) =>
        (new BasicProperties { Persistent = false, ContentType = "application/json", Type = KeyUseType },
            JsonSerializer.SerializeToUtf8Bytes(new JsonObject { ["tenantId"] = tenantId, ["keyId"] = keyId, ["usedAt"] = usedAt.ToUniversalTime().ToString("O") }));

    public async Task PublishAsync(string tenantId, string keyId, DateTime usedAt)
    {
        if (string.IsNullOrWhiteSpace(settings.BUS_LINK))
            throw new InvalidOperationException("BUS_LINK is not set: no key's use can reach the telemetry.");
        var connection = await RabbitMqCommandBus.SharedAsync(Connections, settings.BUS_LINK,
            () => new ConnectionFactory { Uri = new Uri(settings.BUS_LINK), AutomaticRecoveryEnabled = true, ClientProvidedName = "windlet-api-key-uses" }.CreateConnectionAsync());
        await using var channel = await connection.CreateChannelAsync();
        await channel.ExchangeDeclareAsync(settings.KeyUsesExchange, ExchangeType.Fanout, durable: true);
        var (properties, body) = Message(tenantId, keyId, usedAt);
        await channel.BasicPublishAsync(settings.KeyUsesExchange, string.Empty, mandatory: false, basicProperties: properties, body: body);
    }
}
