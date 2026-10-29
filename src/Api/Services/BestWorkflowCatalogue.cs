namespace Windlet.Api.Services;

/// <summary>
/// The published recipes (io.best.agents.workflows): named sequences of catalogue operations, strictly descriptive, the caller
/// driving every step. A step references the live catalogue by its dataschema and never duplicates a schema; a recipe whose
/// commands the host allow-list hides, or whose queries this host does not answer (get-registry without a registry), is hidden with them.
/// </summary>
public static class BestWorkflowCatalogue
{
    private sealed record Step(string Kind, string Schema, string Guidance, bool Optional = false);
    private sealed record Recipe(string Id, string Name, string Description, Step[] Steps);

    private static readonly Recipe[] Recipes =
    [
        new("io.windlet.workflows.run-a-job",
            "Run a job by size",
            "Order a GPU workload from the menu and follow it to its end. The person says what to run (an image and its arguments) and how long it may take; you pick the smallest size whose floors fit it and tell them the price before ordering. Billing is by the second the job ran, at the receipt's price. A job runs in a closed box, with no network and no inbound port: it is a batch whose image holds everything it needs, and its result is what it prints. When the person wants answers from an open model, run-a-model is shorter: a stack needs no image of theirs.",
            [
                new("query", "get-menu", "Read the sizes and their prices. Pick the smallest size that is offered and whose device memory fits what the person wants to run; tell them its price per second before you order."),
                new("command", "run-job", "Before you send it, make sure the image runs in the box: it needs no network (an image that downloads a model or packages at start fails), serves nothing, writes only to /tmp and runs as uid 65534. Where the person has Docker, run it first as the node will, which costs nothing: docker run --rm --network none --read-only --tmpfs /tmp --user 65534:65534 --gpus all <image> <args>. Then: a fresh UUID as CorrelationId (the order's id), TenantId, Size (its name from the menu), Image (the container image, on a public registry such as docker.io, ghcr.io or nvcr.io: one on localhost or a private address is refused; pinned by digest, @sha256:..., when the run must be reproducible), Args (every input in this one order rather than one order each), DeadlineSeconds (always: it caps the cost should the job hang). The 201 acknowledges; the order's facts follow on the account's event stream under this CorrelationId, and get-orders shows its phase."),
                new("query", "get-orders", "Read the order by its id until phase is ended: outcome says finished, failed, stopped or lost, and reason says why when it did not finish. Or open the event stream filtered to the CorrelationId and read JobStarted, JobFinished, JobFailed or JobStopped as they come. Pulling is not billed; running is, from JobStarted. An image's first order on a node downloads every layer the node does not hold, as long as their size needs on that node's link: built on a runtime get-runtimes lists and layered as it says, that is only the image's own layers, several at once; a model image of several GB can still take many minutes, and an hour or more on a slow link when built otherwise. Its share done is in the ImagePulling facts' progress_pct; while it rises, wait. A node gives up a pull that stops moving, or one still pulling at the longest it allows (six hours unless its owner set otherwise), with JobFailed and nothing billed."),
                new("query", "get-job-logs", "To show what the job writes: order = its id, wait_seconds = 25 to follow, then after = the answer's next for the lines that follow, until complete is true. from = end reads the last lines instead. Read the first lines as soon as it runs: a job that fails at once (a missing file, a download refused) says so there, and stop-job ends a run going wrong before it costs more. The job's own output is the person's; it is kept 7 days after the job ends.", Optional: true),
                new("query", "get-job-stats", "To show what the job did with its device: utilisation, memory against the total, power, temperature and the energy used over the run, as a summary and a series, with the seconds billed and their cost. The device memory it used against the size's floor says whether a smaller size would do next time.", Optional: true),
                new("command", "stop-job", "Only when the person asks to stop it, or it runs past what they expected: CorrelationId = the order's id, TenantId. Its JobStopped follows.", Optional: true),
                new("query", "get-usage", "What the job cost: the seconds it ran at the receipt's price, and the account's totals and cap.", Optional: true)
            ]),
        new("io.windlet.workflows.push-and-run-an-image",
            "Push an image to the account's registry and run it",
            "Build the person's job as a container image, keep it in the account's own registry, private to it, and order it by size. Only the account pushes there and only the node its order is placed on pulls it, for that order alone. Built on a runtime the nodes keep and layered as get-runtimes says, a node downloads only its own layers, several at once, instead of the whole image on one connection. The account key is the registry's password: read it from where it is saved, never put it on a command line or in a message. A job has no network and no inbound port, so the image holds everything (the model's weights, the data, every package), and its result is what it prints.",
            [
                new("query", "get-runtimes", "Before writing the Dockerfile: pick the runtime that fits the job's engine and build FROM its from, exactly as given, so a node downloads only the layers built on it. Layer the image as the answer's layering says: every layer at most 1 GB, a large model file split into parts each copied by its own COPY, the weights last. No runtime fits: build on what the job needs, and every layer still at most 1 GB."),
                new("query", "get-registry", "Read the registry's host, the account's namespace (its id) and the login. Build the image so it runs in the box: copy the weights and the data in at build time (pin each download by its checksum), install every package at build time, make what it reads readable by any user, write only to /tmp, print the results to standard output and exit when done. Run it as the node will before pushing, which costs nothing: docker run --rm --network none --read-only --tmpfs /tmp --user 65534:65534 --gpus all <image> <args>. Then log in once with the command the answer gives, the account key piped in on standard input. Tag the image <host>/<namespace>/<repository>:<tag> and push it with the person's own tools (docker, podman, buildah); a tag pushed again moves, and the image it left is deleted at the next clean-up the answer names, so give each build its own tag. Keep it lean: the node downloads every layer it does not hold before the job starts."),
                new("query", "get-menu", "Read the sizes and their prices. Pick the smallest size that is offered and whose device memory fits the image's work; tell the person its price per second before you order."),
                new("command", "run-job", "A fresh UUID as CorrelationId, TenantId, Size, Image = the reference just pushed, <host>/<namespace>/<repository>:<tag> (an image under another account's id is refused), Args with every input in this one order, DeadlineSeconds always, to cap the cost. The 201 acknowledges; the node it is placed on pulls it from the registry."),
                new("query", "get-orders", "Read the order by its id until phase is ended: pulling while the node fetches the image (not billed; the first order on a node downloads every layer the node does not hold, as long as their size needs on that node's link: built on a runtime it keeps and layered as get-runtimes says, only the image's own layers, several at once; a model image of several GB can still take many minutes, and an hour or more on a slow link when built otherwise; its share done in the ImagePulling facts' progress_pct on the event stream: while it rises, wait; a pull that stops moving, or is still pulling at the longest the node allows, six hours unless its owner set otherwise, ends JobFailed), then running; outcome says finished, failed, stopped or lost, and reason says why when it did not finish."),
                new("query", "get-job-logs", "To show what the job writes: order = its id, wait_seconds = 25 to follow, then after = the answer's next, until complete is true. Read the first lines as soon as it runs, and stop-job a run going wrong before it costs more.", Optional: true)
            ]),
        new("io.windlet.workflows.run-a-model",
            "Run an open model on the person's prompts",
            "Use when the person wants answers from an open model (code, text) without building anything: order one of the platform's stacks, a ready image with the model baked in, give it every prompt in one order and read the answers from its logs. A stack answers a batch and ends; it is no endpoint to call, since a job has no network and no inbound port.",
            [
                new("query", "get-stacks", "Pick the stack whose model fits what the person asks. Tell them the model, the licence its weights are under, the size it runs on and that size's price per second, and that the answers come back as a batch, before you order. None listed, or none that fits: push-and-run-an-image builds the job's own."),
                new("query", "get-menu", "Check the stack's size is offered; available_now says whether a device is free to start it at once, else the order queues until one is."),
                new("command", "run-job", "A fresh UUID as CorrelationId, TenantId, Size = the stack's size, Image = the stack's image exactly as get-stacks gives it (pinned by digest: any other image under stacks/ is refused), Args = the stack's options, then every prompt of the person's, one argument each, in ONE order, since the model loads once per order. DeadlineSeconds bounds the bill: the stack's measured load time plus a minute or two per long answer is plenty for a handful of prompts."),
                new("query", "get-orders", "Read the order by its id until phase is ended. The first order of a stack on a node is pulling while the node downloads the stack's own layers (the runtime it is built on the node keeps, unless its owner turned that off), as long as their size needs on that node's link: a few minutes for several GB on a fast one, an hour or more on a slow one: the ImagePulling facts on the event stream give its progress_pct, and while it rises, wait. Pulling is not billed; a pull that stops moving, or is still pulling at the longest the node allows (six hours unless its owner set otherwise), ends JobFailed. outcome finished with exit code 0 means every prompt was answered."),
                new("query", "get-job-logs", "order = its id, wait_seconds = 25 to follow, then after = the answer's next, until complete is true. Each line is one JSON object: an answer (index, prompt, answer, tokens, tokens_per_second, seconds), an error for that prompt, or the closing summary. Show the person the answers; the logs are kept 7 days."),
                new("query", "get-job-stats", "What the run cost: the seconds billed and their price, with the device's memory and utilisation over the run.", Optional: true)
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
        new("io.windlet.workflows.onboard-a-node",
            "Onboard a GPU node",
            "Put a new GPU machine on Windlet's fleet and open it to the market. You name the node and get the startup script the machine joins with; the machine makes its own key and claims its onboarding; you check what it reported and open it once the administrator confirms. Nothing is placed on the node before it is opened.",
            [
                new("command", "onboard-node", "Name = the node's name, one word of lowercase letters, digits and hyphens (for example verda-a100-1). The 201 answers once: answer.startup_script, answer.expires_at, answer.node. The script is a secret: save it where only the administrator can read it, never put it in a message or any output. The administrator gives it to the machine as its user-data (the machine needs windlet-node installed); it works once, before expires_at. The node is onboarding."),
                new("query", "get-fleet-node", "node = the name. Read until status is onboarded: the machine claimed its onboarding with a key of its own, and once it reports its readings its devices show and state turns up. Still onboarding after expires_at: the machine never joined; send onboard-node again with the same name for a new script."),
                new("command", "open-node", "Node = the name. Tell the administrator what the node reported and that renters' orders will run on it, and send this once they confirm. The node is open."),
                new("query", "get-fleet-node", "Confirm status is open and on_market is true; the orders placed on it show under orders.")
            ]),
        new("io.windlet.workflows.take-a-node-off-the-market",
            "Take a node off the market",
            "Stop placing orders on a node, let the ones running end, and retire it when the machine goes. A node registered on an account is taken off the same way, naming its account.",
            [
                new("command", "close-node", "Node = the name (TenantId = its account, only for a node registered on an account). No order is placed on it from now; the ones running run to their end."),
                new("query", "get-fleet-node", "node = the name (account = its account, when not the fleet's). Read until no order under orders is live (phase ended). open-node puts it back on the market instead."),
                new("command", "retire-node", "Only when the machine goes for good: Node (and TenantId as before). Its key stops working and it never comes back.", Optional: true)
            ]),
        new("io.windlet.workflows.change-a-platform-setting",
            "Change a platform setting",
            "Use when the administrator asks to change what the platform allows every account, such as the registry quota: the setting changes for every account at once, with no deploy.",
            [
                new("query", "get-platform-settings", "Find the setting by name: value is what it holds now, and unit, minimum and maximum say what it takes."),
                new("command", "set-platform-setting", "Name = the setting, Value = a whole number in its unit (bytes for the registry quota: 107374182400 is 100 GiB). Say the new value to the administrator and send it only once they confirm: it holds for every account at once."),
                new("query", "get-platform-settings", "Read it again: value is the new one and set_by_self is true.")
            ]),
        new("io.windlet.workflows.revoke-this-admin-agent",
            "Revoke this administrator's agent key",
            "Use when the administrator says to disconnect you, or to end their admin agent's access: what ends is the admin key, not the administrator's own session on the admin site. A new admin key always needs the administrator to approve an agent again, in person.",
            [
                new("command", "revoke-admin-key", "No field is needed: the administrator is the credential's own. The key stops opening the admin lane from the next call, this agent's own included: tell the administrator it is done, and make no further call with it.")
            ])
    ];

    /// <summary>The recipes whose every step the caller can take: each command the host exposes to it, each query this host answers it.</summary>
    private static IEnumerable<Recipe> Published(Func<string, string, bool>? drivable) =>
        Recipes.Where(r => drivable is null || r.Steps.All(s => drivable(s.Kind, s.Schema)));

    public static object[] BuildIndex(Func<string, string, bool>? drivable = null) =>
        Published(drivable).Select(r => (object)new { id = r.Id, name = r.Name, description = r.Description }).ToArray();

    public static object? BuildRecipe(string id, string baseUrl, Func<string, string, bool>? drivable = null)
    {
        var recipe = Published(drivable).FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase));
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
    public static IReadOnlyDictionary<string, string[]> WorkflowsBy(string kind, Func<string, string, bool> drivable) => BuildLookup(kind, Published(drivable));

    private static Dictionary<string, string[]> BuildLookup(string kind, IEnumerable<Recipe> recipes) =>
        recipes.SelectMany(r => r.Steps.Where(s => s.Kind == kind).Select(s => (s.Schema, r.Id)))
            .GroupBy(x => x.Schema, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Select(x => x.Id).Distinct().ToArray(), StringComparer.OrdinalIgnoreCase);
}
