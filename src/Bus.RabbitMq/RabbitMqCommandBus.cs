using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using CloudEventData;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using Windlet.Contracts;
using Windlet.Contracts.Model;

namespace Windlet.Bus.RabbitMq;

/// <summary>
/// Windlet.Accounting's queue on RabbitMQ, as Sudio's Api.Baas sends to its components: one shared connection for the process
/// (a connection per publish stalls the broker), a channel per publish, the queue and its dead-letter exchange declared with the
/// arguments the component declares them with, and every message persistent, so a command sent while the component rolls out
/// waits for it.
/// </summary>
public sealed class RabbitMqCommandBus(AppSettings settings, ILogger<RabbitMqCommandBus> logger) : ICommandBus
{
    private static readonly ConcurrentDictionary<string, Lazy<Task<IConnection>>> Connections = new();

    private static Task<IConnection> SharedConnectionAsync(string link) =>
        Connections.GetOrAdd(link, l => new Lazy<Task<IConnection>>(() =>
            new ConnectionFactory { Uri = new Uri(l), AutomaticRecoveryEnabled = true }.CreateConnectionAsync())).Value;

    public static BasicProperties Properties() => new() { Persistent = true, ContentType = "application/json" };

    /// <summary>The broker's address as a log may show it: scheme, host and port, never the user or the password in the link.</summary>
    public static string HostOf(string? link) =>
        Uri.TryCreate(link, UriKind.Absolute, out var uri) ? $"{uri.Scheme}://{uri.Host}{(uri.Port > 0 ? $":{uri.Port}" : "")}" : "(not a broker address)";

    public async Task SendAsync(CloudEventRequest request)
    {
        if (string.IsNullOrWhiteSpace(settings.BUS_LINK))
            throw new InvalidOperationException("BUS_LINK is not set: no command can reach Windlet.Accounting.");
        var queue = settings.AccountingQueue;
        try
        {
            var connection = await SharedConnectionAsync(settings.BUS_LINK);
            await using var channel = await connection.CreateChannelAsync();

            var dlx = $"dlx-{queue}";
            var dlq = $"{queue}-dlq";
            await channel.ExchangeDeclareAsync(dlx, ExchangeType.Direct, durable: true);
            await channel.QueueDeclareAsync(dlq, durable: true, exclusive: false, autoDelete: false);
            await channel.QueueBindAsync(dlq, dlx, queue);
            await channel.QueueDeclareAsync(queue, durable: true, exclusive: false, autoDelete: false, arguments: new Dictionary<string, object?>
            {
                { "x-dead-letter-exchange", dlx },
                { "x-dead-letter-routing-key", queue }
            });

            var body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(request));
            await channel.BasicPublishAsync("", queue, mandatory: false, basicProperties: Properties(), body: body);
            logger.LogInformation("Sent {Schema} to '{Queue}' ({Id})", request.DataSchema, queue, request.Id);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not send {Schema} to '{Queue}' on {Host}", request.DataSchema, queue, HostOf(settings.BUS_LINK));
            throw;
        }
    }
}
