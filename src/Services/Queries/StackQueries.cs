using Windlet.Contracts;
using Windlet.Contracts.Model;
using Windlet.Services.Platform;

namespace Windlet.Services.Queries;

/// <summary>
/// The platform's stacks (Windlet.Ui#53): ready images with an open model baked in, listed to a signed-in account alone. An account's
/// agent orders one by its image with run-job, like any image, and reads the answers from the job's logs.
/// </summary>
public static class StackQueries
{
    /// <summary>How many layers a node downloads at once where its installer set Docker's max-concurrent-downloads; Docker's own default is 3.</summary>
    public const int LayersAtOnce = 8;

    /// <summary>How an image is layered so a node pulls it fast (Windlet.Ui#60): its largest layer, on one connection, bounds when the download ends.</summary>
    public static readonly string Layering =
        $"Keep every layer of the image to about 1 GB: a node downloads several layers at once, {LayersAtOnce} where its installer set Docker so and 3, Docker's default, where its owner did not, each on one connection, so the largest layer bounds when the download ends; the layers are then unpacked one after the other. Split a large model file and copy each part in by its own COPY, one layer each, all parts into one directory. A GGUF: in a build stage FROM ghcr.io/ggml-org/llama.cpp:full@sha256:846ee6837e29060357252abcc084b1c51e7f8f8f9081acebfd5ba50a461566b9, which has /app/llama-gguf-split, run /app/llama-gguf-split --split --split-max-size 1G <model.gguf> <dir>/<prefix> (a tensor larger than 1 GB stays one part, so a part can be larger), then COPY --from that stage each part, named <prefix>-00001-of-00012.gguf and on, both numbers five digits; llama.cpp loads the rest from the first part. Safetensors: re-shard to about 1 GB a file first, the weights in their own dtype (for example AutoModelForCausalLM.from_pretrained(<model>, torch_dtype=\"auto\").save_pretrained(<dir>, max_shard_size=\"1GB\"); without torch_dtype=\"auto\" bf16 weights are saved as fp32, twice the size), and copy the config and tokenizer files beside the shards. A model its engine reads as one file (a ComfyUI checkpoint or UNet, for example) stays one file: parts or new shards are files that engine cannot load, and joining them when the job starts takes billed running time and room on the order's disk. Copy it in by its own COPY, and accept that its one layer bounds the download: as long as its size needs on one connection on that node's link. Its push is bounded too: one upload request that takes more than an hour may be cut (get-registry), so a layer your link cannot send in an hour is pushed in parts, chunked PATCHes with Content-Range, which the registry joins into the one layer, and a node still pulls one file. Pulling is not billed, and a node may keep the image, so a next order on it downloads nothing. Put what changes least first and the weights last.";

    /// <summary>How long a stack's template may take: its model loads once, and a first prompt is answered well within this.</summary>
    private const int StackDeadlineSeconds = 1800;

    private static object[] ArgumentsOf(OrderTemplate template) =>
        (template.Arguments ?? []).Select(a => (object)new { flag = a.Flag, title = a.Title, description = a.Description, type = a.Type, @default = template.DefaultOf(a), min = a.Min, max = a.Max, choices = a.Choices, example = a.Example is { } e ? new { title = e.Title, url = e.Url, bytes = e.Bytes, sha256 = e.Sha256 } : null }).ToArray();

    private static object[] MeasuresOf(OrderTemplate template) => MeasuresOf(template.Measures);

    private static object Row(OrderTemplate t, bool own) =>
        new { name = t.Name, title = t.Title, description = t.Description, image = t.Image, args = t.Args, deadline_seconds = t.DeadlineSeconds, disk_bytes = t.DiskBytes, job_memory_bytes = t.JobMemoryBytes, memory_bytes = (long?)null, own, arguments = ArgumentsOf(t), measures = MeasuresOf(t), contract = t.Contract, resume = t.Resume, resume_file = t.ResumeFile };

    private static object[] MeasuresOf(TemplateMeasure[]? measures) =>
        (measures ?? []).Select(m => (object)new { name = m.Name, title = m.Title, description = m.Description, better = m.Better }).ToArray();

    public static void RegisterWith(QueryEndpoint endpoint, StackCatalogue stacks, AppSettings settings, IDataReader reader)
    {
        endpoint.Register(new QueryRegistration(
            Schema: "get-templates",
            Version: "1.0",
            Description: "Ready starting points for an order: each names what to run and a deadline, to send with run-job on one of the account's own cards (get-menu's own_models) whose device memory holds its memory_bytes. Use one when the person wants to try the platform or has no image of their own; show its title and description and let them choose. A template's disk_bytes, when it names one, is the disk its run needs: send it as run-job's DiskBytes, since without it the order takes the platform's default and waits for a machine with that much free. A template's measures say what its training lines hold, each with a title, a sentence and which way is better: tell the person how a run goes in those words. A template's arguments are the args the person may change, each explained, with its default and, for a number, its range: to change one, replace the value after its flag in args and keep the rest. An argument of type input is a file the job reads: its value is /input/<key>, and <key>, a key of the account's storage, goes in run-job's Inputs. An input may name an example, a file anyone may download, to try it with before the person has data of their own: download it, check its size and SHA-256, put it in the account's storage under the default's key with request-upload (unless get-storage already lists that key with its size) and order the default. servers lists model servers, each a server that loads one file a training order wrote or the person uploaded and answers on a port: to load one, send run-job with Model, a card of get-menu's own_models, its image, args with the literal {file} replaced by the path the file will have under /input, its port, disk_bytes as DiskBytes, deadline_seconds as DeadlineSeconds, and Inputs naming the file (orders/<order id>/ for an earlier order's output, which lands under /input/orders/<order id>/, or the file's key in the account's storage, which lands at /input/<key>); its endpoint answers once JobListening says so, and issue-order-token gives a server of yours a short-lived token to call it with. scorers lists model scorers, each loading one file as a server does and scoring it on an evaluation file, so models trained differently compare on one scale: send run-job with Model, its image, args with {file} replaced as for a server and {eval} by /input/<key> of the evaluation file in the account's storage, deadline_seconds and disk_bytes, and Inputs naming both; it prints one training line with its measures and ends, and get-model-scores lists every model's scores. Score every model on the same evaluation file and share to compare them. Each template and server names contract, the version of the image contract it meets (get-contract): what a training job prints for the live chart, and the chat shape a server answers. A template whose resume is not null continues from an earlier order's output that holds its resume_file (get-storage with files_named set to it lists those outputs): send its args with resume's args added after them, the literal {dir} replaced by /input/orders/<order id>, and orders/<order id>/ in Inputs; one whose resume is null starts afresh every time. A template whose own is true is the account's, or on a workspace's route the workspace's: its team saved it with save-template for its own trainer, it is run as any other, and remove-template takes it off; the rest are the platform's. A template's job_memory_bytes, when it names one, is the host memory its run holds: send it as run-job's JobMemoryBytes. Produces nothing and costs nothing to read.",
            ParametersSchema: """
                {
                  "description": "The order templates. Takes no parameters.",
                  "parameters": { "type": "object", "properties": {}, "additionalProperties": false },
                  "response": {
                    "type": "object",
                    "required": ["templates", "servers", "scorers"],
                    "properties": {
                      "scorers": {
                        "type": "array",
                        "description": "Model scorers: each loads one file, as a server does, scores it on an evaluation file and ends, ordered with run-job by Model on the account's own card; get-model-scores reads what they scored",
                        "items": {
                          "type": "object",
                          "required": ["name", "title", "description", "image", "loads", "args", "deadline_seconds", "disk_bytes", "measures"],
                          "properties": {
                            "name": { "type": "string" },
                            "title": { "type": "string", "description": "What to show the person" },
                            "description": { "type": "string", "description": "What it scores and how to read the score, in a sentence or two" },
                            "image": { "type": "string", "description": "run-job's Image, exactly as given: pinned by its digest" },
                            "loads": { "type": "string", "description": "The name of the file it scores, such as checkpoint.pt, as a server's loads" },
                            "args": { "type": "array", "items": { "type": "string" }, "description": "run-job's Args, with the literal {file}, once, to be replaced by the scored file's path under /input, and the literal {eval}, once, by the evaluation file's, /input/<key>; a number after a flag may be changed, such as --held-out, the share of the evaluation file it reads from the end" },
                            "deadline_seconds": { "type": "integer", "description": "run-job's DeadlineSeconds" },
                            "disk_bytes": { "type": "integer", "description": "run-job's DiskBytes: holds both files" },
                            "measures": {
                              "type": "array",
                              "description": "What its one training line measures, as a template's measures: the first is the score models are compared by",
                              "items": {
                                "type": "object",
                                "required": ["name", "title", "description", "better"],
                                "properties": {
                                  "name": { "type": "string" },
                                  "title": { "type": "string" },
                                  "description": { "type": "string" },
                                  "better": { "type": ["string", "null"], "enum": ["higher", "lower", null] }
                                }
                              }
                            },
                            "contract": { "type": ["string", "null"], "description": "The version of the image contract it meets, read with get-contract: the training line it prints" }
                          }
                        }
                      },
                      "servers": {
                        "type": "array",
                        "description": "Model servers: each loads one file and answers on a port, ordered with run-job by Model on the account's own card",
                        "items": {
                          "type": "object",
                          "required": ["name", "title", "description", "image", "loads", "args", "port", "deadline_seconds", "disk_bytes"],
                          "properties": {
                            "name": { "type": "string" },
                            "title": { "type": "string", "description": "What to show the person" },
                            "description": { "type": "string", "description": "What it serves, in a sentence or two" },
                            "image": { "type": "string", "description": "run-job's Image, exactly as given: pinned by its digest" },
                            "loads": { "type": "string", "description": "The name of the file it loads, such as checkpoint.pt: an earlier order's output or an object of the account's storage of that name. Inputs names that file, or the order's whole output, orders/<id>/, for a server whose description says it reads files beside it" },
                            "args": { "type": "array", "items": { "type": "string" }, "description": "run-job's Args, with the literal {file}, once, to be replaced by the loaded file's path under /input" },
                            "port": { "type": "integer", "description": "run-job's Port: what it listens on" },
                            "deadline_seconds": { "type": "integer", "description": "run-job's DeadlineSeconds: how long it serves before it is stopped" },
                            "disk_bytes": { "type": "integer", "description": "run-job's DiskBytes: holds the file it loads and what it writes" },
                            "contract": { "type": ["string", "null"], "description": "The version of the image contract it meets, read with get-contract: the chat shape it answers on its port" }
                          }
                        }
                      },
                      "templates": {
                        "type": "array",
                        "items": {
                          "type": "object",
                          "required": ["name", "title", "description", "image", "args", "deadline_seconds"],
                          "properties": {
                            "name": { "type": "string" },
                            "title": { "type": "string", "description": "What to show the person" },
                            "description": { "type": "string", "description": "What it does, in a sentence or two" },
                            "image": { "type": "string", "description": "run-job's Image, exactly as given" },
                            "args": { "type": "array", "items": { "type": "string" }, "description": "run-job's Args" },
                            "deadline_seconds": { "type": "integer", "description": "run-job's DeadlineSeconds: enough for it, and what bounds how long it holds its card" },
                            "disk_bytes": { "type": ["integer", "null"], "description": "The disk its run needs for its inputs, what it writes and its scratch: run-job's DiskBytes; null when it names none" },
                            "job_memory_bytes": { "type": ["integer", "null"], "description": "The host memory its run holds at most: run-job's JobMemoryBytes; null when it names none, and the run takes the platform's default" },
                            "own": { "type": "boolean", "description": "true for a template the account, or the workspace on its route, saved with save-template, and remove-template takes off; false for the platform's" },
                            "memory_bytes": { "type": ["integer", "null"], "description": "The device memory it needs, a stack's: order it on a card of get-menu's own_models with at least this much; null when any card holds it" },
                            "contract": { "type": ["string", "null"], "description": "The version of the image contract it meets, read with get-contract: the training line it prints and how it resumes; null for a stack" },
                            "resume": { "type": ["array", "null"], "items": { "type": "string" }, "description": "How it continues from an earlier order's output: args to add after its own, the literal {dir} once, replaced by /input/orders/<order id>, with orders/<order id>/ in Inputs; null when it cannot" },
                            "resume_file": { "type": ["string", "null"], "description": "The file an earlier order's output must hold for resume to continue it, such as last.pt: get-storage with files_named finds the outputs that hold it; null when it cannot resume" },
                            "measures": {
                              "type": "array",
                              "description": "What its training lines measure, said for a person: read its run by these, and say them in these words; empty when it names none",
                              "items": {
                                "type": "object",
                                "required": ["name", "title", "description", "better"],
                                "properties": {
                                  "name": { "type": "string", "description": "The member of its windlet-training/1 lines, as get-job-logs and get-job-training read it" },
                                  "title": { "type": "string", "description": "What to call it to the person" },
                                  "description": { "type": "string", "description": "What it measures and how to read it, in a sentence or two" },
                                  "better": { "type": ["string", "null"], "enum": ["higher", "lower", null], "description": "Which way is better; null for a setting or a reading that is no score" }
                                }
                              }
                            },
                            "arguments": {
                              "type": "array",
                              "description": "The args the person may change: each a flag of args and the value after it",
                              "items": {
                                "type": "object",
                                "required": ["flag", "title", "description", "type", "default"],
                                "properties": {
                                  "flag": { "type": "string", "description": "The flag in args; its value is the string after it" },
                                  "title": { "type": "string", "description": "What to show the person" },
                                  "description": { "type": "string", "description": "What it changes in the run, and when to move it" },
                                  "type": { "type": "string", "enum": ["integer", "number", "text", "input", "choice"], "description": "What the value is: input is a file at /input/<key>, its key in run-job's Inputs; choice is one of choices" },
                                  "default": { "type": "string", "description": "The value in args, as run-job takes it" },
                                  "min": { "type": ["number", "null"], "description": "The smallest value, for integer and number; null for text and input" },
                                  "max": { "type": ["number", "null"], "description": "The largest value, for integer and number; null for text and input" },
                                  "choices": { "type": ["array", "null"], "items": { "type": "string" }, "description": "For a choice, the values it takes, the default among them; null for the other types" },
                                  "example": {
                                    "type": ["object", "null"],
                                    "description": "For an input, a file to try it with: download it from url, and upload it under the default's key; null when it names none",
                                    "required": ["title", "url", "bytes", "sha256"],
                                    "properties": {
                                      "title": { "type": "string", "description": "What to show the person" },
                                      "url": { "type": "string", "description": "An https address anyone may download it from, pinned to one version" },
                                      "bytes": { "type": "integer", "description": "Its exact size" },
                                      "sha256": { "type": "string", "description": "Its SHA-256, lowercase hex, to check what was downloaded" }
                                    }
                                  }
                                }
                              }
                            }
                          }
                        }
                      }
                    }
                  }
                }
                """,
            Execute: async (tenant, _) =>
            {
                var (read, saved) = await reader.TryGetTemplatesAsync(tenant);
                if (!read) return QueryResult.Unavailable("UNAVAILABLE", "The account's templates could not be read; try again in a moment.");
                return QueryResult.Ok(new
                {
                    templates = stacks.Templates.Select(t => Row(t, own: false))
                        .Concat(stacks.Stacks.Select(s => (object)new { name = s.Name, title = s.Model.Name, description = s.Description, image = s.Image, args = s.Usage.ExampleArgs, deadline_seconds = StackDeadlineSeconds, disk_bytes = (long?)null, job_memory_bytes = (long?)null, memory_bytes = (long?)s.MemoryBytes, own = false, arguments = Array.Empty<object>(), measures = Array.Empty<object>(), contract = (string?)null, resume = (string[]?)null, resume_file = (string?)null }))
                        .Concat(SavedTemplates.Of(saved, stacks).Select(t => Row(t, own: true)))
                        .ToArray(),
                    servers = stacks.Servers.Select(v => new { name = v.Name, title = v.Title, description = v.Description, image = v.Image, loads = v.Loads, args = v.Args, port = v.Port, deadline_seconds = v.DeadlineSeconds, disk_bytes = v.DiskBytes, contract = v.Contract }).ToArray(),
                    scorers = stacks.Scorers.Select(c => new { name = c.Name, title = c.Title, description = c.Description, image = c.Image, loads = c.Loads, args = c.Args, deadline_seconds = c.DeadlineSeconds, disk_bytes = c.DiskBytes, measures = MeasuresOf(c.Measures), contract = c.Contract }).ToArray()
                });
            },
            Scope: QueryLanes.Tenant));

        if (!settings.Registry.Enabled) return;
        endpoint.Register(new QueryRegistration(
            Schema: "get-stacks",
            Version: "1.0",
            Description: $"The platform's stacks: ready images, each with an open model and its runner baked in, so the person runs a model without building or uploading anything. Each names its image (on {settings.Registry.Host}, pinned by its digest: order it exactly as given, run-job takes no other image under {StackCatalogue.Namespace}/), the model and the licence its weights are under, the device memory it needs (order it on a card of get-menu's own_models with at least that much), how to pass it prompts (Args) and what it prints. A stack answers a batch and ends: it serves no endpoint, since a job has no network and no inbound port. Its answers are JSON lines on its standard output, read with get-job-logs. Only an account's order runs one, and only the node it is placed on pulls it, for that order. An empty list is no stack yet: build the job's own image instead (io.windlet.workflows.push-and-run-an-image). Takes no parameters.",
            ParametersSchema: """
                {
                  "description": "The platform's stacks. Takes no parameters.",
                  "parameters": { "type": "object", "properties": {}, "additionalProperties": false },
                  "response": {
                    "type": "object",
                    "required": ["stacks"],
                    "properties": {
                      "stacks": {
                        "type": "array",
                        "items": {
                          "type": "object",
                          "required": ["name", "description", "image", "model", "memory_bytes", "usage"],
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
                            "memory_bytes": { "type": ["integer", "null"], "description": "The device memory it needs: order it on a card of get-menu's own_models with at least this much" },
                            "measured": { "type": "string", "description": "What a run measured: load time and tokens per second, on what card" },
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
                stacks = stacks.Stacks.Select(s => new
                {
                    name = s.Name,
                    description = s.Description,
                    image = s.Image,
                    model = new { name = s.Model.Name, licence = s.Model.Licence, source = s.Model.Source, quantisation = s.Model.Quantisation },
                    memory_bytes = s.MemoryBytes,
                    measured = s.Measured,
                    usage = new { args = s.Usage.Args, output = s.Usage.Output, example_args = s.Usage.ExampleArgs }
                }).ToArray()
            })),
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
