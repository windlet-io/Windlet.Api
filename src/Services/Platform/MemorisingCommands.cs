using System.Text.Json.Nodes;
using CloudEventData;
using Microsoft.Extensions.Logging;
using Windlet.Contracts;
using Windlet.Contracts.Model;

namespace Windlet.Services.Platform;

/// <summary>
/// A workspace's memories (Windlet.Ui#277): remember and forget, routed as they are to Windlet.Memorising, which decides. The edge has held
/// them to their schema and to a workspace's route, and wrote the workspace as TenantId; only the schema's fields and who sent it go on.
/// </summary>
public sealed class MemorisingCommands(ICommandBus bus, AppSettings settings, ILogger<MemorisingCommands> logger) : IMessageSender
{
    public const string Source = "memorising";

    private static readonly Dictionary<string, string[]> Fields = new(StringComparer.OrdinalIgnoreCase)
    {
        ["remember"] = ["TenantId", "MemoryId", "Project", "Issue", "Change", "Kind", "Content", "Tags", "Supersedes"],
        ["forget"] = ["TenantId", "Issue", "MemoryId", "Reason"]
    };

    public static bool Takes(string? schema) => schema is not null && Fields.ContainsKey(schema);

    public async Task SendAsync(CloudEventRequest request)
    {
        var (schema, _) = BestEnvelopeNormalizer.ParseDataSchema(request.DataSchema?.ToString());
        if (!Takes(schema)) throw new InvalidPayloadException($"Windlet.Memorising takes no '{schema}'.");
        var data = request.Data as JsonObject ?? throw new InvalidPayloadException("The command carries no data.");
        var payload = new JsonObject();
        foreach (var field in Fields[schema!])
            if (data[field] is { } value) payload[field] = value.DeepClone();
        CommandSender.Carry(request.Data, payload);
        var command = new CloudEventRequest
        {
            Id = request.Id,
            Time = DateTime.UtcNow,
            Type = request.Type,
            Source = new Uri(Source, UriKind.Relative),
            DataContentType = "application/json",
            DataSchema = new Uri($"{schema!.ToLowerInvariant()}/1.0", UriKind.Relative),
            Data = payload
        };
        try
        {
            await bus.SendAsync(command, settings.MemorisingQueue);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "{Schema} could not be sent to Windlet.Memorising", schema);
            throw new PlatformUnavailableException("The platform could not take the command; try again in a moment.");
        }
    }
}
