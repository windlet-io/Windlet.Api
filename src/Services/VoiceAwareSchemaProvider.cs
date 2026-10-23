using System.Text.Json;
using System.Text.Json.Nodes;
using Contracts;
using Contracts.Model;

namespace Services;

/// <summary>
/// Serves the schemas as they are on disk, except that narrate-script's Voice is filled in from the CATALOGUE
/// (<see cref="AppSettings.Voices"/>) rather than written into the file. The same document configures
/// Synion.Generator, so the enum an agent validates against is exactly the set the component can speak — a voice
/// cannot be published here and be unknown there. Adding a voice is an edit to that document and no deploy of this.
/// The file keeps a Voice property so the schema still reads correctly with no catalogue at all; only its enum and
/// description are replaced. Any failure leaves the file untouched: a schema is served, always.
/// </summary>
public class VoiceAwareSchemaProvider(ISchemaProvider inner, AppSettings settings) : ISchemaProvider
{
    public const string NarrateSchema = "narrate-script";
    /// <summary>preview-voice names the same voices as a take, so it is filled in from the same catalogue (2026-09-22).</summary>
    public const string PreviewSchema = "preview-voice";

    public string GetSchema(string schema, string version)
    {
        var text = inner.GetSchema(schema, version);
        if (!string.Equals(schema, NarrateSchema, StringComparison.OrdinalIgnoreCase) && !string.Equals(schema, PreviewSchema, StringComparison.OrdinalIgnoreCase)) return text;
        var nullable = string.Equals(schema, PreviewSchema, StringComparison.OrdinalIgnoreCase);
        try
        {
            if (JsonNode.Parse(text) is not JsonObject root
                || root["properties"] is not JsonObject properties
                || properties["Voice"] is not JsonObject voice) return text;
            voice["enum"] = new JsonArray([.. Voices.Ids(settings.Voices).Select(id => (JsonNode)JsonValue.Create(id)!), .. nullable ? new JsonNode?[] { null } : []]);
            voice["description"] = $"The Sudio voice (default {Voices.Default}). Names, not providers — {Voices.Described(settings.Voices)}. " +
                                   "Pick one from the brief's tone and audience when the person did not say, tell them which you chose, and say it can be re-narrated.";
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
