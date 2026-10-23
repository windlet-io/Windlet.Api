using CloudEventData;

namespace Contracts;

/// <summary>
/// The command ingestion seam: validates a CloudEvent against its schema, enforces usage caps,
/// stamps a CorrelationId when the payload has none, and publishes it to the owning component's
/// queue. Returns the effective correlation id — the command's outcome arrives later as events.
/// </summary>
public interface ICloudEventsHandler
{
    /// <param name="sender">Who sent it (Synion.Docs#98), written into the payload after validation; null = a system sender, the API's own.</param>
    Task<string> Process(CloudEventRequest request, bool validate = true, CommandSender? sender = null);
}
