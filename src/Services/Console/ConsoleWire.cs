using System.Text.Json.Nodes;

namespace Windlet.Services.Console;

/// <summary>
/// One turn of the Console, as the page sends it. The page keeps the conversation and sends it whole with every turn; this host
/// keeps nothing of it between turns.
/// </summary>
public sealed class ConsoleTurn
{
    /// <summary>The conversation so far, oldest first, exactly as the last turn's <c>items</c> events gave it.</summary>
    public List<ConsoleItem> Items { get; set; } = [];

    /// <summary>What the person just said. Empty on the turn that opens a conversation: the Console speaks first.</summary>
    public string? Say { get; set; }

    /// <summary>The person's answer to the command the Console is waiting on: the last item, a step with no answer yet.</summary>
    public ConsoleDecision? Decision { get; set; }

    /// <summary>The page the person is on as this turn starts, so "this order" means that page.</summary>
    public ConsolePage? Page { get; set; }
}

public sealed class ConsolePage
{
    /// <summary>The page's path with its tab as the fragment: /accounts/{id}/orders/{order}#stats. Only matched against the site's routes.</summary>
    public string? Path { get; set; }
}

/// <summary>One entry of the conversation: something the person said, the Console's words, or a step it took.</summary>
public sealed class ConsoleItem
{
    public const string Said = "said", Reply = "reply", Step = "step";

    public string Kind { get; set; } = string.Empty;
    public string? Text { get; set; }
    public string? Id { get; set; }
    public string? Tool { get; set; }
    public JsonObject? Args { get; set; }
    /// <summary>What the tool answered, cut to <c>Console:KeptAnswerChars</c>. Null while the step waits for the person.</summary>
    public string? Answer { get; set; }
    /// <summary>What the page shows for a step, in plain words: "Reading the menu", "Sending run-job".</summary>
    public string? Label { get; set; }
    public bool? Ok { get; set; }
}

public sealed class ConsoleDecision
{
    public string Id { get; set; } = string.Empty;
    public bool Allow { get; set; }
}

/// <summary>What the page hears while a turn runs, one server-sent event each.</summary>
public sealed record ConsoleEvent(string Name, object Data);

/// <summary>What one BEST call answered: the HTTP status and the body as the surface wrote it.</summary>
public sealed record BestAnswer(int Status, string Body)
{
    public bool Ok => Status is >= 200 and < 300;
}
