using Contracts;
using Contracts.Model.Accounting;

namespace Services.Queries;

/// <summary>
/// Who did what (Synion.Docs#98): the account's history, every command a person sent in it, newest first. The store keeps an id
/// and a kind for each sender; the name is found here, when read: a member's email in a workspace, the person's own on their own
/// account, "Synion support" for an administrator, and nobody's for someone no longer in it (a former member: the history
/// stays, their address does not).
/// </summary>
public static class HistoryQueries
{
    public static void RegisterWith(QueryEndpoint endpoint, IDataReader reader)
    {
        endpoint.Register(new QueryRegistration(
            Schema: "list-changes",
            Version: "1.0",
            Description: "What was changed in this account, and by whom, newest first: each command a person sent — on the site (page), through their agent (agent), or Sudio support (admin) — with the project and production it changed. projectId or productionId narrows it to one. On a shared workspace's route it is the whole team's history; a person no longer in it reads as a former member. The steps the studio takes on its own (checks, notes, emails) are not listed.",
            ParametersSchema: """
                {
                  "description": "The account's history.",
                  "parameters": { "type": "object", "properties": {
                    "projectId":    { "type": "string", "description": "Only the changes of this project (its productions' included)." },
                    "productionId": { "type": "string", "description": "Only the changes of this production." },
                    "limit":        { "type": "integer", "minimum": 1, "maximum": 200, "default": 50 } } },
                  "response": { "type": "object", "properties": { "changes": { "type": "array", "items": { "type": "object", "properties": {
                    "id":           { "type": "string", "description": "The change's own id." },
                    "at":           { "type": ["string", "null"], "format": "date-time" },
                    "who":          { "type": "object", "properties": {
                                      "id":     { "type": "string", "description": "The person's id; empty for Sudio support (staff ids are not shown)." },
                                      "name":   { "type": ["string", "null"], "description": "Sudio support, for kind admin; null otherwise (the email names a person)." },
                                      "kind":   { "type": "string", "enum": ["page", "agent", "admin"], "description": "page = on the site (the pages or the director), agent = through their agent, admin = Sudio support." },
                                      "email":  { "type": ["string", "null"], "description": "The person's address while they are in this account; null for a former member and for Sudio support." },
                                      "former": { "type": "boolean", "description": "No longer in this workspace." } } },
                    "command":      { "type": ["string", "null"], "description": "What was sent: StartProject, RenameProduction, RenderVideo…" },
                    "event":        { "type": ["string", "null"], "description": "The first fact it recorded." },
                    "projectId":    { "type": ["string", "null"] },
                    "productionId": { "type": ["string", "null"] },
                    "correlationId": { "type": ["string", "null"], "description": "The correlationId the command was answered with: what the events stream names it by." } } } } } }
                }
                """,
            Execute: async (tenantId, p) =>
            {
                var project = QueryParameters.Get(p, "projectId")?.Trim().ToLowerInvariant();
                var production = QueryParameters.Get(p, "productionId")?.Trim().ToLowerInvariant();
                var (ok, changes) = await reader.TryGetChangesAsync(tenantId, project, production, QueryParameters.GetInt(p, "limit", 50, 1, 200));
                if (!ok) return QueryResult.Error("DATA_ERROR", "The history could not be read; try again.");

                var names = new Dictionary<string, (string? Email, bool Former)>(StringComparer.Ordinal);
                async Task<(string? Email, bool Former)> NameOf(string id)
                {
                    if (names.TryGetValue(id, out var known)) return known;
                    (string? Email, bool Former) found;
                    if (string.Equals(id, tenantId, StringComparison.OrdinalIgnoreCase))
                    {
                        var (read, own) = await reader.TryGetUserProfileAsync(id);
                        found = (read ? own?.Email : null, false);
                    }
                    else
                    {
                        // In it now, with an account still open: their address. Gone from it, or their account closed: a former member.
                        var (read, member) = await reader.TryGetMemberAsync(tenantId, id);
                        var (profileRead, profile) = read && member is not null ? await reader.TryGetUserProfileAsync(id) : (true, null);
                        found = read && profileRead && member is not null && profile is { ClosedAt: null } ? (member.Email, false) : (null, read && profileRead);
                    }
                    return names[id] = found;
                }

                var rows = new List<object>();
                foreach (var c in changes)
                {
                    var id = c.SenderId ?? string.Empty;
                    var admin = c.SenderKind == "admin";
                    var (email, former) = admin || id.Length == 0 ? ((string?)null, false) : await NameOf(id);
                    rows.Add(new
                    {
                        // Never the document's own id, which carries the stream it was recorded on: a stable stand-in for it.
                        id = OpaqueId(c.Id),
                        at = c.CreatedAt,
                        // Synion support is named, never identified: a staff member's id stays inside the platform.
                        who = new { id = admin ? string.Empty : id, kind = c.SenderKind, email, former, name = admin ? "Sudio support" : null },
                        command = c.CommandType,
                        @event = c.EventType,
                        projectId = c.ProjectId,
                        productionId = c.ProductionId,
                        correlationId = c.CorrelationId
                    });
                }
                return QueryResult.Ok(new { changes = rows });
            }));
    }

    /// <summary>A change's id as readers see it: the first 32 hex of the SHA-256 of its document id, stable across reads.</summary>
    public static string OpaqueId(string documentId) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(documentId)))[..32].ToLowerInvariant();
}
