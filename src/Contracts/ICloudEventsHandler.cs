using CloudEventData;

namespace Windlet.Contracts;

/// <summary>The one command-ingestion path: validation against the schema, the sender stamped, then the dispatch. Returns the correlation id.</summary>
public interface ICloudEventsHandler
{
    Task<string> Process(CloudEventRequest? request, bool validate = true, CommandSender? sender = null);
}

/// <summary>Where a validated command goes: the seam a queue per component fills in a real platform; the spike applies it to the in-memory platform.</summary>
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
