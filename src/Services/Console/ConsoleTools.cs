using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace Windlet.Services.Console;

/// <summary>
/// The Console's tools: best-mcp's generic ones, so the Console on the page does what a person's own assistant does, read from the
/// same catalogues and recipes. Nothing here describes Windlet's behaviour: the workflows and the schema descriptions do.
/// </summary>
public static class ConsoleTools
{
    public const string GetWorkflows = "get_workflows";
    public const string GetCommandCatalogue = "get_command_catalogue";
    public const string GetCommandSchema = "get_command_schema";
    public const string SendCommand = "send_command";
    public const string GetQueryCatalogue = "get_query_catalogue";
    public const string GetQuerySchema = "get_query_schema";
    public const string ExecuteQuery = "execute_query";
    /// <summary>The one tool that is not a BEST call: a bounded pause, so the Console keeps going while an order it placed is
    /// pulling or running instead of stopping to say so. It touches nothing.</summary>
    public const string Wait = "wait";
    public const int MaxWaitSeconds = 60;
    /// <summary>The page the person is on, as get-page-context answers it for the path the page sent with this turn.</summary>
    public const string GetContext = "get_context";

    private const string NoArguments = """{"type":"object","properties":{},"additionalProperties":false}""";
    private const string SchemaArguments = """{"type":"object","properties":{"schema":{"type":"string","description":"The schema name from the catalogue."},"version":{"type":"string","description":"Defaults to 1.0."}},"required":["schema"],"additionalProperties":false}""";

    public static readonly IList<AITool> All =
    [
        Declare(GetContext,
            "The page the person is on: what it shows, the actions it offers now, what only they do there and the workflows that fit it. It comes with each turn; read it again after you changed something.",
            NoArguments),
        Declare(GetWorkflows,
            "Windlet's workflows: with no id, the list; with an id, that recipe's steps in order. Follow a recipe step by step.",
            """{"type":"object","properties":{"id":{"type":"string","description":"A workflow id from the list, e.g. io.windlet.workflows.run-a-job. Omit it for the list."}},"additionalProperties":false}"""),
        Declare(GetCommandCatalogue, "Every command you can send as the person, what it does, and the ones with an impact.", NoArguments),
        Declare(GetCommandSchema, "One command's JSON schema. Read it before you send that command the first time.", SchemaArguments),
        Declare(SendCommand,
            "Send one command as the person. TenantId when none is given, and a missing CorrelationId the schema asks for, are filled in. A command with an impact waits for the person to allow it on the page.",
            """{"type":"object","properties":{"schema":{"type":"string"},"version":{"type":"string","description":"Defaults to 1.0."},"data":{"type":"object","description":"The command's payload, as its schema says."}},"required":["schema","data"],"additionalProperties":false}"""),
        Declare(GetQueryCatalogue, "Every query you can run as the person, and what each answers.", NoArguments),
        Declare(GetQuerySchema, "One query's parameters and answer.", SchemaArguments),
        Declare(Wait,
            "Wait before checking again, for something still under way: an order queued, pulling or running.",
            """{"type":"object","properties":{"seconds":{"type":"integer","minimum":1,"maximum":60,"description":"How long; 10 to 30 unless an answer suggests otherwise."}},"required":["seconds"],"additionalProperties":false}"""),
        Declare(ExecuteQuery,
            "Run one query as the person, with the parameters its schema names.",
            """{"type":"object","properties":{"schema":{"type":"string"},"parameters":{"type":"object","description":"Name to value, as the query's schema says.","additionalProperties":{"type":["string","number","boolean"]}}},"required":["schema"],"additionalProperties":false}"""),
    ];

    private static AITool Declare(string name, string description, string schema) =>
        AIFunctionFactory.CreateDeclaration(name, description, JsonDocument.Parse(schema).RootElement.Clone());

    /// <summary>What the page shows for a step, in plain words.</summary>
    public static string Label(string tool, JsonObject args)
    {
        var schema = Text(args, "schema");
        return tool switch
        {
            GetContext => "Reading this page",
            GetWorkflows => Text(args, "id") is { } id ? $"Reading the {WorkflowName(id)} workflow" : "Reading the workflows",
            GetCommandCatalogue => "Reading the commands",
            GetCommandSchema => $"Reading {schema}",
            SendCommand => $"Sending {schema}",
            GetQueryCatalogue => "Reading the queries",
            GetQuerySchema => $"Reading {schema}",
            ExecuteQuery => $"Asking {schema}",
            Wait => $"Waiting {Seconds(args)} s",
            _ => tool
        };
    }

    /// <summary>The pause the model asked for, within 1 and <see cref="MaxWaitSeconds"/>.</summary>
    public static int Seconds(JsonObject args) =>
        Math.Clamp(args["seconds"] is JsonValue v && v.TryGetValue<int>(out var s) ? s : args["seconds"] is JsonValue d && d.TryGetValue<double>(out var f) ? (int)f : 10, 1, MaxWaitSeconds);

    public static string? Text(JsonObject args, string name) =>
        args[name] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null;

    private static string WorkflowName(string id) => id[(id.LastIndexOf('.') + 1)..].Replace('-', ' ');
}
