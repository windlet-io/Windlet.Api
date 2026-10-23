using System.Text;
using System.Text.Json;
using Json.Schema;
using Windlet.Contracts;

namespace Windlet.Services;

/// <summary>JSON Schema 2020-12 validation of a command payload against its catalogue schema, before anything is ingested.</summary>
public class AltPayloadValidator(IResourceElements resourceElements, ISchemaProvider schemaProvider) : IPayloadValidator
{
    public PayloadValidationResult Validate(string schemaUri, object value)
    {
        try
        {
            if (value is null)
                throw new ArgumentNullException(nameof(value), "The value to be validated can't be null");

            var (name, version) = resourceElements.GetResourceElements(schemaUri);
            var jsonSchema = JsonSchema.FromText(schemaProvider.GetSchema(name, version));
            var element = JsonDocument.Parse(value.ToString()!).RootElement;
            var result = jsonSchema.Evaluate(element, new EvaluationOptions { OutputFormat = OutputFormat.List, RequireFormatValidation = true });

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
