using CloudEventData;
using Microsoft.Extensions.Logging;
using Windlet.Contracts;

namespace Windlet.Services;

public sealed record NormalizedEnvelope(string? SchemaName, string? Version);

public interface IBestEnvelopeNormalizer
{
    NormalizedEnvelope Normalize(CloudEventRequest request);
}

/// <summary>
/// The BEST edge anti-corruption layer. A conformant envelope carries an absolute catalogue URI in dataschema and the
/// caller's own identity in source; the internal dialect expects the relative "name/version" dataschema and the canonical
/// component in source, read off the schema file's <c>x-source</c>. Callers never set routing, and never the command either:
/// the type is the schema's own (its title), so the command handled is always the one whose scope was checked.
/// </summary>
public class BestEnvelopeNormalizer(ISchemaProvider schemaProvider, ILogger<BestEnvelopeNormalizer> logger) : IBestEnvelopeNormalizer
{
    private readonly Lazy<Dictionary<string, SchemaInfo>> _schemasByName = new(() =>
        schemaProvider.GetAvailableSchemas().ToDictionary(s => s.Name, s => s, StringComparer.OrdinalIgnoreCase));

    public NormalizedEnvelope Normalize(CloudEventRequest request)
    {
        var (schemaName, version) = ParseDataSchema(request.DataSchema?.ToString());
        if (schemaName == null)
            return new NormalizedEnvelope(null, null);

        if (!_schemasByName.Value.TryGetValue(schemaName, out var info))
            return new NormalizedEnvelope(schemaName, version);

        var canonicalDataSchema = version == null ? schemaName : $"{schemaName}/{version}";
        if (!string.Equals(request.DataSchema?.ToString(), canonicalDataSchema, StringComparison.Ordinal))
        {
            logger.LogInformation("BEST envelope normalized: dataschema '{Original}' -> '{Canonical}'", request.DataSchema, canonicalDataSchema);
            request.DataSchema = new Uri(canonicalDataSchema, UriKind.RelativeOrAbsolute);
        }

        if (info.Source != null && !string.Equals(request.Source?.ToString(), info.Source, StringComparison.Ordinal))
        {
            logger.LogInformation("BEST envelope normalized: source '{Original}' -> '{Canonical}' for schema '{Schema}'", request.Source, info.Source, schemaName);
            request.Source = new Uri(info.Source, UriKind.RelativeOrAbsolute);
        }

        // The type picks the handler: a tenant-scope dataschema must not carry another command's type past the scope gate.
        if (info.Title is { Length: > 0 } title && !string.Equals(request.Type, title, StringComparison.Ordinal))
        {
            logger.LogWarning("BEST envelope normalized: type '{Original}' -> '{Canonical}' for schema '{Schema}'", request.Type, title, schemaName);
            request.Type = title;
        }

        // An envelope without a time must not travel as the default (year-1) timestamp, and a caller's clock is hostile input
        // where a window is measured from it: the platform's clock stamps every command.
        if (request.Time == default || info.IsPublic)
            request.Time = DateTime.UtcNow;

        return new NormalizedEnvelope(schemaName, version);
    }

    /// <summary>The schema name is the second-to-last path segment: "run-job/1.0" and "https://host/api/best/tenants/x/commands/run-job/1.0" both resolve.</summary>
    public static (string? name, string? version) ParseDataSchema(string? dataSchema)
    {
        if (string.IsNullOrWhiteSpace(dataSchema))
            return (null, null);
        var segments = dataSchema.Trim().TrimEnd('/').Split('/');
        return segments.Length >= 2 ? (segments[^2], segments[^1]) : (segments[0], null);
    }
}
