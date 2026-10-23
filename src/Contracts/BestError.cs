using System.Text.Json.Serialization;

namespace Contracts;

/// <summary>
/// BEST standard error envelope — <c>{ "error": { "code": "...", "message": "...", "details": { } } }</c>.
/// Conforms to https://behavioralstate.io/v1/schemas/error.json and is the single error shape for EVERY
/// BEST HTTP endpoint (queries and commands alike) so a conformant client gets one predictable body.
/// <c>details</c> is optional and omitted when null.
/// </summary>
public record BestErrorDetail(
    [property: JsonPropertyName("code")]    string Code,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("details"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    object? Details = null);

public record BestError(
    [property: JsonPropertyName("error")] BestErrorDetail Error)
{
    public static BestError From(string code, string message, object? details = null) =>
        new(new BestErrorDetail(code, message, details));
}
