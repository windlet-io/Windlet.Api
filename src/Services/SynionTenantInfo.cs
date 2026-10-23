using Contracts;
using Finbuckle.MultiTenant.Abstractions;

namespace Services;

/// <summary>
/// One entry per COMPONENT (not per customer): the routing table from a CloudEvent's `source` to
/// the RabbitMQ queue that component consumes. Bound from
/// <c>Finbuckle:MultiTenant:Stores:ConfigurationStore</c>. Keep the IaC ConfigMap copy in sync.
/// </summary>
public class SynionTenantInfo : ITenantInfo
{
    public string? Id { get; set; }
    public string? Identifier { get; set; }
    public string? Name { get; set; }
    public string MessageBusLink { get; set; } = string.Empty;
    public string QueueName { get; set; } = string.Empty;
    public string QueueNamePrefix { get; set; } = string.Empty;
}

public class BusSettings(string link, string queueName, string name) : IBusSettings
{
    public string Link { get; } = link;
    public string QueueName { get; } = queueName;
    public string Name { get; } = name;
}
