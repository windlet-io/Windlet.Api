using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Json.Schema;
using Windlet.Contracts;

namespace Windlet.Services;

/// <summary>
/// JSON Schema 2020-12 validation of a command payload against its catalogue schema, before anything is ingested. Each
/// schema version is built on first use and kept: a build compiles the schema's <c>pattern</c>s into new code, which a build per
/// command (a node's readings every few seconds) piled up until the API ran out of memory.
/// </summary>
public class AltPayloadValidator(IResourceElements resourceElements, ISchemaProvider schemaProvider) : IPayloadValidator
{
    private readonly ConcurrentDictionary<(string Name, string Version), JsonSchema> _schemas = new();

    public PayloadValidationResult Validate(string schemaUri, object value)
    {
        try
        {
            if (value is null)
                throw new ArgumentNullException(nameof(value), "The value to be validated can't be null");

            var (name, version) = resourceElements.GetResourceElements(schemaUri);
            var jsonSchema = _schemas.GetOrAdd((name, version), key => JsonSchema.FromText(schemaProvider.GetSchema(key.Name, key.Version)));
            using var document = JsonDocument.Parse(value.ToString()!);
            var result = jsonSchema.Evaluate(document.RootElement, new EvaluationOptions { OutputFormat = OutputFormat.List, RequireFormatValidation = true });

            if (result.IsValid)
                return new PayloadValidationResult(true, string.Empty);

            var errors = new StringBuilder();
            if (result.Details is { Count: > 0 })
                foreach (var detail in result.Details.Where(d => !d.IsValid && d.Errors is { Count: > 0 }))
                    foreach (var error in detail.Errors!)
                        errors.AppendLine($"{detail.InstanceLocation} {error.Key}: {error.Value}");
            if (result.Errors is { Count: > 0 })
                foreach (var error in result.Errors)
                    errors.AppendLine($"{error.Key}: {error.Value}");

            return new PayloadValidationResult(false, errors.ToString());
        }
        catch (Exception exception)
        {
            return new PayloadValidationResult(false, exception.Message);
        }
    }
}
