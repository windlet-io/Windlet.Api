using CloudEventData;
using Contracts;
using Contracts.Model;
using Microsoft.Extensions.Logging;

namespace Services;

/// <summary>
/// The BEST edge anti-corruption layer. A conformant envelope carries an absolute catalogue URI in
/// dataschema and the caller's own identity in source; the internal dialect (queues, mappers,
/// projections) expects the relative "name/version" dataschema and the canonical component
/// identifier in source. The canonical source per command lives in the schema file's "x-source"
/// field — the single authoritative copy of the command→component fact. Callers never set routing, and never the command
/// either: the type is the schema's own (its title), so the command handled is always the one whose scope was checked
/// (2026-10-06, Synion.Docs#73, Copilot's review of Synion.Api#52).
/// </summary>
public class BestEnvelopeNormalizer(ISchemaProvider schemaProvider, ILogger<BestEnvelopeNormalizer> logger)
    : IBestEnvelopeNormalizer
{
    private readonly Lazy<Dictionary<string, SchemaInfo>> _schemasByName = new(() =>
        schemaProvider.GetAvailableSchemas()
            .ToDictionary(s => s.Name, s => s, StringComparer.OrdinalIgnoreCase));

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
            logger.LogInformation("BEST envelope normalized: dataschema '{Original}' -> '{Canonical}'",
                request.DataSchema, canonicalDataSchema);
            request.DataSchema = new Uri(canonicalDataSchema, UriKind.RelativeOrAbsolute);
        }

        if (info.Source != null &&
            !string.Equals(request.Source?.ToString(), info.Source, StringComparison.Ordinal))
        {
            logger.LogInformation("BEST envelope normalized: source '{Original}' -> '{Canonical}' for schema '{Schema}'",
                request.Source, info.Source, schemaName);
            request.Source = new Uri(info.Source, UriKind.RelativeOrAbsolute);
        }

        // The type picks the handler: a tenant-scope dataschema must not carry a platform command's type past the scope gate.
        if (info.Title is { Length: > 0 } title && !string.Equals(request.Type, title, StringComparison.Ordinal))
        {
            logger.LogWarning("BEST envelope normalized: type '{Original}' -> '{Canonical}' for schema '{Schema}'", request.Type, title, schemaName);
            request.Type = title;
        }

        // `time` becomes the command's `$applies` downstream. An envelope without one must not travel
        // as the default (year-1) timestamp; and on the PUBLIC surface the caller is anonymous, so its
        // clock is hostile input — a registration's window is measured from the platform's clock only.
        if (request.Time == default || info.IsPublic)
        {
            if (info.IsPublic && request.Time != default)
                logger.LogInformation("BEST envelope normalized: caller time replaced by server time for public schema '{Schema}'", schemaName);
            request.Time = DateTime.UtcNow;
        }

        return new NormalizedEnvelope(schemaName, version);
    }

    /// <summary>The schema name is the second-to-last path segment: "start-project/1.0" and
    /// "https://host/api/best/tenants/x/commands/start-project/1.0" both resolve.</summary>
    public static (string? name, string? version) ParseDataSchema(string? dataSchema)
    {
        if (string.IsNullOrWhiteSpace(dataSchema))
            return (null, null);
        var segments = dataSchema.Trim().TrimEnd('/').Split('/');
        return segments.Length >= 2 ? (segments[^2], segments[^1]) : (segments[0], null);
    }
}
