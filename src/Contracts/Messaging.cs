using CloudEventData;

namespace Contracts;

public interface IBusSettings
{
    string Link { get; }
    string QueueName { get; }
}

/// <summary>Contract to implement a message sender.</summary>
public interface IMessageSender
{
    Task SendAsync(CloudEventRequest request);
}

public interface IMessageSenderFactory
{
    IMessageSender Build(CloudEventRequest request);
}

public interface IIdGenerator
{
    string GenerateId(string prefix);
    string GenerateIdForForeignId(string foreignId);
}
