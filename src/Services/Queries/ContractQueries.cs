using System.Text.Json;
using Windlet.Contracts;
using Windlet.Services.Platform;

namespace Windlet.Services.Queries;

/// <summary>
/// The image contract (Windlet.Ui#219): what the platform gives an image an order runs and what it reads back, by version, as the JSON
/// Schemas a template author validates their image against. Every catalogue entry of get-templates names the version it meets.
/// </summary>
public static class ContractQueries
{
    public static void RegisterWith(QueryEndpoint endpoint, IReadOnlyDictionary<string, TemplateContract> contracts)
    {
        var versions = JsonSerializer.Serialize(TemplateContract.Versions);
        endpoint.Register(new QueryRegistration(
            Schema: "get-contract",
            Version: "1.0",
            Description: $"The image contract: what the platform gives an image an order runs, and what it reads back, so a feature built on it works for every image that meets it. Each template and server of get-templates names the version it meets. What an order's image is given: the files named in Inputs under /input/ (an earlier order's stored output, named orders/<order id>/, unpacked under {TemplateContract.OrdersRoot}<order id>/), /output, stored when the order ends and listed by get-storage, and, for an order with a Port, that port reached through the gateway with a token. Training: a line of the job's standard output that starts with training.line_prefix, the JSON object after it held to training.line, is charted live on the order's Training tab and read by get-job-logs, and by get-job-training long after the logs are let go; a template whose resume is not null continues from an earlier order's output that holds its resume_file (get-storage with files_named set to it lists those outputs; one without it is refused when the job starts), its resume args added after its own args with {TemplateContract.DirPlaceholder} replaced by {TemplateContract.OrdersRoot}<order id>. Serving: a server answers POST serving.path on its port with serving.response for a serving.request; another shape conforms on the image's own side. version picks one; without it, the latest. Produces nothing and costs nothing to read.",
            ParametersSchema: $$"""
                {
                  "description": "The image contract, by version.",
                  "parameters": {
                    "type": "object",
                    "properties": {
                      "version": { "type": "string", "enum": {{versions}}, "description": "The version to read, as a get-templates entry names it; the latest without it" }
                    },
                    "additionalProperties": false
                  },
                  "response": {
                    "type": "object",
                    "required": ["version", "versions", "training", "serving"],
                    "properties": {
                      "version": { "type": "string", "description": "The version this answer holds" },
                      "versions": { "type": "array", "items": { "type": "string" }, "description": "Every version the platform serves, oldest first" },
                      "training": {
                        "type": "object",
                        "required": ["line_prefix", "line_max_chars", "line", "resume"],
                        "properties": {
                          "line_prefix": { "type": "string", "description": "What starts a training line, its one space included" },
                          "line_max_chars": { "type": "integer", "description": "The longest line read, the prefix included" },
                          "line": { "type": "object", "description": "The JSON Schema (2020-12) of the object after the prefix" },
                          "resume": {
                            "type": "object",
                            "required": ["placeholder", "orders_root"],
                            "properties": {
                              "placeholder": { "type": "string", "description": "What a template's resume args hold once" },
                              "orders_root": { "type": "string", "description": "What it is replaced by, before the earlier order's id" }
                            }
                          }
                        }
                      },
                      "serving": {
                        "type": "object",
                        "required": ["path", "request", "response"],
                        "properties": {
                          "path": { "type": "string", "description": "The path a server answers a chat on, at its port" },
                          "request": { "type": "object", "description": "The JSON Schema (2020-12) of what it is sent" },
                          "response": { "type": "object", "description": "The JSON Schema (2020-12) of what it answers" }
                        }
                      }
                    }
                  }
                }
                """,
            Execute: (_, parameters) =>
            {
                var version = parameters.TryGetValue("version", out var asked) && !string.IsNullOrEmpty(asked) ? asked : TemplateContract.Latest;
                if (!contracts.TryGetValue(version, out var contract))
                    return Task.FromResult(QueryResult.Error("INVALID_PARAMETER", $"version: one of {string.Join(", ", TemplateContract.Versions)}."));
                return Task.FromResult(QueryResult.Ok(new
                {
                    version = contract.Version,
                    versions = TemplateContract.Versions,
                    training = new
                    {
                        line_prefix = TemplateContract.LinePrefix,
                        line_max_chars = TemplateContract.LineMaxChars,
                        line = contract.Line,
                        resume = new { placeholder = TemplateContract.DirPlaceholder, orders_root = TemplateContract.OrdersRoot }
                    },
                    serving = new { path = TemplateContract.ChatPath, request = contract.Request, response = contract.Response }
                }));
            },
            Scope: QueryLanes.Tenant));
    }
}
