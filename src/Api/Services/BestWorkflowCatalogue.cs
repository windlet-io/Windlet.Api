namespace Windlet.Api.Services;

/// <summary>
/// The published recipes (io.best.agents.workflows): named sequences of catalogue operations, strictly descriptive, the caller
/// driving every step. A step references the live catalogue by its dataschema and never duplicates a schema; a recipe whose
/// commands the host allow-list hides is hidden with them.
/// </summary>
public static class BestWorkflowCatalogue
{
    private sealed record Step(string Kind, string Schema, string Guidance, bool Optional = false);
    private sealed record Recipe(string Id, string Name, string Description, Step[] Steps);

    private static readonly Recipe[] Recipes =
    [
        new("io.windlet.workflows.run-a-job",
            "Run a job by size",
            "Order a GPU workload from the menu and follow it to its end. The person says what to run (an image and its arguments) and how long it may take; you pick the smallest size whose floors fit it and tell them the price before ordering. Billing is by the second the job ran, at the receipt's price.",
            [
                new("query", "get-menu", "Read the sizes and their prices. Pick the smallest size that is offered and whose device memory fits what the person wants to run; tell them its price per second before you order."),
                new("command", "run-job", "A fresh UUID as CorrelationId (the order's id), TenantId, Size (its name from the menu), Image (the container image), Args when the person gave any, DeadlineSeconds when they bounded it. The 201 acknowledges; the order's facts follow on the account's event stream under this CorrelationId, and get-orders shows its phase."),
                new("query", "get-orders", "Read the order by its id until phase is ended: outcome says finished, failed, stopped or lost, and reason says why when it did not finish. Or open the event stream filtered to the CorrelationId and read JobStarted, JobFinished, JobFailed or JobStopped as they come."),
                new("query", "get-job-logs", "To show what the job writes: order = its id, wait_seconds = 25 to follow, then after = the answer's next for the lines that follow, until complete is true. from = end reads the last lines instead. The job's own output is the person's; it is kept 7 days after the job ends.", Optional: true),
                new("query", "get-job-stats", "To show what the job did with its device: utilisation, memory against the total, power, temperature and the energy used over the run, as a summary and a series, with the seconds billed and their cost.", Optional: true),
                new("command", "stop-job", "Only when the person asks to stop it, or it runs past what they expected: CorrelationId = the order's id, TenantId. Its JobStopped follows.", Optional: true),
                new("query", "get-usage", "What the job cost: the seconds it ran at the receipt's price, and the account's totals and cap.", Optional: true)
            ]),
        new("io.windlet.workflows.connect-a-node",
            "Connect a machine as a node",
            "Register a machine of the person's as a node of their account, so the platform can place orders on it. The key the registration answers is the node's own, shown once: the person gives it to the machine's operator, never to you. Only the signed-in person may register a node.",
            [
                new("command", "register-node", "The person sends it themselves, signed in: TenantId and Name (one word: lowercase letters, digits, hyphens). The 201 answers the node's key once, in answer.access_token; it is never shown again."),
                new("query", "get-nodes", "The node appears as registered; once its readings arrive it is up, and get-node shows the workloads placed on it.")
            ]),
        new("io.windlet.workflows.revoke-this-agent",
            "Revoke this agent's key",
            "Use when the person says to disconnect you, or to end this agent's access: what ends is the agent's key, not the person's own session on the site. A new key always needs the person: registering again, approved on the activation page, or one minted on their account page.",
            [
                new("command", "revoke-api-key", "TenantId = this account. The key stops opening the account at once; the event stream open under it ends.")
            ]),
        // The admin lane's (spec#129): published on the platform tenant's route to the credential that may send their commands.
        new("io.windlet.workflows.approve-an-admin-agent",
            "Approve an administrator's agent",
            "The administrator, signed in on the admin site, approves the agent that asked for an admin key with the code it showed them. Approving gives the agent an administrator's credential on the admin lane, acting as them, and replaces the admin key their last agent held. Only the administrator in person approves or denies: an agent never does.",
            [
                new("query", "get-admin-registration", "userCode = the code the agent showed, XXXX-XXXX: the agent's label, when the request expires and its registrationId. A code that names no live pending request is not found, and five wrong codes in fifteen minutes refuse the administrator for the window."),
                new("command", "approve-admin-registration", "CorrelationId = the registrationId, UserCode = the same code; the approver is the administrator's own credential. The 201 comes once the request has left pending, and the agent's next poll of the token endpoint collects its admin key."),
                new("command", "deny-admin-registration", "Instead of approving, when the administrator does not recognise the agent: CorrelationId, UserCode and, when they gave one, Reason. The agent's next poll is refused.", Optional: true)
            ]),
        new("io.windlet.workflows.revoke-this-admin-agent",
            "Revoke this administrator's agent key",
            "Use when the administrator says to disconnect you, or to end their admin agent's access: what ends is the admin key, not the administrator's own session on the admin site. A new admin key always needs the administrator to approve an agent again, in person.",
            [
                new("command", "revoke-admin-key", "No field is needed: the administrator is the credential's own. The key stops opening the admin lane from the next call, this agent's own included: tell the administrator it is done, and make no further call with it.")
            ])
    ];

    /// <summary>The recipes whose every command the host exposes.</summary>
    private static IEnumerable<Recipe> Published(Func<string, bool>? commandAllowed) =>
        Recipes.Where(r => commandAllowed is null || r.Steps.Where(s => s.Kind == "command").All(s => commandAllowed(s.Schema)));

    public static object[] BuildIndex(Func<string, bool>? commandAllowed = null) =>
        Published(commandAllowed).Select(r => (object)new { id = r.Id, name = r.Name, description = r.Description }).ToArray();

    public static object? BuildRecipe(string id, string baseUrl, Func<string, bool>? commandAllowed = null)
    {
        var recipe = Published(commandAllowed).FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase));
        if (recipe is null) return null;
        return new
        {
            id = recipe.Id,
            name = recipe.Name,
            description = recipe.Description,
            steps = recipe.Steps.Select(s =>
            {
                var step = new Dictionary<string, object>
                {
                    ["kind"] = s.Kind,
                    ["dataschema"] = $"{baseUrl}/{(s.Kind == "command" ? "commands" : "queries")}/{s.Schema}/1.0",
                    ["guidance"] = s.Guidance
                };
                if (s.Optional) step["optional"] = true;
                return step;
            }).ToArray()
        };
    }

    public static IReadOnlyDictionary<string, string[]> WorkflowsByCommand { get; } = BuildLookup("command", Recipes);
    public static IReadOnlyDictionary<string, string[]> WorkflowsByQuery { get; } = BuildLookup("query", Recipes);

    /// <summary>The recipes an operation is a step of, among those published to this caller: a link it can follow.</summary>
    public static IReadOnlyDictionary<string, string[]> WorkflowsBy(string kind, Func<string, bool> commandAllowed) => BuildLookup(kind, Published(commandAllowed));

    private static Dictionary<string, string[]> BuildLookup(string kind, IEnumerable<Recipe> recipes) =>
        recipes.SelectMany(r => r.Steps.Where(s => s.Kind == kind).Select(s => (s.Schema, r.Id)))
            .GroupBy(x => x.Schema, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Select(x => x.Id).Distinct().ToArray(), StringComparer.OrdinalIgnoreCase);
}
