using Contracts;

namespace Services.Queries;

/// <summary>
/// Who is here now (Synion.Docs#99): the people on the account's views — their page shows it, or their agent's calls touch it —
/// held by the Synchroniser's hub as leases, never as events. The hub keeps ids; the address is found here, when read, as History
/// finds it: the person's own on their own account, a member's in a workspace, and nobody's for someone no longer in it.
/// </summary>
public static class PresenceQueries
{
    public static void RegisterWith(QueryEndpoint endpoint, IDataReader reader, IPresence presence)
    {
        endpoint.Register(new QueryRegistration(
            Schema: "list-presence",
            Version: "1.0",
            Description: "Who is here now, and where: each person on this account's projects and productions — on the site (page) or through their agent (agent) — with the project, production and tab they are on and since when, the earliest arrival first. projectId narrows it to one project (its productions included), productionId to one production. you marks your own. On a shared workspace's route it is the team; on your own account, you and your agent. A page is here while it is open; an agent for two minutes after its last call.",
            ParametersSchema: """
                {
                  "description": "Who is here now.",
                  "parameters": { "type": "object", "properties": {
                    "projectId":    { "type": "string", "description": "Only the people on this project or one of its productions." },
                    "productionId": { "type": "string", "description": "Only the people on this production." } } },
                  "response": { "type": "object", "properties": { "people": { "type": "array", "items": { "type": "object", "properties": {
                    "personId":     { "type": "string" },
                    "email":        { "type": ["string", "null"], "description": "The person's address in this account." },
                    "kind":         { "type": "string", "enum": ["page", "agent"], "description": "page = on the site, agent = through their agent." },
                    "projectId":    { "type": ["string", "null"] },
                    "productionId": { "type": ["string", "null"] },
                    "tab":          { "type": ["string", "null"], "description": "The page's tab: renders, storyboard, brief…" },
                    "since":        { "type": "string", "format": "date-time", "description": "Since when they are on this view." },
                    "you":          { "type": "boolean", "description": "Yourself: your page, or your agent." } } } } } }
                }
                """,
            Execute: async (tenantId, p) =>
            {
                var project = QueryParameters.Get(p, "projectId")?.Trim().ToLowerInvariant();
                var production = QueryParameters.Get(p, "productionId")?.Trim().ToLowerInvariant();
                var caller = QueryParameters.Get(p, QueryEndpoint.CallerParameter);
                if (await presence.ReadAsync(tenantId) is not { } leases) return QueryResult.Error("DATA_ERROR", "Who is here could not be read; try again.");

                var emails = new Dictionary<string, string?>(StringComparer.Ordinal);
                // A read that failed is not "nobody here": the whole answer is unread, as History tells an unread author from a former one.
                var unread = false;
                async Task<string?> EmailOf(string id)
                {
                    if (emails.TryGetValue(id, out var known)) return known;
                    string? found;
                    if (string.Equals(id, tenantId, StringComparison.OrdinalIgnoreCase))
                    {
                        var (read, own) = await reader.TryGetUserProfileAsync(id);
                        unread |= !read;
                        found = read ? own?.Email : null;
                    }
                    else
                    {
                        // In it now, with an account still open: their address. A lease that outlived their place here shows nobody.
                        var (read, member) = await reader.TryGetMemberAsync(tenantId, id);
                        var (profileRead, profile) = read && member is not null ? await reader.TryGetUserProfileAsync(id) : (true, null);
                        unread |= !read || !profileRead;
                        found = read && profileRead && member is not null && profile is { ClosedAt: null } ? member.Email : null;
                    }
                    return emails[id] = found;
                }

                var people = new List<object>();
                // Two tabs on one view are one person there, since the first came.
                foreach (var here in leases
                             .Where(l => (project is null || l.ProjectId == project) && (production is null || l.ProductionId == production))
                             .GroupBy(l => (l.PersonId, l.Kind, l.ProjectId, l.ProductionId, l.Tab))
                             .Select(g => g.MinBy(l => l.Since)!)
                             .OrderBy(l => l.Since))
                {
                    var you = string.Equals(here.PersonId, caller, StringComparison.OrdinalIgnoreCase);
                    var email = await EmailOf(here.PersonId);
                    if (unread) return QueryResult.Error("DATA_ERROR", "Who is here could not be read; try again.");
                    if (email is null && !you) continue;
                    people.Add(new { personId = here.PersonId, email, kind = here.Kind, projectId = here.ProjectId, productionId = here.ProductionId, tab = here.Tab, since = here.Since, you });
                }
                return QueryResult.Ok(new { people });
            }));
    }
}
