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
    /// <summary>How many layers a node downloads at once where its installer set Docker's max-concurrent-downloads; Docker's own default is 3.</summary>
    public const int LayersAtOnce = 8;

    /// <summary>How an image is layered so a node pulls it fast (spec#161): its largest layer, on one connection, bounds when the download ends.</summary>
    public static readonly string Layering =
        $"Keep every layer of the image to about 1 GB: a node downloads several layers at once, {LayersAtOnce} where its installer set Docker so and 3, Docker's default, where its owner did not, each on one connection, so the largest layer bounds when the download ends; the layers are then unpacked one after the other. Split a large model file and copy each part in by its own COPY, one layer each, all parts into one directory. A GGUF: in a build stage FROM ghcr.io/ggml-org/llama.cpp:full@sha256:846ee6837e29060357252abcc084b1c51e7f8f8f9081acebfd5ba50a461566b9, which has /app/llama-gguf-split, run /app/llama-gguf-split --split --split-max-size 1G <model.gguf> <dir>/<prefix> (a tensor larger than 1 GB stays one part, so a part can be larger), then COPY --from that stage each part, named <prefix>-00001-of-00012.gguf and on, both numbers five digits; llama.cpp loads the rest from the first part. Safetensors: re-shard to about 1 GB a file first, the weights in their own dtype (for example AutoModelForCausalLM.from_pretrained(<model>, torch_dtype=\"auto\").save_pretrained(<dir>, max_shard_size=\"1GB\"); without torch_dtype=\"auto\" bf16 weights are saved as fp32, twice the size), and copy the config and tokenizer files beside the shards. Put what changes least first and the weights last.";

    public static void RegisterWith(QueryEndpoint endpoint, StackCatalogue stacks, Menu menu, IAccountStore accounts, AppSettings settings)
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
            Execute: async (_, _) =>
            {
                var (pricesRead, prices) = await accounts.TryGetPlatformSettingsAsync();
                if (!pricesRead) return QueryResult.Unavailable("UNAVAILABLE", "The menu's prices could not be read; try again in a moment.");
                var priced = menu.PricedBy(prices);
                return QueryResult.Ok(new
                {
                    currency = menu.Currency,
                    stacks = stacks.Stacks.Select(s => new
                    {
                        name = s.Name,
                        description = s.Description,
                        image = s.Image,
                        model = new { name = s.Model.Name, licence = s.Model.Licence, source = s.Model.Source, quantisation = s.Model.Quantisation },
                        size = s.Size,
                        price_per_second = priced.Find(s.Size)?.PricePerSecond,
                        measured = s.Measured,
                        usage = new { args = s.Usage.Args, output = s.Usage.Output, example_args = s.Usage.ExampleArgs }
                    }).ToArray()
                });
            },
            Scope: QueryLanes.Tenant));

        endpoint.Register(new QueryRegistration(
            Schema: "get-runtimes",
            Version: "1.0",
            Description: $"The runtimes the nodes keep, and how to build an image that pulls fast. A node downloads an order's image before it runs, as long as its link needs; the layers it already holds it does not download again. A node pulls these runtimes when it starts and keeps them, unless its owner turned that off, so an image built FROM one of them (its from, exactly as given, pinned by its digest) downloads only the layers built on it: for a model image, little more than its weights. Pick the runtime that fits the job's engine, and set the image's own ENTRYPOINT when the job is its own program; none that fits, build on what the job needs, and it pulls whole. {Layering} The platform's own stacks are built the same way. Takes no parameters.",
            ParametersSchema: $$"""
                {
                  "description": "The runtimes the nodes keep: build an image FROM one and a node downloads only the layers built on it. Takes no parameters.",
                  "parameters": { "type": "object", "properties": {}, "additionalProperties": false },
                  "response": {
                    "type": "object",
                    "required": ["runtimes", "layers_at_once", "layering"],
                    "properties": {
                      "runtimes": {
                        "type": "array",
                        "items": {
                          "type": "object",
                          "required": ["name", "description", "from", "image"],
                          "properties": {
                            "name": { "type": "string" },
                            "description": { "type": "string", "description": "What it runs and what it holds" },
                            "from": { "type": "string", "description": "The reference to build FROM, exactly as given: public, pinned by its digest" },
                            "image": { "type": "string", "description": "The platform's copy of it on {{settings.Registry.Host}}, the same image by the same digest: what the nodes keep" }
                          }
                        }
                      },
                      "layers_at_once": { "type": "integer", "description": "How many layers a node downloads at once where its installer set Docker so; 3, Docker's default, elsewhere" },
                      "layering": { "type": "string", "description": "How to layer the image so it pulls fast" }
                    }
                  }
                }
                """,
            Execute: (_, _) => Task.FromResult(QueryResult.Ok(new
            {
                runtimes = stacks.RuntimesOn(settings.Registry.Host).Select(r => new { name = r.Name, description = r.Description, from = r.From, image = r.Image }).ToArray(),
                layers_at_once = LayersAtOnce,
                layering = Layering
            })),
            Scope: QueryLanes.Public));
    }
}
