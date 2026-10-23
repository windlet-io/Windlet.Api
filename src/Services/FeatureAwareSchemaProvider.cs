using System.Text.Json;
using System.Text.Json.Nodes;
using Contracts;
using Contracts.Model;

namespace Services;

/// <summary>
/// Serves the schemas as they are on disk, except that set-feature-setting's and clear-feature-setting's Feature and Name are
/// filled in from the studio's features document (features.json, <see cref="FeatureCatalogue"/>) rather than written into the
/// files (Copilot's review of Synion.Api#50: the files' own enums would have refused a setting the document added, because the
/// payload is validated against them after the edge checks it). So the enum an agent validates against is exactly the set the
/// edge checks, and adding a setting is an entry in the document and no edit here, as with the voices
/// (<see cref="VoiceAwareSchemaProvider"/>). The files keep their enums so a schema still reads correctly with no document at
/// all; any failure leaves the file untouched: a schema is served, always.
/// </summary>
public class FeatureAwareSchemaProvider(ISchemaProvider inner, AppSettings settings) : ISchemaProvider
{
    public static readonly string[] Schemas = ["set-feature-setting", "clear-feature-setting"];
    /// <summary>The key commands, whose Provider follows the document's ModelProviders (2026-10-06: a provider is one entry there).</summary>
    public static readonly string[] KeySchemas = ["set-model-provider-key", "clear-model-provider-key"];

    public string GetSchema(string schema, string version)
    {
        var text = inner.GetSchema(schema, version);
        if (KeySchemas.Contains(schema, StringComparer.OrdinalIgnoreCase)) return WithProviders(text);
        if (!Schemas.Contains(schema, StringComparer.OrdinalIgnoreCase)) return text;
        var features = FeatureSettings.Settable(settings);
        if (features.Count == 0) return text;
        try
        {
            if (JsonNode.Parse(text) is not JsonObject root
                || root["properties"] is not JsonObject properties
                || properties["Feature"] is not JsonObject feature
                || properties["Name"] is not JsonObject name) return text;
            feature["enum"] = new JsonArray([.. features.Select(f => (JsonNode)JsonValue.Create(f.Id)!)]);
            // Each limit's name, and "model" when any feature has a choice of models (2026-10-06).
            name["enum"] = new JsonArray([.. features.SelectMany(f => f.Settings).Select(s => s.Name)
                .Concat(features.Any(f => f.HasModelChoice) ? [FeatureSettings.ModelSetting] : []).Distinct(StringComparer.Ordinal).Select(n => (JsonNode)JsonValue.Create(n)!)]);
            return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        }
        catch (JsonException)
        {
            return text;
        }
    }

    private string WithProviders(string text)
    {
        var providers = ModelProviders.Of(settings);
        if (providers.Count == 0) return text;
        try
        {
            if (JsonNode.Parse(text) is not JsonObject root || root["properties"] is not JsonObject properties || properties["Provider"] is not JsonObject provider) return text;
            provider["enum"] = new JsonArray([.. providers.Select(p => (JsonNode)JsonValue.Create(p.Id)!)]);
            return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        }
        catch (JsonException)
        {
            return text;
        }
    }

    public string GetReferencedSchema(string path) => inner.GetReferencedSchema(path);
    public IEnumerable<string> GetReferences() => inner.GetReferences();
    public IEnumerable<SchemaInfo> GetAvailableSchemas() => inner.GetAvailableSchemas();
}
