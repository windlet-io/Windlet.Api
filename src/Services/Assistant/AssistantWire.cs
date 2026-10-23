using System.Text.Json.Nodes;

namespace Services.Assistant;

/// <summary>
/// One turn of the studio assistant, as the page sends it (2026-09-25). The page keeps the conversation (the owner's choice:
/// in the browser, so it survives every page change and a reload in the tab) and sends it whole with every turn; this host
/// keeps nothing between turns.
/// </summary>
public sealed class AssistantTurn
{
    /// <summary>The conversation so far, oldest first, exactly as the last turn's <c>items</c> events gave it.</summary>
    public List<AssistantItem> Items { get; set; } = [];

    /// <summary>What the person just said. Empty on the turn that opens a conversation: the assistant starts with the welcome.</summary>
    public string? Say { get; set; }

    /// <summary>The person's answer to the command the assistant is waiting on: the last item, a step with no answer yet.</summary>
    public AssistantDecision? Decision { get; set; }

    /// <summary>A file the person attached on the page with what they said (2026-09-27): its name, type and size. The bytes stay
    /// in the browser until the assistant has declared the asset; the page then uploads them itself.</summary>
    public List<AssistantFile>? Files { get; set; }

    /// <summary>"bypass" when the person chose Bypass permissions in the console (2026-10-01): a command with an impact goes out
    /// without their Allow, except one its schema calls irreversible. Anything else, or nothing, is Allow, the default.</summary>
    public string? Permissions { get; set; }

    /// <summary>Where the person is (2026-10-05): the page the console is open on. "This production", "this storyboard", "this project"
    /// mean that page; without it the assistant asked which. Since 2026-10-09 its path is all that is read (<see cref="PageContext"/>).</summary>
    public AssistantPage? Page { get; set; }

    /// <summary>
    /// A turn the page opens itself (2026-10-22, Sudio.Docs#140): what happened that the director goes on from, in the page's words —
    /// the person handed over the session it was waiting for, the video it is making waits for a voice. Never the person's words, and
    /// only on a turn with nothing said.
    /// </summary>
    public string? Note { get; set; }
}

/// <summary>The page the console is open on: its path on the site with the tab it is on as the fragment (/…/productions/{id}#storyboard),
/// and the ids its address names, which older pages sent and the path now gives.</summary>
public sealed class AssistantPage
{
    public string? Path { get; set; }
    public string? ProjectId { get; set; }
    public string? ProductionId { get; set; }
}

/// <summary>What the page knows about an attached file before it is uploaded.</summary>
public sealed class AssistantFile
{
    public string Name { get; set; } = string.Empty;
    public string ContentType { get; set; } = string.Empty;
    public long Bytes { get; set; }
}

/// <summary>One entry of the conversation: something the person said, the assistant's words, or a step it took.</summary>
public sealed class AssistantItem
{
    public const string Said = "said", Reply = "reply", Step = "step", Note = "note";

    /// <summary>
    /// <c>said</c> (the person) | <c>reply</c> (the assistant's words) | <c>step</c> (a tool call and, once it has one, its answer) |
    /// <c>note</c> (a line the page wrote, 2026-10-22: what happened to what the conversation started — the recording ready, the voice spoken).
    /// </summary>
    public string Kind { get; set; } = string.Empty;
    public string? Text { get; set; }
    public string? Id { get; set; }
    public string? Tool { get; set; }
    public JsonObject? Args { get; set; }
    /// <summary>What the tool answered, cut to <c>Assistant:KeptAnswerChars</c>. Null while the step waits for the person.</summary>
    public string? Answer { get; set; }
    /// <summary>What the page shows for a step, in plain words: "Reading the welcome workflow", "Sending start-project".</summary>
    public string? Label { get; set; }
    public bool? Ok { get; set; }
    /// <summary>On something the person said: the file they attached with it.</summary>
    public List<AssistantFile>? Files { get; set; }
}

public sealed class AssistantDecision
{
    public string Id { get; set; } = string.Empty;
    public bool Allow { get; set; }
    /// <summary>On an upload step: whether the page put the bytes where the assistant declared them, and if not, why.</summary>
    public bool? Uploaded { get; set; }
    public string? Error { get; set; }
    /// <summary>On an upload step for several files (2026-10-16, Sudio.Docs#118): how each went, by asset; Uploaded is whether all did.</summary>
    public List<AssistantUpload>? Uploads { get; set; }
}

/// <summary>One file of a several-file upload, as the page answers it: the asset it was declared into, whether its bytes are there, and if not, why.</summary>
public sealed class AssistantUpload
{
    public string AssetId { get; set; } = string.Empty;
    public bool Ok { get; set; }
    public string? Error { get; set; }
}

/// <summary>What the page hears while a turn runs, one server-sent event each. The names are Synion's, never a provider's.</summary>
public sealed record AssistantEvent(string Name, object Data);
