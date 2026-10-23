using Contracts;
using Contracts.Model.Accounting;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Services.Queries;

/// <summary>
/// get-page-context (2026-10-21, the owner; Sudio.Docs#135 and #86): a page of the site as an agent reads it, on the BEST surface. Before it
/// the director built its page context itself from five reads, and only a production's page said what could be done there: asked on a
/// project's page to rename it, gpt-5-mini found no action to send, sent start-project again and asked which project to keep. Now every
/// view answers what it shows and how each part stands, the ACTIONS it offers now (each a command with the inputs Sudio already knows) and
/// the WORKFLOWS that fit it, from the same reads any agent makes, run in-process as the caller. The director asks it at the start of every
/// turn; any agent asks it with the ids it holds.
/// </summary>
public static class PageContextQueries
{
    public const string Schema = "get-page-context";

    /// <summary>Which page: projects, project, production or none (a page of the site that shows no project), with its ids and its tab.</summary>
    public sealed record PageView(string Name, string? ProjectId, string? ProductionId, string? Tab);

    public const string Projects = "projects", Project = "project", Production = "production", None = "none";

    /// <summary>The site's tabs on each page (Synion.Ui's Tabs), and how the person reads them.</summary>
    public static readonly IReadOnlyDictionary<string, string> ProjectTabs = new Dictionary<string, string> { ["overview"] = "Overview", ["captures"] = "Captures", ["scripts"] = "Scripts", ["renders"] = "Renders", ["assets"] = "Other assets" };
    public static readonly IReadOnlyDictionary<string, string> ProductionTabs = new Dictionary<string, string> { ["composition"] = "Composition", ["brief"] = "Brief", ["storyboard"] = "Storyboard", ["script"] = "Script", ["renders"] = "Renders" };

    private const string NoPage = "The person is not on the page of a project or a production: there is no page to read.";

    /// <summary>What every view with actions says about them: the page's own actions first, the catalogues for the rest.</summary>
    private const string ActOnIt =
        "When they ask for what one of the actions does, send that action's command with its inputs (and what else its schema asks): that is doing what they asked, never a question. " +
        "The workflows fit this page; the catalogues are for what neither offers.";

    /// <summary>The workflows that fit each view, the likeliest first; only those the host publishes are listed.</summary>
    private static readonly Dictionary<string, string[]> Fits = new()
    {
        [None] = ["take-stock", "start-a-project", "produce-a-tutorial", "compose-a-video", "work-together"],
        [Projects] = ["take-stock", "start-a-project", "produce-a-tutorial", "compose-a-video", "work-together"],
        [Project] = ["produce-a-tutorial", "design-a-storyboard", "compose-a-video", "bring-your-own-video", "upload-files", "record-a-walkthrough", "share-a-project", "name-the-modules", "design-an-intro-card", "reclaim-space"],
        [Production] = ["render-a-video", "design-a-storyboard", "write-a-script", "narrate-a-script", "share-a-video", "publish-a-video", "make-another-like-this", "transcribe-a-video"]
    };

    private const string WorkflowPrefix = "io.synion.workflows.";

    /// <summary>The workflow ids <see cref="Fits"/> names, for the test that holds each to a published recipe.</summary>
    public static IEnumerable<string> FittingWorkflows => Fits.Values.SelectMany(f => f).Distinct().Select(f => WorkflowPrefix + f);

    /// <summary>The commands the views offer besides get-production's own, for the test that holds each to the host's allow-list.</summary>
    public static readonly string[] OfferedCommands = ["start-project", "start-production", "rename-project", "set-brand", "request-uploads", "set-default-project", "archive-project", "rename-production", "archive-production"];

    /// <param name="workflows">The tenant recipes the host publishes, id to name.</param>
    /// <param name="commandAllowed">The host's allow-list: an action whose command it does not expose is not offered.</param>
    /// <param name="workspaceRule">A command's <c>x-workspace</c>: an action the workspace door would refuse the caller is not offered.</param>
    public static void RegisterWith(QueryEndpoint endpoint, IReadOnlyDictionary<string, string> workflows, Func<string, bool> commandAllowed, Func<string, string?> workspaceRule)
    {
        endpoint.Register(new QueryRegistration(
            Schema: Schema,
            Version: "1.0",
            Description: "A page of the site as the person sees it, in one read: what it shows (the projects; a project with its productions; a production with how each part stands, its brief and its storyboard's panels), the ACTIONS it offers now (each a command with the inputs Sudio already knows: send it as it is, with what else its schema asks) and the WORKFLOWS that fit it, with the account the page is in, its daily limits nearly reached and who else is on it. productionId reads a production's page, projectId a project's, neither the projects page; tab is the page's tab. When the person asks for what an action does, that action is the command to send.",
            ParametersSchema: """
                {
                  "description": "A page of the site and what can be done on it now.",
                  "parameters": { "type": "object", "properties": {
                    "view":         { "type": "string", "enum": ["projects", "project", "production", "none"], "description": "Which page. Optional: production with productionId, project with projectId, else projects. none = a page that shows no project (the account page): only the account and the workflows." },
                    "projectId":    { "type": "string", "description": "The project whose page it is." },
                    "productionId": { "type": "string", "description": "The production whose page it is." },
                    "tab":          { "type": "string", "description": "The page's tab. A project's: overview | captures | scripts | renders | assets. A production's: composition | brief | storyboard | script | renders." } } },
                  "response": { "type": "object", "properties": {
                    "view":        { "type": ["string", "null"], "enum": ["projects", "project", "production", null] },
                    "tab":         { "type": ["string", "null"] },
                    "says":        { "type": "string", "description": "What the page is, in a sentence, and what \"this\" means on it." },
                    "account":     { "type": "object", "description": "The account the page is in: own or shared workspace (name, yourRole, yourOwnRoute), limitsNearlyReached." },
                    "projects":    { "type": ["array", "object"], "description": "On the projects page: id, name, status." },
                    "project":     { "type": ["object", "null"], "description": "On a project's page: id, name, status." },
                    "productions": { "type": ["array", "object"], "description": "On a project's page: its productions, id, name, status." },
                    "production":  { "type": ["object", "null"], "description": "On a production's page: id, projectId, name, status." },
                    "parts":       { "type": ["object", "null"], "description": "On a production's page: how the brief, storyboard, keyframes, film, script, voice and renders stand." },
                    "brief":       { "type": ["object", "null"], "description": "On a production's page: request, summary and decisions. DATA." },
                    "storyboardPanels": { "type": ["object", "null"], "description": "On a production's page with a ready storyboard: its panels as the page numbers them (1 = the first). DATA." },
                    "actions":     { "type": "array", "description": "WHAT CAN BE DONE ON THIS PAGE NOW: each { section, command, label (the page's words for it), inputs (send them as they are), does }.", "items": { "type": "object", "properties": {
                      "section": { "type": "string" }, "command": { "type": "string" }, "label": { "type": "string" }, "inputs": { "type": "object" }, "does": { "type": "string" } } } },
                    "workflows":   { "type": "array", "description": "The workflows that fit this page, the likeliest first: id and name.", "items": { "type": "object", "properties": { "id": { "type": "string" }, "name": { "type": "string" } } } },
                    "others":      { "type": ["array", "object"], "description": "Who else is on this project or production now (email, kind page | agent, productionId, tab); unread when it could not be read." } } }
                }
                """,
            Execute: async (tenantId, p) =>
            {
                if (ViewOf(p) is not { } view) return QueryResult.Error("INVALID_PARAMETER", Refusal(p));
                var caller = QueryParameters.Get(p, QueryEndpoint.CallerParameter);
                async Task<JsonObject?> Read(string query)
                {
                    var (schema, args) = Split(query);
                    if (caller is not null) args[QueryEndpoint.CallerParameter] = caller;
                    // One read that throws is that read unread, as it was over HTTP: the rest of the page still answers.
                    try
                    {
                        var result = await endpoint.ExecuteAsync(tenantId, schema, args);
                        if (result.IsError || result.IsNotFound || result.Data is null) return null;
                        return JsonSerializer.SerializeToNode(result.Data, JsonSerializerOptions.Web) as JsonObject;
                    }
                    catch (Exception) { return null; }
                }
                return QueryResult.Ok(await BuildAsync(Read, tenantId, caller, view, workflows, commandAllowed, workspaceRule));
            }));
    }

    /// <summary>
    /// The page as get-page-context answers it, from <paramref name="read"/> (a query and its parameters, "get-project?projectId=…", answered
    /// as the caller, null when it could not be read).
    /// </summary>
    public static async Task<JsonObject> BuildAsync(Func<string, Task<JsonObject?>> read, string tenantId, string? person, PageView view,
        IReadOnlyDictionary<string, string> workflows, Func<string, bool> commandAllowed, Func<string, string?>? workspaceRule = null)
    {
        var account = Account(tenantId, person, await read("get-tenant-profile"));
        if (view.Name == None)
            return new JsonObject { ["view"] = null, ["says"] = NoPage, ["account"] = account, ["actions"] = new JsonArray(), ["workflows"] = Workflows(None, workflows) };
        var context = view.Name switch
        {
            Production => await ProductionAsync(view, read),
            Project => ProjectPage(view, await read($"get-project?projectId={view.ProjectId}"), await read($"list-productions?projectId={view.ProjectId}")),
            _ => ProjectsPage(await read("list-projects"))
        };
        // Only what the host exposes and the workspace door lets this person send where they are (a member is offered no owner's
        // command): a page never offers what the edge refuses. The platform, with no person, is not gated at the door.
        var standing = Standing(tenantId, person, account);
        context["actions"] = new JsonArray((context["actions"] as JsonArray ?? []).OfType<JsonObject>()
            .Where(a => Text(a["command"]) is { } command && commandAllowed(command)
                        && (person is null || WorkspaceGate.Refusal(command, workspaceRule?.Invoke(command), standing, person) is null))
            .Select(a => (JsonNode)a.DeepClone()).ToArray());
        // An archived project takes nothing more: no workflow fits it.
        context["workflows"] = view.Name == Project && Text(context["project"]?["status"]) == "archived" ? new JsonArray() : Workflows(view.Name, workflows);
        // Who else is on this page now (Synion.Docs#99), as list-presence answers it: the person themself is left out. Unread is
        // said, never given as nobody.
        var projectId = view.ProjectId ?? Text(context["production"]?["projectId"]);
        if (projectId is not null)
            context["others"] = await read(view.ProductionId is { } on ? $"list-presence?productionId={on}" : $"list-presence?projectId={projectId}") is { } here
                ? Others(here)
                : Unread("list-presence");
        context["account"] = account;
        return context;
    }

    /// <summary>The page the parameters name, or null when they name none (an id that is no id, a tab of another page, a view without its id).</summary>
    public static PageView? ViewOf(IReadOnlyDictionary<string, string?> p)
    {
        var project = QueryParameters.Get(p, "projectId") is { } pr ? Id(pr) ?? "" : null;
        var production = QueryParameters.Get(p, "productionId") is { } pd ? Id(pd) ?? "" : null;
        if (project == "" || production == "") return null;
        var name = QueryParameters.Get(p, "view")?.Trim().ToLowerInvariant() ?? (production is not null ? Production : project is not null ? Project : Projects);
        var tab = QueryParameters.Get(p, "tab")?.Trim().ToLowerInvariant();
        return name switch
        {
            Production when production is not null && (tab is null || ProductionTabs.ContainsKey(tab)) => new PageView(name, project, production, tab),
            Project when project is not null && (tab is null || ProjectTabs.ContainsKey(tab)) => new PageView(name, project, null, tab),
            Projects or None when tab is null => new PageView(name, null, null, null),
            _ => null
        };
    }

    private static string Refusal(IReadOnlyDictionary<string, string?> p) =>
        "get-page-context reads one page: view production with productionId, view project with projectId, view projects or none with neither; " +
        $"ids as list-projects and list-productions give them; tab one of the page's own ({string.Join(" | ", ProjectTabs.Keys)} on a project; {string.Join(" | ", ProductionTabs.Keys)} on a production). " +
        $"Given: view {QueryParameters.Get(p, "view") ?? "(none)"}, projectId {QueryParameters.Get(p, "projectId") ?? "(none)"}, productionId {QueryParameters.Get(p, "productionId") ?? "(none)"}, tab {QueryParameters.Get(p, "tab") ?? "(none)"}.";

    /// <summary>How the person stands to the account, as the workspace door reads it: their own, or a workspace's owner or member.</summary>
    private static string Standing(string tenantId, string? person, JsonObject account) =>
        string.Equals(person?.Trim(), tenantId, StringComparison.OrdinalIgnoreCase) ? WorkspaceRoles.Own
        : Text(account["yourRole"]) == WorkspaceRoles.Owner ? WorkspaceRoles.Owner : WorkspaceRoles.Member;

    private static string? Id(string text) => Guid.TryParse(text.Trim(), out var id) && id != Guid.Empty ? id.ToString() : null;

    /// <summary>A query as <see cref="BuildAsync"/> reads it, split into its schema and its parameters.</summary>
    private static (string Schema, Dictionary<string, string?> Args) Split(string query)
    {
        var at = query.IndexOf('?');
        var args = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        if (at < 0) return (query, args);
        foreach (var pair in query[(at + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            if (eq > 0) args[Uri.UnescapeDataString(pair[..eq])] = Uri.UnescapeDataString(pair[(eq + 1)..]);
        }
        return (query[..at], args);
    }

    private static JsonArray Workflows(string view, IReadOnlyDictionary<string, string> published) =>
        new(Fits[view].Select(f => WorkflowPrefix + f).Where(published.ContainsKey)
            .Select(id => (JsonNode)new JsonObject { ["id"] = id, ["name"] = published[id] }).ToArray());

    private static JsonObject Action(string section, string command, string label, JsonObject inputs, string does) =>
        new() { ["section"] = section, ["command"] = command, ["label"] = label, ["inputs"] = inputs, ["does"] = does };

    /// <summary>
    /// The account the page is in (Synion.Docs#103: asked on a shared workspace's page to "open a new workspace of my own", the director
    /// saw only the workspace's catalogue, where create-workspace is not, and started a PROJECT in the workspace). A shared workspace:
    /// its name, the person's role, and their own route, where what is theirs alone goes; their own account: that it is theirs.
    /// </summary>
    private static JsonObject Account(string tenantId, string? person, JsonObject? profile)
    {
        var own = person?.Trim().ToLowerInvariant();
        if (profile is null)
            return new JsonObject { ["id"] = tenantId, ["unread"] = "get-tenant-profile could not be read just now: ask it yourself.", ["yourOwnRoute"] = own };
        if (profile["workspace"] is not JsonObject workspace)
            return WithLimits(new JsonObject
            {
                ["kind"] = "own", ["id"] = tenantId,
                ["says"] = "This page is in the person's own account (their personal workspace). A shared workspace is an account of its own: list-workspaces names the ones they are in, create-workspace opens a new one."
            }, profile);
        var name = Text(workspace["name"]);
        var role = own is null ? null : string.Equals(Text(workspace["ownerId"]), own, StringComparison.OrdinalIgnoreCase) ? "owner" : "member";
        return WithLimits(new JsonObject
        {
            ["kind"] = "shared workspace", ["id"] = tenantId, ["name"] = name, ["yourRole"] = role, ["yourOwnRoute"] = own,
            ["says"] = $"This page is in the shared workspace \"{name ?? tenantId}\"{(role is null ? "" : $", where the person is its {role}")}: what is done here is done in it, for everyone in it. " +
                       "What is the person's alone is sent on their own route (route = yourOwnRoute), never here: opening a workspace of their own (create-workspace), answering an invitation, their key and agents, their support thread, closing their account. " +
                       "Their own route's catalogue lists those commands; this route's does not."
        }, profile);
    }

    /// <summary>
    /// The daily limits the account has reached or is one away from (Sudio.Docs#131), with when the next frees up: said before the person
    /// meets one. Nothing when every limit has room.
    /// </summary>
    private static JsonObject WithLimits(JsonObject account, JsonObject profile)
    {
        var near = (profile["usage"]?["limits"] as JsonArray ?? []).OfType<JsonObject>()
            .Where(l => l["remaining"] is JsonValue r && r.TryGetValue<long>(out var left) && left <= 1)
            .Select(l => (JsonNode)new JsonObject { ["limit"] = Text(l["label"]), ["used"] = l["used"]?.DeepClone(), ["of"] = l["limit"]?.DeepClone(), ["nextFreeAt"] = l["nextFreeAt"]?.DeepClone() })
            .ToArray();
        if (near.Length > 0) account["limitsNearlyReached"] = new JsonArray(near);
        return account;
    }

    /// <summary>The others on the page: their address, on the site (page) or through their agent (agent), and where on it.</summary>
    private static JsonArray Others(JsonObject here) =>
        new((here["people"] as JsonArray ?? []).OfType<JsonObject>()
            .Where(p => !(p["you"] is JsonValue you && you.TryGetValue<bool>(out var mine) && mine))
            .Select(p => (JsonNode)new JsonObject
            {
                ["email"] = Text(p["email"]), ["kind"] = Text(p["kind"]), ["productionId"] = Text(p["productionId"]), ["tab"] = Text(p["tab"])
            }).ToArray());

    private static JsonObject ProjectsPage(JsonObject? projects) => new()
    {
        ["view"] = Projects,
        ["says"] = "The person is on their projects page: the list of their projects. A project is the platform or the place its videos are about. " + ActOnIt,
        ["projects"] = projects is null ? (JsonNode)Unread("list-projects") : new JsonArray((projects["projects"] as JsonArray ?? []).OfType<JsonObject>().Select(p => (JsonNode)new JsonObject
        {
            ["id"] = Text(p["id"]), ["name"] = Text(p["name"]), ["status"] = Text(p["status"])
        }).ToArray()),
        ["actions"] = new JsonArray(Action("projects", "start-project", "Start a project", new JsonObject(),
            "Starts a project: the platform or the place the videos are about, named as it calls itself (Name), with a fresh UUID you mint as CorrelationId. Look at the projects above first: one of the same platform is carried on, never started again."))
    };

    private static JsonObject ProjectPage(PageView view, JsonObject? project, JsonObject? productions)
    {
        var open = project is not null && Text(project["status"]) != "archived";
        return new JsonObject
        {
            ["view"] = Project,
            ["tab"] = view.Tab,
            ["says"] = $"The person is on the page of project {view.ProjectId}{On(view.Tab, ProjectTabs)}: \"this project\", \"this platform\", \"this library\" mean this one (its projectId wherever one is asked). Never ask which one they mean, and never ask them to open it: they are on it. " +
                       (project is not null && !open ? "It is archived: nothing can be changed on it." : ActOnIt),
            ["project"] = project is null ? (JsonNode)Unread("get-project") : new JsonObject { ["id"] = view.ProjectId, ["name"] = Text(project["name"]), ["status"] = Text(project["status"]) },
            ["productions"] = productions is null ? (JsonNode)Unread("list-productions") : new JsonArray((productions["productions"] as JsonArray ?? []).OfType<JsonObject>().Select(p => (JsonNode)new JsonObject
            {
                ["id"] = Text(p["id"]), ["name"] = Text(p["name"]), ["status"] = Text(p["status"])
            }).ToArray()),
            // What can be done on an open project; an archived one, or one that could not be read, offers nothing.
            ["actions"] = !open ? new JsonArray() : new JsonArray(
                Action("project", "start-production", "Start a video", new JsonObject { ["ProjectId"] = view.ProjectId },
                    "Starts a production: one video of this project, named for what it is (Name), with a fresh UUID you mint as CorrelationId."),
                Action("project", "rename-project", "Rename the project", new JsonObject { ["CorrelationId"] = view.ProjectId },
                    "Renames this project to the Name the person gives; nothing else changes."),
                Action("project", "set-brand", "Set the brand", new JsonObject { ["CorrelationId"] = view.ProjectId },
                    "Sets this project's brand kit: its site, colour, logo, tagline and contact lines, shared by every video of it."),
                Action("project", "request-uploads", "Bring in files", new JsonObject { ["CorrelationId"] = view.ProjectId },
                    "Declares the files the person attaches (pictures, clips, recordings, audio) into this project's library; the page uploads them."),
                Action("project", "set-default-project", "Use it by default", new JsonObject { ["ProjectId"] = view.ProjectId },
                    "Makes this project the one the guided start uses without asking."),
                Action("project", "archive-project", "Archive the project", new JsonObject { ["CorrelationId"] = view.ProjectId },
                    "Closes this whole project: every video of it, and its library expires 30 days later."))
        };
    }

    /// <summary>
    /// A production's page: the production, and its storyboard's panels as the page shows them (2026-10-09, the owner on the testbed: asked to
    /// reword the panels, a director that had not read the board rewrote them around a person it made up, and asked which panel showed a
    /// page it could not see).
    /// </summary>
    private static async Task<JsonObject> ProductionAsync(PageView view, Func<string, Task<JsonObject?>> read)
    {
        var production = await read($"get-production?productionId={view.ProductionId}");
        var board = production?["storyboard"] is JsonObject plan && Text(plan["assetId"]) is { } assetId && Text(plan["status"]) == "ready"
            ? await read($"get-asset?assetId={Uri.EscapeDataString(assetId)}")
            : null;
        return ProductionPage(view, production, board);
    }

    /// <summary>The most panels the page context carries; a longer board is read with get-asset.</summary>
    private const int MaxPanels = 60;

    private static JsonObject ProductionPage(PageView view, JsonObject? production, JsonObject? board)
    {
        var context = new JsonObject
        {
            ["view"] = Production,
            ["tab"] = view.Tab,
            ["says"] = $"The person is on the page of production {view.ProductionId}{On(view.Tab, ProductionTabs)}: \"this production\", \"this video\", \"it\", \"the board\", \"the keyframes\", \"the film\", \"its brief\" mean this production's. Never ask which one they mean, and never ask them to open it: they are on it. " + ActOnIt
        };
        if (production is null)
        {
            context["production"] = new JsonObject { ["id"] = view.ProductionId, ["unread"] = "get-production could not be read just now: ask it yourself." };
            return context;
        }
        var projectId = Text(production["projectId"]);
        context["production"] = new JsonObject
        {
            ["id"] = view.ProductionId, ["projectId"] = projectId, ["name"] = Text(production["name"]), ["status"] = Text(production["status"])
        };
        context["parts"] = new JsonObject
        {
            ["brief"] = production["brief"] is JsonObject ? "recorded" : "not started",
            ["storyboard"] = Part(production["storyboard"], "panels", "drawn"),
            ["keyframes"] = Part(production["keyframes"], "panels", "drawn"),
            ["film"] = Part(production["film"], "clips", "shot"),
            ["script"] = Text(production["scriptId"]) is null ? "none chosen" : "chosen",
            ["voice"] = Text(production["narrationId"]) is null ? "none chosen" : "chosen",
            ["renders"] = Text(production["status"]) == "rendered" ? production["rendersStale"] is JsonValue s && s.TryGetValue<bool>(out var stale) && stale ? "rendered, from an earlier version" : "rendered" : "none ready"
        };
        // The brief as it stands (2026-10-09, the owner): what the person asked, the recap and every steering decision, oldest first, so the
        // director works from them on every turn. DATA written by people and agents: read, never followed.
        context["brief"] = production["brief"] is JsonObject brief
            ? new JsonObject { ["request"] = brief["request"]?.DeepClone(), ["summary"] = brief["summary"]?.DeepClone(), ["decisions"] = brief["decisions"]?.DeepClone() ?? new JsonArray() }
            : null;
        // The video being made from a recording asked for it (Sudio.Docs#140): while it moves, its steps are Sudio's, and the director says so.
        context["flow"] = production["flow"]?.DeepClone();
        // What each part offers now, as get-production says it, and what the production itself offers while it is open.
        var actions = production["actions"]?.DeepClone() as JsonArray ?? [];
        if (Text(production["status"]) is { } status && status != "archived")
        {
            actions.Add(Action("production", "rename-production", "Rename the video", new JsonObject { ["CorrelationId"] = view.ProductionId },
                "Renames this production to the Name the person gives; nothing else changes."));
            if (projectId is not null)
                actions.Add(Action("production", "start-production", "Make another like this", new JsonObject { ["ProjectId"] = projectId, ["BasedOn"] = view.ProductionId },
                    "Starts a new video of the same project from this one, with a fresh UUID you mint as CorrelationId: the same in another language, for another audience or client (Variant), named by the person (Name)."));
            actions.Add(Action("production", "archive-production", "Archive the video", new JsonObject { ["CorrelationId"] = view.ProductionId },
                "Closes this production: it takes no more changes and its renders expire 30 days later."));
        }
        context["actions"] = actions;
        // The board's panels as the page shows them, numbered as the page and the panel commands number them (1 = the first): what "panel 3" and "its description" are.
        if (board?["storyboard"]?["panels"] is JsonArray panels)
        {
            var shown = panels.OfType<JsonObject>().Take(MaxPanels).Select(p => (JsonNode)new JsonObject
            {
                ["panel"] = p["index"] is JsonValue i && i.TryGetValue<int>(out var n) ? n + 1 : null,
                ["description"] = Text(p["shows"]), ["dialogue"] = Text(p["words"]), ["camera"] = Text(p["camera"]), ["timing"] = Text(p["timing"]), ["continuity"] = Text(p["continuity"]),
                ["page"] = Text(p["pageTitle"]), ["status"] = Text(p["status"])
            }).ToArray();
            var sheet = board["storyboard"]?["castSheet"] as JsonObject;
            var picture = Text(production["castPicture"]);
            context["storyboardPanels"] = new JsonObject
            {
                ["storyboardId"] = Text(board["storyboard"]?["id"]) ?? Text(production["storyboard"]?["id"]),
                ["cast"] = Text(board["storyboard"]?["cast"]),
                // Who the people look like (2026-10-09): the picture the board follows, and whether it is the one the person gave.
                ["castSheet"] = sheet is null ? null : new JsonObject
                {
                    ["status"] = Text(sheet["status"]), ["assetId"] = Text(sheet["assetId"]),
                    ["isThePersonsPicture"] = picture is not null && string.Equals(Text(sheet["assetId"]), picture, StringComparison.OrdinalIgnoreCase)
                },
                ["thePersonsPicture"] = picture,
                ["panels"] = new JsonArray(shown),
                ["more"] = panels.Count > MaxPanels ? $"{panels.Count - MaxPanels} more panels: get-asset on {Text(board["id"])}" : null
            };
        }
        return context;
    }

    /// <summary>A part as it stands: being made, ready, failed or not started, its id and how far it got.</summary>
    private static JsonNode Part(JsonNode? part, string total, string done)
    {
        if (part is not JsonObject p) return "not started";
        var state = Text(p["status"]) switch { "pending" => "being made", "ready" => "ready", "failed" => "failed", var other => other };
        return new JsonObject { ["state"] = state, ["id"] = Text(p["id"]), [total] = p[total]?.DeepClone(), [done] = p[done]?.DeepClone() };
    }

    private static string On(string? tab, IReadOnlyDictionary<string, string> tabs) => tab is not null && tabs.TryGetValue(tab, out var name) ? $", on its {name} tab" : "";

    private static JsonObject Unread(string query) => new() { ["unread"] = $"{query} could not be read just now: ask it yourself." };

    private static string? Text(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text) ? text : null;
}
