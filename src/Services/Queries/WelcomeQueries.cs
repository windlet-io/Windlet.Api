using Contracts;

namespace Services.Queries;

/// <summary>
/// The two queries of the welcome an assistant gives right after it signs a person in (io.synion.workflows.welcome, after
/// get-tenant-profile has said what the account made). <c>get-sample</c> is the suggestion that ends it: the one line to
/// start with, or the guided start. <c>tutorial-wizard</c> is the guided start: the fixed questions, in order, each with its
/// options and the input it fills, so every assistant asks the same ones in the same way; the answers are the brief of a
/// tutorial, which produce-a-tutorial then makes.
/// </summary>
public static class WelcomeQueries
{
    /// <summary>The suggestion that ends every welcome.</summary>
    public const string Suggestion = "Say 'make a tutorial of <your page>', or tell me if you'd like me to guide you with a few questions.";

    public static void RegisterWith(QueryEndpoint endpoint, IDataReader? reader = null)
    {
        endpoint.Register(new QueryRegistration(
            Schema: "get-sample",
            Version: "1.0",
            Description: "The suggestion that ends the welcome: say it to the person as it is. 'make a tutorial of <your page>' starts " +
                         "produce-a-tutorial; if they ask to be guided instead, read tutorial-wizard.",
            ParametersSchema: """
                {
                  "description": "The suggestion that ends the welcome. Takes no parameters.",
                  "parameters": { "type": "object", "properties": {} },
                  "response": {
                    "type": "object",
                    "required": ["suggestion", "start", "guided"],
                    "properties": {
                      "suggestion": { "type": "string", "description": "Say this to the person as it is." },
                      "start":      { "type": "string", "description": "The one line to start with: a tutorial of the page they name (produce-a-tutorial)." },
                      "guided":     { "type": "string", "description": "The query to read when they ask to be guided." }
                    }
                  }
                }
                """,
            Execute: (_, _) => Task.FromResult(QueryResult.Ok(new { suggestion = Suggestion, start = "make a tutorial of <your page>", guided = "tutorial-wizard" }))));

        endpoint.Register(new QueryRegistration(
            Schema: "tutorial-wizard",
            Version: "1.0",
            Description: "USE THIS WHEN the person asks to be guided (\"guide me\"): the questions to ask them, one at a time, each with its options. " +
                         "Their answers are the brief of a tutorial, which produce-a-tutorial then makes.",
            ParametersSchema: """
                {
                  "description": "The guided start. Takes no parameters.",
                  "parameters": { "type": "object", "properties": {} },
                  "response": {
                    "type": "object",
                    "required": ["questions", "how", "then"],
                    "properties": {
                      "questions": {
                        "type": "array",
                        "description": "In the order to ask them.",
                        "items": {
                          "type": "object",
                          "required": ["id", "ask", "fills"],
                          "properties": {
                            "id":      { "type": "string" },
                            "ask":     { "type": "string", "description": "The question, as you put it to the person." },
                            "options": { "type": "array", "items": { "type": "string" }, "description": "The options to offer; any answer of their own is fine too." },
                            "default": { "type": ["string", "null"], "description": "What to use when they have no preference." },
                            "fills":   { "type": "string", "description": "The input the answer becomes." }
                          }
                        }
                      },
                      "answered": {
                        "type": "array",
                        "description": "What the account has already decided, so it is NOT asked: take each as the answer, and say it in one line (e.g. which project the video goes in).",
                        "items": { "type": "object", "properties": { "id": { "type": "string" }, "answer": { "type": "string" }, "projectId": { "type": ["string", "null"] }, "note": { "type": "string" } } }
                      },
                      "how":  { "type": "string", "description": "How to ask them." },
                      "then": { "type": "string", "description": "What to do with the answers." }
                    }
                  }
                }
                """,
            Execute: async (tenantId, _) => QueryResult.Ok(await WizardFor(reader, tenantId))));
    }

    /// <summary>
    /// The guided start for THIS account (2026-10-15, Sudio.Docs#66): the project first, offered by name with New project, the account's
    /// default as the answer when it has one; then the fixed questions. A store that cannot be read leaves the project question with
    /// New project alone: the start is never refused for it.
    /// </summary>
    private static async Task<object> WizardFor(IDataReader? reader, string tenantId)
    {
        var names = new List<string>();
        Contracts.Model.Composing.ProjectDto? chosen = null;
        if (reader is not null)
        {
            var (ok, projects) = await reader.TryGetProjectsAsync(tenantId, "active", 50);
            if (ok) names.AddRange(projects.Select(p => p.Name).Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase));
            var (found, profile) = await reader.TryGetUserProfileAsync(tenantId);
            if (found) chosen = await TenantProfileQueries.DefaultProjectAsync(reader, tenantId, profile);
        }
        // The account's default is an ANSWER, not a question (the structural fix: on 2026-10-15 a director told "do not ask" still asked
        // to confirm it): the question is left out, and the default is handed over as decided.
        if (chosen is not null)
            return new
            {
                questions = Questions,
                answered = new object[] { new { id = "project", answer = chosen.Name, projectId = chosen.Id,
                    note = $"The account's default project. Use it without asking - unless the request names another platform: then the project of that name (list-projects), or a new one for it (start-project) when the account has none. Say in one line which project you used." } },
                how = How, then = Then
            };
        var project = new
        {
            id = "project",
            ask = "Which project should the video go in?",
            options = names.Append(NewProject).ToArray(),
            @default = (string?)null,
            fills = "the project the production starts in: its id from list-projects, or start-project for New project. Offer, in the same question, to use it every time; if they say yes, send set-default-project with its id."
        };
        return new { questions = new object[] { project }.Concat(Questions).ToArray(), answered = Array.Empty<object>(), how = How, then = Then };
    }

    private const string NewProject = "New project";

    /// <summary>
    /// The guided start. Each question fills an input the lanes take: the page and the steps are the recording, the
    /// audience and the outcome are the script's Intent, then its Language, and the look and sound are the tone, the
    /// voice and the card's look. Nothing about length: the script writer takes none.
    /// </summary>
    private static readonly object[] Questions =
        [
            new { id = "page", ask = "Which page should the tutorial start on - its public https address - and is it behind a sign-in?", options = Array.Empty<string>(), @default = (string?)null,
                  fills = "record-walkthrough's StartUrl; sign-in-for-a-recording first when the page is behind a sign-in" },
            new { id = "steps", ask = "What should the viewer see, step by step: the pages to open and what to click?", options = new[] { "you work it out from the page" }, @default = (string?)null,
                  fills = "record-walkthrough's Steps" },
            new { id = "audience", ask = "Who is it for?", options = new[] { "new users", "customers", "colleagues", "developers", "someone else" }, @default = (string?)null,
                  fills = "draft-script's Intent: who the video is for" },
            new { id = "outcome", ask = "What should they be able to do or understand at the end?", options = Array.Empty<string>(), @default = (string?)null,
                  fills = "draft-script's Intent: what they should be able to do or understand" },
            new { id = "language", ask = "Which language?", options = new[] { "English", "another" }, @default = (string?)"English",
                  fills = "draft-script's Language" },
            new { id = "style", ask = "How should it look and sound?", options = new[] { "your choice: clear and friendly, a clean look, a neutral voice, no music", "warm", "formal", "dark, for developers" }, @default = (string?)"your choice",
                  fills = "draft-script's Tone, narrate-script's voice and the card's look" }
        ];

    private const string How = "FIRST take what the person has already said - in their request, or earlier in the conversation - as answered: the site, the flow, who it is for, the language. " +
              "Ask ONLY the questions still open, ONE AT A TIME, in this order, offering the options and accepting any answer of their own. " +
              "What answered holds is decided: never ask it. " +
              "Then recap the answers in one message and start when they say yes.";

    private const string Then = "Follow io.synion.workflows.produce-a-tutorial with these answers as its brief (record-brief's Request, in the person's words).";
}
