using System.Text.Json.Nodes;
using CloudEventData;
using Microsoft.Extensions.Logging;
using Windlet.Contracts;

namespace Windlet.Services;

/// <summary>
/// The one command-ingestion path every door shares. Validation lives HERE, not in controllers, so any caller of
/// <see cref="Process"/> is protected regardless of entry point.
/// </summary>
public class CloudEventsHandler(
    IIdGenerator idGenerator,
    IPayloadValidator payloadValidator,
    IMessageSenderFactory messageSenderFactory,
    ILogger<CloudEventsHandler> logger) : ICloudEventsHandler
{
    private const string IdField = "CorrelationId";
    private const string ForeignIdField = "ForeignId";

    public async Task<string> Process(CloudEventRequest? request, bool validate = true, CommandSender? sender = null)
    {
        if (request == null)
            throw new InvalidPayloadException($"{nameof(CloudEventRequest)} is null");
        if (request.Data is null)
            throw new InvalidPayloadException("Data must be set");
        if (request.DataContentType is not "application/json")
            throw new InvalidPayloadException("DataContentType must be: 'application/json'");
        if (string.IsNullOrWhiteSpace(request.Type))
            throw new InvalidPayloadException("Type must be set");

        JsonObject? jsonObject = request.Data switch
        {
            JsonObject obj => obj,
            string str => JsonNode.Parse(str) as JsonObject,
            _ => JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(request.Data)) as JsonObject
        };
        if (jsonObject == null)
            throw new InvalidPayloadException("I can't deserialize the payload");

        if (validate)
        {
            request.Data = jsonObject;
            if (!IsValid(request, out var err))
                throw new InvalidPayloadException(!string.IsNullOrWhiteSpace(err) ? err : "invalid payload");
        }

        // Who sent it: AFTER validation, ALWAYS, overwriting. No schema declares it, so a caller's own is refused above.
        var who = sender ?? CommandSender.OfSystem("api");
        jsonObject[CommandSender.IdField] = who.Id;
        jsonObject[CommandSender.KindField] = who.Kind;
        jsonObject.Remove(CommandSender.KeyField);
        jsonObject.Remove(CommandSender.KeyLabelField);
        if (who is { Kind: CommandSender.Agent, Key: { } key, KeyLabel: { } label })
        {
            jsonObject[CommandSender.KeyField] = key;
            jsonObject[CommandSender.KeyLabelField] = label;
        }
        request.Data = jsonObject;

        var result = EnsureCorrelationId(request, jsonObject, request.Id);
        using var logScope = logger.BeginScope("{windlet.correlationId} {windlet.commandType}", result, request.Type);

        await messageSenderFactory.Build(request).SendAsync(request);

        return result;
    }

    private bool IsValid(CloudEventRequest request, out string error)
    {
        error = string.Empty;
        var dataSchema = request.DataSchema?.ToString();
        if (!string.IsNullOrWhiteSpace(dataSchema) && request.DataSchema!.IsWellFormedOriginalString())
        {
            var validationResult = payloadValidator.Validate(dataSchema, request.Data!.ToString()!);
            if (!validationResult.IsValid)
            {
                error = string.Join(',', validationResult.ErrorMessages);
                return false;
            }
            logger.LogInformation("Request received with valid schema (id:{Id};source:{Source};type:{Type};dataSchema:{DataSchema})",
                request.Id, request.Source, request.Type, request.DataSchema);
        }
        else
        {
            logger.LogInformation("Request received without schema (id:{Id};source:{Source};type:{Type})",
                request.Id, request.Source, request.Type);
        }
        return true;
    }

    /// <summary>
    /// The payload's CorrelationId is the aggregate's key and the value events carry. A command without one gets a generated
    /// id (deterministic from ForeignId when present) so every command correlates to something.
    /// </summary>
    private string EnsureCorrelationId(CloudEventRequest request, JsonObject data, string result)
    {
        string? foreignId = null;
        foreach (var property in data)
        {
            if (property.Key.Equals(IdField, StringComparison.OrdinalIgnoreCase))
                return property.Value?.ToString() ?? result;
            if (property.Key.Equals(ForeignIdField, StringComparison.OrdinalIgnoreCase))
                foreignId = property.Value?.ToString();
        }

        var id = foreignId is null
            ? idGenerator.GenerateId(string.Empty)
            : idGenerator.GenerateIdForForeignId(foreignId);

        data.Add(IdField, id);
        request.Data = data;
        return id;
    }
}

public class InvalidPayloadException : Exception
{
    public int StatusCode { get; } = (int)System.Net.HttpStatusCode.BadRequest;
    public object? Details { get; }

    public InvalidPayloadException(string message, object? details = null) : base(message)
    {
        Details = details;
    }
}

public class CommandRefusedException(string code, string message, object? details = null, int statusCode = 400) : Exception(message)
{
    public string Code { get; } = code;
    public int StatusCode { get; } = statusCode;
    public object? Details { get; } = details;
}
