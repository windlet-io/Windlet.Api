using System.Text.Json;
using Json.Schema;

namespace Windlet.Services.Platform;

/// <summary>
/// The contract between the platform and the images an order runs (Windlet.Ui#219, ARCHITECTURE.md "The image contract"): what an image
/// prints for the live chart, how a template continues from an earlier run, and the chat shape a server answers. Each version is
/// three JSON Schemas under <c>Contract/&lt;version&gt;/</c> beside the host, served by get-contract; every catalogue entry names the
/// version it meets, and the platform's features read only the contract, never an image's own internals.
/// </summary>
public sealed record TemplateContract(string Version, JsonElement Line, JsonElement Request, JsonElement Response)
{
    /// <summary>The folder beside the host that holds one folder of schemas per version.</summary>
    public const string Folder = "Contract";

    public const string Latest = "1.0";

    /// <summary>Every version a catalogue entry may name, each one get-contract serves.</summary>
    public static readonly string[] Versions = [Latest];

    /// <summary>What starts a training line on a job's standard output, the JSON object after it.</summary>
    public const string LinePrefix = "windlet-training/1 ";

    public const int LineMaxChars = 4096;

    /// <summary>What a template's resume args hold once, filled with the folder an earlier order's output unpacks to.</summary>
    public const string DirPlaceholder = "{dir}";

    /// <summary>Where an earlier order's stored output unpacks for an order that names <c>orders/&lt;id&gt;/</c> in its Inputs.</summary>
    public const string OrdersRoot = "/input/orders/";

    /// <summary>The path a server answers a chat on, at its port.</summary>
    public const string ChatPath = "/v1/chat/completions";

    public static TemplateContract Load(string folder, string version)
    {
        JsonElement Schema(string name)
        {
            using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, version, name)));
            var schema = document.RootElement.Clone();
            Built(schema);
            return schema;
        }
        return new TemplateContract(version, Schema("training-line.schema.json"), Schema("chat-request.schema.json"), Schema("chat-response.schema.json"));
    }

    /// <summary>
    /// A contract's schema built to evaluate with, in a registry of its own: each schema names its <c>$id</c>, which the library's
    /// global registry takes once, so a second build of it there (another host in the same process, a conformance check) would throw.
    /// </summary>
    public static JsonSchema Built(JsonElement schema) =>
        JsonSchema.Build(schema, new BuildOptions { SchemaRegistry = new SchemaRegistry() });

    /// <summary>Every version's contract from <paramref name="folder"/>; a version without its schemas stops the host, never a contract served in part.</summary>
    public static IReadOnlyDictionary<string, TemplateContract> LoadAll(string folder) =>
        Versions.ToDictionary(v => v, v => Load(folder, v));

    /// <summary>Why a catalogue entry's contract is no version the platform serves, or null when it is one.</summary>
    public static string? Refusal(string name, string? contract) =>
        contract is null ? $"{name}: names no contract, one of {string.Join(", ", Versions)}"
        : Versions.Contains(contract) ? null
        : $"{name}: contract {contract} is not one of {string.Join(", ", Versions)}";

    /// <summary>How many times <paramref name="placeholder"/> is in <paramref name="args"/>, inside an argument too.</summary>
    public static int Occurrences(IEnumerable<string?> args, string placeholder) =>
        args.Sum(arg =>
        {
            var count = 0;
            for (var at = (arg ?? string.Empty).IndexOf(placeholder, StringComparison.Ordinal); at >= 0; at = arg!.IndexOf(placeholder, at + placeholder.Length, StringComparison.Ordinal)) count++;
            return count;
        });
}
