using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace Services.Assistant;

/// <summary>
/// The studio assistant's tools: best-mcp's generic ones, so the assistant on the page does exactly what a person's local
/// assistant does, read from the same catalogues and recipes. Nothing here describes Synion's behaviour: the workflows do.
/// </summary>
public static class AssistantTools
{
    public const string GetWorkflows = "get_workflows";
    public const string GetCommandCatalogue = "get_command_catalogue";
    public const string GetCommandSchema = "get_command_schema";
    public const string SendCommand = "send_command";
    public const string GetQueryCatalogue = "get_query_catalogue";
    public const string GetQuerySchema = "get_query_schema";
    public const string ExecuteQuery = "execute_query";
    /// <summary>The one tool that is not a BEST call (2026-09-25): a bounded pause, so the director keeps going while something
    /// it started is being made instead of stopping to say so. It touches nothing.</summary>
    public const string Wait = "wait";
    public const int MaxWaitSeconds = 60;
    /// <summary>
    /// The longest one wait WATCHING an asset holds the turn (2026-10-16, Sudio.Docs#49): it returns as soon as the asset is made, so it may
    /// be long; past this the person hears where it stands and the director waits again.
    /// </summary>
    public const int MaxWatchSeconds = 120;
    /// <summary>How often a watched asset is read: server-side, no model call, nothing sent to the page.</summary>
    public const int WatchEverySeconds = 3;
    /// <summary>The other tool that is not a BEST call (2026-09-28): a question with a few known answers, which the page shows
    /// as buttons so the person answers with a tap (or in their own words). It ends the turn: the pick is their next message.</summary>
    public const string OfferChoices = "offer_choices";
    public const int MaxChoices = 6;
    /// <summary>The third (2026-10-09, Synion.Docs#86): the page the person is on and what can be done there now, read as they read it.
    /// The host gives its answer at the start of every turn; the model asks again after it changed something.</summary>
    public const string GetContext = "get_context";

    private const string NoArguments = """{"type":"object","properties":{},"additionalProperties":false}""";
    /// <summary>Where a BEST call goes (Synion.Docs#94): the page's account unless the model names one of the person's workspaces.</summary>
    private const string AccountArgument = """{"type":"object","properties":{"route":{"type":"string","description":"The route to act on: leave it out for the account the person's page is on; a shared workspace's id (list-workspaces names them, with the person's role there) for that workspace's route. A command or query an answer says is sent or read on a workspace's route goes there with this."}},"additionalProperties":false}""";
    private const string SchemaArguments = """{"type":"object","properties":{"schema":{"type":"string","description":"The schema name from the catalogue."},"version":{"type":"string","description":"Defaults to 1.0."},"route":{"type":"string","description":"The route to act on: leave it out for the account the person's page is on; a shared workspace's id (list-workspaces names them, with the person's role there) for that workspace's route. A command or query an answer says is sent or read on a workspace's route goes there with this."}},"required":["schema"],"additionalProperties":false}""";

    public static readonly IList<AITool> All =
    [
        Declare(GetWorkflows,
            "Sudio's workflows: with no id, the list; with an id, that recipe's steps in order. Follow a recipe step by step.",
            """{"type":"object","properties":{"id":{"type":"string","description":"A workflow id from the list, e.g. io.synion.workflows.welcome. Omit it for the list."}},"additionalProperties":false}"""),
        Declare(GetCommandCatalogue, "Every command you can send as the person, what it does, and the ones with an impact. On a shared workspace's route, name it: what may be sent differs by route and by the person's role there.", AccountArgument),
        Declare(GetCommandSchema, "One command's JSON schema. Read it before you send that command the first time.", SchemaArguments),
        Declare(SendCommand,
            "Send one command as the person. TenantId is filled in, and so is every new id the schema says you mint (a fresh CorrelationId or AssetId): leave those out and use the ids the answer gives. An id that names something that exists is yours to give. A command with an impact waits for the person to allow it on the page.",
            """{"type":"object","properties":{"schema":{"type":"string"},"version":{"type":"string","description":"Defaults to 1.0."},"data":{"type":"object","description":"The command's payload, as its schema says."},"route":{"type":"string","description":"The route to act on: leave it out for the account the person's page is on; a shared workspace's id (list-workspaces names them, with the person's role there) for that workspace's route. A command or query an answer says is sent or read on a workspace's route goes there with this."}},"required":["schema","data"],"additionalProperties":false}"""),
        Declare(GetQueryCatalogue, "Every query you can run as the person, and what each answers.", AccountArgument),
        Declare(GetQuerySchema, "One query's parameters and answer.", SchemaArguments),
        Declare(Wait,
            "Wait for something you started that is still being made: a recording, a script, a take, a storyboard, a render. With assetId it WATCHES that asset and returns as soon as it is made (or failed), with its get-asset answer: one wait instead of waiting and reading again and again.",
            """{"type":"object","properties":{"seconds":{"type":"integer","minimum":1,"maximum":120,"description":"The longest to wait: with assetId, up to 120 (it returns as soon as the asset is made); without, what the answer you are waiting on suggests (retryAfterSeconds), else 10 to 30, at most 60."},"assetId":{"type":"string","description":"The asset being made (asset://render/{id}, asset://storyboard/{id}, asset://capture/{id}...): the wait ends when it leaves pending, with get-asset's answer."},"route":{"type":"string","description":"The route the asset is on, when it is a shared workspace's: as for execute_query."}},"required":["seconds"],"additionalProperties":false}"""),
        Declare(ExecuteQuery,
            "Run one query as the person, with the parameters its schema names.",
            """{"type":"object","properties":{"schema":{"type":"string"},"parameters":{"type":"object","description":"Name to value, as the query's schema says.","additionalProperties":{"type":["string","number","boolean"]}},"route":{"type":"string","description":"The route to act on: leave it out for the account the person's page is on; a shared workspace's id (list-workspaces names them, with the person's role there) for that workspace's route. A command or query an answer says is sent or read on a workspace's route goes there with this."}},"required":["schema"],"additionalProperties":false}"""),
        Declare(GetContext,
            "The page the person is on: the account it is in (account: their own, or a shared workspace with their role there and their own route), what it is of, the tab they are on, how each part stands, the actions it offers now, the workflows that fit it, and who else is on it (others). Given at the start of every turn; ask again after you changed something.",
            NoArguments),
        Declare(OfferChoices,
            "Ask the person to pick between a few known things (a project, a look, a voice, a language, an option a workflow lists): the page shows the options as buttons. Ends your turn; their pick, or their own words, is their next message.",
            """{"type":"object","properties":{"question":{"type":"string","maxLength":200,"description":"The question, in one line."},"options":{"type":"array","minItems":2,"maxItems":6,"items":{"type":"string","maxLength":80},"description":"Two to six options, short, as the person should read them."}},"required":["question","options"],"additionalProperties":false}"""),
    ];

    private static AITool Declare(string name, string description, string schema) =>
        AIFunctionFactory.CreateDeclaration(name, description, JsonDocument.Parse(schema).RootElement.Clone());

    /// <summary>
    /// The account a BEST call goes to (Synion.Docs#94): the one the model names — the person's own or a shared workspace's id, in
    /// the shape ids have — else the page's. Whether the person may act there is the edge's to say, with their own credential.
    /// </summary>
    public static string? Account(JsonObject args, string pageAccount)
    {
        if (Text(args, "route") is not { } named) return pageAccount;
        var id = named.Trim().ToLowerInvariant();
        // The route's path is the same route (2026-10-14: the director named the workspace as "tenants/{id}", as the BEST surface
        // writes it, was refused, left the route out and was refused on the person's own account): the id after its last tenants/.
        var at = id.LastIndexOf(RoutePrefix, StringComparison.Ordinal);
        if (at >= 0) id = id[(at + RoutePrefix.Length)..].Split('/')[0];
        // A route that is given but is no account id is refused, never read as "the page": work must not land on the wrong account.
        // Only the id's own shape (with dashes), written back as ids are kept: one account is one route, one flow.
        return Guid.TryParseExact(id, "D", out var account) ? account.ToString("D") : null;
    }

    private const string RoutePrefix = "tenants/";

    /// <summary>What the director is told when the route it named is no account id: what to send instead, never to drop it.</summary>
    public const string NotARoute = "route must name an account by its id, as list-workspaces gives it (workspaceId, 36 characters with dashes): send it again with that id as route. Nothing was sent.";

    /// <summary>What the page shows for a step, in plain words.</summary>
    public static string Label(string tool, JsonObject args)
    {
        var schema = Text(args, "schema");
        return tool switch
        {
            GetWorkflows => Text(args, "id") is { } id ? $"Reading the {WorkflowName(id)} workflow" : "Reading the workflows",
            GetCommandCatalogue => "Reading the commands",
            GetCommandSchema => $"Reading {schema}",
            SendCommand => $"Sending {schema}",
            GetQueryCatalogue => "Reading the queries",
            GetQuerySchema => $"Reading {schema}",
            ExecuteQuery => $"Asking {schema}",
            Wait => Text(args, "assetId") is { Length: > 0 } ? $"Waiting for it to be made (up to {WatchSeconds(args)} s)" : $"Waiting {Seconds(args)} s",
            OfferChoices => "Asking you to choose",
            GetContext => "Reading the page",
            _ => tool
        };
    }

    public const int MaxQuestionChars = 200, MaxChoiceChars = 80;

    /// <summary>The options offered, two to <see cref="MaxChoices"/> non-empty ones; fewer than two is no choice at all.</summary>
    public static string[] Choices(JsonObject args)
    {
        var options = (args["options"] as JsonArray ?? [])
            .Select(o => o is JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim() : "")
            .Where(s => s.Length > 0).Distinct().Take(MaxChoices).ToArray();
        return options.Length >= 2 ? options : [];
    }

    /// <summary>What the page will draw, or why not: the bounds the declaration promises are held here, since a function call's
    /// arguments are not checked against its schema anywhere else, and the step keeps the NORMALISED question and options
    /// (trimmed, distinct, at most six) so the page never sees what this refused or dropped.</summary>
    public static string? NormaliseChoices(JsonObject args)
    {
        var question = Text(args, "question");
        var options = Choices(args);
        if (question is null || question.Contains('\n') || question.Length > MaxQuestionChars || options.Length == 0 || options.Any(o => o.Length > MaxChoiceChars))
            return $"A question in one line (at most {MaxQuestionChars} characters) and two to six options of at most {MaxChoiceChars} characters each.";
        args["question"] = question;
        args["options"] = new JsonArray(options.Select(o => (JsonNode?)JsonValue.Create(o)).ToArray());
        return null;
    }

    /// <summary>The longest a watching wait holds the turn, within 1 and <see cref="MaxWatchSeconds"/>.</summary>
    public static int WatchSeconds(JsonObject args) =>
        Math.Clamp(args["seconds"] is JsonValue v && v.TryGetValue<int>(out var s) ? s : args["seconds"] is JsonValue d && d.TryGetValue<double>(out var f) ? (int)f : MaxWatchSeconds, 1, MaxWatchSeconds);

    /// <summary>The pause the model asked for, within 1 and <see cref="MaxWaitSeconds"/>.</summary>
    public static int Seconds(JsonObject args) =>
        Math.Clamp(args["seconds"] is JsonValue v && v.TryGetValue<int>(out var s) ? s : args["seconds"] is JsonValue d && d.TryGetValue<double>(out var f) ? (int)f : 10, 1, MaxWaitSeconds);

    /// <summary>
    /// The schema's NAME, where the model gave its address (2026-10-05): a workflow step names its schema by URL, and the model
    /// sent "http://…/commands/rehearse-walkthrough/1.0" as the name, was refused twice and told the person the studio would not
    /// take the command. What follows /commands/ or /queries/ is the name; a version after it is the version, unless one was given.
    /// </summary>
    public static void NameTheSchema(JsonObject args)
    {
        if (args["schema"] is not JsonValue v || !v.TryGetValue<string>(out var given) || !given.Contains('/')) return;
        var parts = given.Split('?', '#')[0].Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        // The name is what follows the catalogue it is in: nothing else in an address is taken for one (a host, a tenant).
        var at = Array.FindLastIndex(parts, p => p is "commands" or "queries") + 1;
        if (at == 0 || at >= parts.Length || !char.IsAsciiLetterLower(parts[at][0]) || !parts[at].All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-')) return;
        args["schema"] = parts[at];
        if (at + 1 < parts.Length && parts[at + 1].All(c => char.IsAsciiDigit(c) || c == '.') && Text(args, "version") is null) args["version"] = parts[at + 1];
    }

    public static string? Text(JsonObject args, string name) =>
        args[name] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null;

    private static string WorkflowName(string id) => id[(id.LastIndexOf('.') + 1)..].Replace('-', ' ');
}
