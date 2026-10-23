using System.Text.Json.Serialization;

namespace Windlet.Contracts;

/// <summary>The BEST error envelope: <c>{ "error": { "code", "message", "details" } }</c>. Every refusal on the surface is one; details only when there are any.</summary>
public sealed record BestError(BestErrorBody Error)
{
    public static BestError From(string code, string message, object? details = null) => new(new BestErrorBody(code, message, details));
}

public sealed record BestErrorBody(
    string Code,
    string Message,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] object? Details);
