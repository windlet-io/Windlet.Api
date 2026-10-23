using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using CloudEventData;
using Contracts;
using Finbuckle.MultiTenant.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using RabbitMQ.Client;

namespace Services;

public class MessageSenderFactory(
    ILogger<MessageSenderFactory> logger,
    ILogger<MessageSenderToRabbitMq> rabbitLogger,
    IMultiTenantStore<SynionTenantInfo> store) : IMessageSenderFactory
{
    private readonly IMessageSender _inMemorySender = new InMemoryMessageSender(NullLogger<InMemoryMessageSender>.Instance);

    public IMessageSender Build(CloudEventRequest request)
    {
        var env = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT");
        if (string.Equals(env, "Test", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(env, "Testing", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(env, "UnitTest", StringComparison.OrdinalIgnoreCase))
        {
            logger.LogDebug("Using InMemoryMessageSender for test environment");
            return _inMemorySender;
        }

        var source = request.Source?.ToString() ?? string.Empty;
        var tenant = store.GetByIdentifierAsync(source).Result ?? store.GetByIdentifierAsync("default").Result;
        if (tenant == null)
            throw new Exception("I can't find a configured tenant for this source or a default tenant");

        var queueName = tenant.QueueName;
        var prefix = !string.IsNullOrWhiteSpace(tenant.QueueNamePrefix) ? tenant.QueueNamePrefix : string.Empty;
        if (string.IsNullOrWhiteSpace(queueName))
            queueName = $"{prefix}{source}";
        return new MessageSenderToRabbitMq(new BusSettings(tenant.MessageBusLink, queueName, tenant.Identifier ?? source), rabbitLogger);
    }
}

public class MessageSenderToRabbitMq(IBusSettings busSettings, ILogger<MessageSenderToRabbitMq> logger) : IMessageSender
{
    // One shared connection per broker URI, established exactly once and reused for the whole process
    // lifetime — a connection-per-publish leak stalls the whole broker via its memory alarm. A connection
    // is multiplexed; only the lightweight channel is per-publish. AutomaticRecoveryEnabled lets the
    // shared connection survive transient broker blips.
    private static readonly ConcurrentDictionary<string, Lazy<Task<IConnection>>> Connections = new();

    private static Task<IConnection> GetSharedConnectionAsync(string link) =>
        Connections.GetOrAdd(link, l => new Lazy<Task<IConnection>>(() =>
            new ConnectionFactory { Uri = new Uri(l), AutomaticRecoveryEnabled = true }
                .CreateConnectionAsync())).Value;

    /// <summary>
    /// PERSISTENT (2026-10-14): a command waits in a durable queue until its component takes it, and a transient message does not
    /// outlive a broker restart. The RabbitMQ upgrade that day restarted the broker three times and the dead letters waiting in
    /// four queues were gone after the first: a command queued while its component rolls out would be lost the same way.
    /// </summary>
    public static BasicProperties Properties() => new() { Persistent = true, ContentType = "application/json" };

    /// <summary>The broker's address as a log may show it: scheme, host and port, never the user or the password in the link.</summary>
    public static string HostOf(string? link) =>
        Uri.TryCreate(link, UriKind.Absolute, out var uri) ? $"{uri.Scheme}://{uri.Host}{(uri.Port > 0 ? $":{uri.Port}" : "")}" : "(not a broker address)";

    public async Task SendAsync(CloudEventRequest request)
    {
        try
        {
            var client = await GetSharedConnectionAsync(busSettings.Link);
            await using var channel = await client.CreateChannelAsync();

            var queueName = busSettings.QueueName;
            var dlxExchange = $"dlx-{queueName}";
            var dlxQueue = $"{queueName}-dlq";

            await channel.ExchangeDeclareAsync(dlxExchange, ExchangeType.Direct, durable: true);
            await channel.QueueDeclareAsync(dlxQueue, durable: true, exclusive: false, autoDelete: false);
            await channel.QueueBindAsync(dlxQueue, dlxExchange, queueName);

            var args = new Dictionary<string, object?>
            {
                { "x-dead-letter-exchange", dlxExchange },
                { "x-dead-letter-routing-key", queueName }
            };
            await channel.QueueDeclareAsync(queueName, durable: true, exclusive: false, autoDelete: false, arguments: args);

            var body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(request));
            await channel.BasicPublishAsync("", queueName, mandatory: false, basicProperties: Properties(), body: body);

            logger.LogInformation("Published message to queue '{Queue}' with id '{Id}'", queueName, request.Id);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to send message to RabbitMQ. Host: '{Host}'", HostOf(busSettings.Link));
            throw;
        }
    }
}

public class InMemoryMessageSender(ILogger<InMemoryMessageSender> logger) : IMessageSender
{
    private static readonly ConcurrentQueue<CloudEventRequest> Requests = new();

    public Task SendAsync(CloudEventRequest request)
    {
        Requests.Enqueue(request);
        logger.LogInformation("CloudEventRequest received: {Id} {Type}", request.Id, request.Type);
        return Task.CompletedTask;
    }

    public static IReadOnlyCollection<CloudEventRequest> GetAllRequests() => Requests.ToArray();
}
