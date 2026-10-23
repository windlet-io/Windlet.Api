using CloudEventData;
using Contracts.Model;

namespace Contracts;

public interface IResourceLocator
{
    bool Exists(string path);
    string ReadAllText(string path);
    IEnumerable<string> ListFiles(string dirPath, string pattern);
}

/// <summary>Splits a schema reference (<c>name/version</c>, or an absolute catalogue URI ending in
/// them) into its constituent parts.</summary>
public interface IResourceElements
{
    /// <returns>(schema name, version)</returns>
    Tuple<string, string> GetResourceElements(string uri);
}

/// <summary>Serves the command-schema catalogue from the Schemas folder.</summary>
public interface ISchemaProvider
{
    string GetSchema(string schema, string version);
    string GetReferencedSchema(string path);
    IEnumerable<string> GetReferences();
    IEnumerable<SchemaInfo> GetAvailableSchemas();
}

public interface IPayloadValidator
{
    PayloadValidationResult Validate(string schema, object value);
}

/// <summary>
/// Anti-corruption layer for the BEST surface: rewrites an inbound conformant CloudEvent envelope
/// into the internal dialect (canonical routing source from the schema's x-source, relative
/// dataschema) before anything downstream — queues, mappers, projections — sees it.
/// </summary>
public interface IBestEnvelopeNormalizer
{
    /// <summary>Normalizes the envelope in place and returns the parsed schema identity
    /// (name/version from dataschema), or nulls when the envelope carries none.
    /// Unknown schemas pass through untouched.</summary>
    NormalizedEnvelope Normalize(CloudEventRequest request);
}

public record NormalizedEnvelope(string? SchemaName, string? Version);
