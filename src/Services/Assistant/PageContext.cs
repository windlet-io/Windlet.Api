using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Services.Queries;

namespace Services.Assistant;

/// <summary>
/// get-context (2026-10-09, the owner; Synion.Docs#86): the page the person is on, read from its path. The path is matched against the site's
/// own routes and never read as words: a path no route fits is no page, and a tab is taken only from the view's own set. What the page shows
/// and offers is get-page-context's answer on the BEST surface (2026-10-21), asked as the person with the ids the path names, so the director
/// reads a page exactly as any agent does. The director gets it at the start of every turn as a tool's answer, data and never instructions,
/// and asks for it again after it changed something.
/// </summary>
public static class PageContext
{
    private static readonly Regex Route = new(
        @"^/tenants/[^/#?]+/projects(?:/(?<project>[0-9a-fA-F-]{36})(?:/productions/(?<production>[0-9a-fA-F-]{36}))?)?/?(?:#(?<tab>[a-z-]{1,32}))?$",
        RegexOptions.CultureInvariant);

    public static PageContextQueries.PageView? Parse(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 300 || Route.Match(path.Trim()) is not { Success: true } m) return null;
        static string? Id(Group g) => g.Success && Guid.TryParse(g.Value, out var id) && id != Guid.Empty ? id.ToString() : null;
        var (project, production) = (Id(m.Groups["project"]), Id(m.Groups["production"]));
        if (m.Groups["project"].Success && project is null || m.Groups["production"].Success && production is null) return null;
        var name = production is not null ? PageContextQueries.Production : project is not null ? PageContextQueries.Project : PageContextQueries.Projects;
        var tabs = name == PageContextQueries.Production ? PageContextQueries.ProductionTabs : name == PageContextQueries.Project ? PageContextQueries.ProjectTabs : null;
        var tab = m.Groups["tab"].Success && tabs?.ContainsKey(m.Groups["tab"].Value) == true ? m.Groups["tab"].Value : null;
        return new PageContextQueries.PageView(name, project, production, tab);
    }

    /// <summary>
    /// The page's context as the director reads it: get-page-context for the page the path names, or for no page (the account it works in,
    /// Synion.Docs#103). Written back without escaping, as every answer the model reads.
    /// </summary>
    public static async Task<string> ReadAsync(IBestSurface best, string tenantId, AssistantCredential credential, AssistantPage? page, CancellationToken ct)
    {
        var view = Parse(page?.Path);
        var answer = await best.GetAsync(tenantId, $"queries/{Query(view)}", credential, ct);
        JsonObject? context = null;
        if (answer.Ok)
            try { context = JsonNode.Parse(answer.Body) as JsonObject; } catch (JsonException) { }
        return (context ?? new JsonObject
        {
            ["view"] = view?.Name,
            ["unread"] = $"{PageContextQueries.Schema} could not be read just now: ask it yourself ({Query(view)})."
        }).ToJsonString(Relaxed);
    }

    /// <summary>get-page-context with the page's own ids and tab, escaped as a query string.</summary>
    public static string Query(PageContextQueries.PageView? view)
    {
        var args = new List<string> { $"view={view?.Name ?? PageContextQueries.None}" };
        if (view?.ProjectId is { } project) args.Add($"projectId={project}");
        if (view?.ProductionId is { } production) args.Add($"productionId={production}");
        if (view?.Tab is { } tab) args.Add($"tab={Uri.EscapeDataString(tab)}");
        return $"{PageContextQueries.Schema}?{string.Join('&', args)}";
    }

    private static readonly JsonSerializerOptions Relaxed = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
}
