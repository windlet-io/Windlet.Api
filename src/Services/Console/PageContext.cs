using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Windlet.Services.Queries;

namespace Windlet.Services.Console;

/// <summary>
/// The page the person is on, read from its path. The path is matched against the site's own routes and never read as words: a path no route
/// fits is no page, another account's is no page of this one, and a tab is taken only from the page's own set. What the page shows and offers
/// is get-page-context's answer on the BEST surface, asked as the person, so the Console reads a page exactly as any agent does.
/// </summary>
public static class PageContext
{
    private const int MaxId = 64;

    private static readonly Regex Route = new(
        @"^/accounts/(?<account>[^/#?]+)(?:/(?<page>bill|account|activate|host/keys|host|playground|models|storage|members|workspaces)|/host/nodes/(?<node>[^/#?]+)|/orders/(?<order>[^/#?]+))?/?(?:#(?<tab>[a-z-]{1,32}))?$",
        RegexOptions.CultureInvariant);

    public const string NoPage = "The person is not on a page of this account, so there is no page to read; site still names every page of it.";

    public static PageContextQueries.PageView? Parse(string? path, string tenantId)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 300 || Route.Match(path.Trim()) is not { Success: true } m) return null;
        if (!string.Equals(Uri.UnescapeDataString(m.Groups["account"].Value), tenantId, StringComparison.OrdinalIgnoreCase)) return null;
        var order = m.Groups["order"].Success ? Uri.UnescapeDataString(m.Groups["order"].Value) : null;
        var node = m.Groups["node"].Success ? Uri.UnescapeDataString(m.Groups["node"].Value) : null;
        if (order is { Length: > MaxId } || node is { Length: > MaxId }) return null;
        var name = order is not null ? PageContextQueries.Order
            : node is not null ? PageContextQueries.Node
            : m.Groups["page"].Value switch
            {
                "bill" => PageContextQueries.Bill,
                "account" => PageContextQueries.Account,
                "activate" => PageContextQueries.Activate,
                "host" => PageContextQueries.Nodes,
                "host/keys" => PageContextQueries.NodeKeys,
                "playground" => PageContextQueries.Playground,
                "models" => PageContextQueries.Models,
                "storage" => PageContextQueries.Storage,
                "members" => PageContextQueries.Members,
                "workspaces" => PageContextQueries.Workspaces,
                _ => PageContextQueries.Overview
            };
        var tab = m.Groups["tab"].Success && PageContextQueries.Tabs.TryGetValue(name, out var tabs) && tabs.Contains(m.Groups["tab"].Value) ? m.Groups["tab"].Value : null;
        return new PageContextQueries.PageView(name, order, node, tab);
    }

    /// <summary>The page's context as the Console reads it: get-page-context for the page the path names, its site's paths made this account's own so a page
    /// is linked as the person opens it. Written back without escaping, as the model reads it.</summary>
    public static async Task<string> ReadAsync(IBestSurface best, string tenantId, string session, ConsolePage? page, CancellationToken ct)
    {
        if (Parse(page?.Path, tenantId) is not { } view)
            return new JsonObject { ["says"] = NoPage, ["site"] = Own(PageContextQueries.SiteOf(), tenantId) }.ToJsonString(Relaxed);
        var answer = OwnSite(await best.GetAsync(tenantId, $"queries/{Query(view)}", session, ct), tenantId);
        JsonObject? context = null;
        if (answer.Ok)
            try { context = JsonNode.Parse(answer.Body) as JsonObject; } catch (JsonException) { }
        return (context ?? new JsonObject
        {
            ["view"] = view.Name,
            ["unread"] = $"{PageContextQueries.Schema} could not be read just now: ask it yourself ({Query(view)})."
        }).ToJsonString(Relaxed);
    }

    /// <summary>A get-page-context answer with its site's paths made this account's own, however the Console asked it: a page is linked as the person opens it.</summary>
    public static BestAnswer OwnSite(BestAnswer answer, string tenantId)
    {
        if (!answer.Ok) return answer;
        JsonObject? context;
        try { context = JsonNode.Parse(answer.Body) as JsonObject; } catch (JsonException) { return answer; }
        if (context?["site"] is not JsonArray site) return answer;
        Own(site, tenantId);
        return answer with { Body = context.ToJsonString(Relaxed) };
    }

    private static JsonArray Own(JsonArray site, string tenantId)
    {
        foreach (var entry in site.OfType<JsonObject>())
            if (entry["path"] is JsonValue path && path.TryGetValue<string>(out var text))
                entry["path"] = text.Replace("{account}", Uri.EscapeDataString(tenantId), StringComparison.Ordinal);
        return site;
    }

    /// <summary>get-page-context with the page's own ids and tab, escaped as a query string.</summary>
    public static string Query(PageContextQueries.PageView view)
    {
        var args = new List<string> { $"view={view.Name}" };
        if (view.Order is { } order) args.Add($"order={Uri.EscapeDataString(order)}");
        if (view.Node is { } node) args.Add($"node={Uri.EscapeDataString(node)}");
        if (view.Tab is { } tab) args.Add($"tab={Uri.EscapeDataString(tab)}");
        return $"{PageContextQueries.Schema}?{string.Join('&', args)}";
    }

    private static readonly JsonSerializerOptions Relaxed = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
}
