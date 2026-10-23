using Contracts;
using System.Text.Json.Nodes;

namespace Services;

/// <summary>What a guest query answered: the trimmed body, or the status and sentence to refuse with.</summary>
public sealed record GuestQueryOutcome(int Status, JsonNode? Body, string? Error)
{
    public static GuestQueryOutcome Ok(JsonNode? body) => new(200, body, null);
    public static GuestQueryOutcome NotFound(string error) => new(404, null, error);
    public static GuestQueryOutcome Unavailable(string error) => new(502, null, error);
}

/// <summary>
/// WHAT A SHARE LINK OPENS — one implementation, every caller (2026-09-17).
///
/// A share is a scope, like a tenant is: it answers the studio's OWN queries, narrowed to one project of one account
/// and read-only. Two callers ask for it and they must not drift: the site's guest pages (through the Api host's
/// /api/synion/shared proxy, with the token in an httpOnly cookie) and an AGENT (through the BEST surface at
/// /api/best/shares/{shareId}, with the token as a bearer credential). Both come here.
///
/// The scoping rules, in one place because they are the security of the thing:
///   • only the six READ queries below — a share can never reach a command, and names a query it does not open;
///   • `projectId` is always the GRANT's, never the caller's: a parameter of that name is dropped before it is set;
///   • `tenantId` likewise — the tenant travels as the ExecuteAsync argument, from the token, never from the query;
///   • the by-id queries (get-production, get-asset) are checked against the project BEFORE they run, so a production
///     or an asset of another project is not found rather than refused, and the answer says nothing about it existing;
///   • every answer goes through <see cref="GuestWire"/>, which drops the owner's and the agent's fields at any depth.
/// Whatever narrows further (kind, status, productionId, cursor) is the caller's to send: the store ANDs the terms, so
/// they can only ever narrow inside the share.
/// </summary>
public static class GuestSurface
{
    public const string GetProject = "get-project";
    public const string ListProductions = "list-productions";
    public const string GetProduction = "get-production";
    public const string ListAssets = "list-assets";
    public const string GetAsset = "get-asset";
    public const string ListScripts = "list-scripts";

    /// <summary>THE list. A schema not here is not opened by a share, whatever the studio otherwise answers.</summary>
    public static readonly string[] Queries = [GetProject, ListProductions, GetProduction, ListAssets, GetAsset, ListScripts];

    /// <summary>Why a reader would ask for each one, said for a guest rather than for the account's own agent.</summary>
    public static readonly IReadOnlyDictionary<string, string> Descriptions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        [GetProject] = "The shared project itself: its name, its brand kit and when it was last touched.",
        [ListProductions] = "The videos of the shared project still in play, newest first; one the owner closed (archived) is left out unless status=archived or status=all asks for it.",
        [GetProduction] = "One video: its brief (request, summary, decisions), `prompt` — the brief written out to hand to an assistant — its composition and whether its renders are stale.",
        [ListAssets] = "One page of the shared project's library: captures, renders, narrations, cards, images, transcripts, storyboards, rehearsals. Narrow with kind, status, productionId; page with cursor. A READY asset carries a short-lived signed downloadUrl, so the bytes can be fetched; a storyboard carries every panel with its words and, once drawn, a signed imageUrl.",
        [GetAsset] = "One asset of the shared project by id, whatever its age, with its downloadUrl while it is ready.",
        [ListScripts] = "The scripts written for the shared project, scene by scene."
    };

    public static bool Opens(string? schema) => schema is not null && Queries.Contains(schema.Trim(), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Runs one query inside a share. <paramref name="parameters"/> is whatever the caller sent; nothing in it can widen
    /// the scope, because the two that would are removed and set from the grant.
    /// </summary>
    public static async Task<GuestQueryOutcome> ExecuteAsync(
        GuestGrant grant, string schema, IReadOnlyDictionary<string, string?> parameters, IQueryEndpoint queries, IDataReader reader)
    {
        var name = (schema ?? string.Empty).Trim().ToLowerInvariant();
        if (!Opens(name))
            return GuestQueryOutcome.NotFound($"A shared project opens only these queries: {string.Join(", ", Queries)}.");

        var p = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (k, v) in parameters)
        {
            // The two the grant owns. A caller that sends them is not refused, it is simply not listened to.
            if (string.Equals(k, "tenantId", StringComparison.OrdinalIgnoreCase)) continue;
            if (string.Equals(k, "tenant", StringComparison.OrdinalIgnoreCase)) continue;
            if (string.Equals(k, "projectId", StringComparison.OrdinalIgnoreCase)) continue;
            p[k] = v;
        }
        p["projectId"] = grant.ProjectId;

        ProductionDtoLike? production = null;
        switch (name)
        {
            case GetProduction:
            {
                var id = Value(parameters, "productionId")?.Trim().ToLowerInvariant();
                if (id is null || !Guid.TryParse(id, out _)) return GuestQueryOutcome.NotFound("No such production in this project.");
                var (ok, found) = await reader.TryGetProductionAsync(grant.TenantId, id);
                if (!ok) return GuestQueryOutcome.Unavailable("The production could not be read right now.");
                if (found is null || !string.Equals(found.ProjectId, grant.ProjectId, StringComparison.OrdinalIgnoreCase))
                    return GuestQueryOutcome.NotFound("No such production in this project.");
                production = new ProductionDtoLike(found.Brief);
                p["productionId"] = id;
                p.Remove("projectId"); // get-production takes the id alone
                break;
            }
            case GetAsset:
            {
                var id = Value(parameters, "assetId")?.Trim().ToLowerInvariant();
                if (string.IsNullOrWhiteSpace(id)) return GuestQueryOutcome.NotFound("No such asset in this project.");
                var (ok, asset) = await reader.TryGetAssetAsync(grant.TenantId, id);
                if (!ok) return GuestQueryOutcome.Unavailable("The asset could not be read right now.");
                if (asset is null || !string.Equals(asset.ProjectId, grant.ProjectId, StringComparison.OrdinalIgnoreCase))
                    return GuestQueryOutcome.NotFound("No such asset in this project.");
                p["assetId"] = id;
                p.Remove("projectId"); // get-asset takes the id alone
                break;
            }
            case ListProductions:
            case ListScripts:
                p["limit"] = "100";
                break;
            case ListAssets:
                p["limit"] = "200";
                break;
        }

        var result = await queries.ExecuteAsync(grant.TenantId, name, p);
        if (result.IsNotFound) return GuestQueryOutcome.NotFound(result.ErrorMessage ?? "Not found in this project.");
        if (result.IsError) return GuestQueryOutcome.Unavailable(result.ErrorMessage ?? "That could not be read right now.");

        var wire = GuestWire.Trim(result.Data);
        // The brief written out as a prompt: the same text the page's "Copy as a prompt" copies, so a reader through the
        // API gets the words that were written rather than its own retelling of them.
        if (name == GetProduction && wire is JsonObject o) o["prompt"] = BriefPrompt.ForGuest(production?.Brief);
        return GuestQueryOutcome.Ok(wire);
    }

    private static string? Value(IReadOnlyDictionary<string, string?> p, string key) =>
        p.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v : null;

    /// <summary>Only the brief is needed after the ownership check; carrying the whole DTO would invite reading more of it.</summary>
    private sealed record ProductionDtoLike(Contracts.Model.Composing.BriefDto? Brief);
}
