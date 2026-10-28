using Windlet.Contracts;
using Windlet.Contracts.Model;
using Windlet.Services.Platform;

namespace Windlet.Services.Queries;

/// <summary>
/// The platform's stacks (spec#154): ready images with an open model baked in, listed to a signed-in account alone. A renter's
/// agent orders one by its image with run-job, like any image, and reads the answers from the job's logs.
/// </summary>
public static class StackQueries
{
    public static void RegisterWith(QueryEndpoint endpoint, StackCatalogue stacks, Menu menu, AppSettings settings)
    {
        if (!settings.Registry.Enabled) return;
        endpoint.Register(new QueryRegistration(
            Schema: "get-stacks",
            Version: "1.0",
            Description: $"The platform's stacks: ready images, each with an open model and its runner baked in, so the person runs a model without building or uploading anything. Each names its image (on {settings.Registry.Host}, pinned by its digest: order it exactly as given, run-job takes no other image under {StackCatalogue.Namespace}/), the model and the licence its weights are under, the smallest size it runs on with that size's price per second, how to pass it prompts (Args) and what it prints. A stack answers a batch and ends: it serves no endpoint, since a job has no network and no inbound port. Its answers are JSON lines on its standard output, read with get-job-logs. Only an account's order runs one, and only the node it is placed on pulls it, for that order. An empty list is no stack yet: build the job's own image instead (push-and-run-an-image). Takes no parameters.",
            ParametersSchema: """
                {
                  "description": "The platform's stacks. Takes no parameters.",
                  "parameters": { "type": "object", "properties": {}, "additionalProperties": false },
                  "response": {
                    "type": "object",
                    "required": ["stacks", "currency"],
                    "properties": {
                      "currency": { "type": "string", "description": "ISO 4217, the menu's" },
                      "stacks": {
                        "type": "array",
                        "items": {
                          "type": "object",
                          "required": ["name", "description", "image", "model", "size", "usage"],
                          "properties": {
                            "name": { "type": "string" },
                            "description": { "type": "string", "description": "What it is good for" },
                            "image": { "type": "string", "description": "The image to order with run-job, exactly as given: pinned by its digest" },
                            "model": {
                              "type": "object",
                              "properties": {
                                "name": { "type": "string" },
                                "licence": { "type": "string", "description": "The licence the weights are under: what the person may do with the answers" },
                                "source": { "type": "string", "description": "Where the weights come from, at the revision baked in" },
                                "quantisation": { "type": "string" }
                              }
                            },
                            "size": { "type": "string", "description": "The smallest size of the menu it runs on: order this size or a larger one" },
                            "price_per_second": { "type": ["number", "null"], "description": "That size's price per second, the fee included; null when the menu no longer has the size" },
                            "measured": { "type": "string", "description": "What a run measured: load time and tokens per second, on what size" },
                            "usage": {
                              "type": "object",
                              "properties": {
                                "args": { "type": "string", "description": "What Args takes" },
                                "output": { "type": "string", "description": "What the job prints, line by line" },
                                "example_args": { "type": "array", "items": { "type": "string" }, "description": "Args for a first run" }
                              }
                            }
                          }
                        }
                      }
                    }
                  }
                }
                """,
            Execute: (_, _) => Task.FromResult(QueryResult.Ok(new
            {
                currency = menu.Currency,
                stacks = stacks.Stacks.Select(s => new
                {
                    name = s.Name,
                    description = s.Description,
                    image = s.Image,
                    model = new { name = s.Model.Name, licence = s.Model.Licence, source = s.Model.Source, quantisation = s.Model.Quantisation },
                    size = s.Size,
                    price_per_second = menu.Find(s.Size)?.PricePerSecond,
                    measured = s.Measured,
                    usage = new { args = s.Usage.Args, output = s.Usage.Output, example_args = s.Usage.ExampleArgs }
                }).ToArray()
            })),
            Scope: QueryLanes.Tenant));
    }
}
