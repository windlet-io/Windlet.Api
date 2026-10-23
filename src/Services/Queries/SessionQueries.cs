using Contracts;
using Contracts.Model.Capturing;

namespace Services.Queries;

/// <summary>
/// Held sessions: what an agent polls after request-session and what the human's session page reads. The session
/// itself never appears here — only its state, its deadlines, the human's page link and (while the room is open)
/// the room link the page connects to.
/// </summary>
public static class SessionQueries
{
    private const string SessionResponseSchema = """
        {
          "type": "object",
          "properties": {
            "id":            { "type": "string", "description": "The session id — the CorrelationId chosen in request-session; SessionId for record-walkthrough and for its rehearsal (rehearse-walkthrough)." },
            "projectId":     { "type": ["string", "null"] },
            "origin":        { "type": "string", "description": "The site the session is valid for." },
            "status":        { "type": "string", "enum": ["pending", "ready", "expired", "dropped"], "description": "pending = the sign-in room is open, the human has not handed over yet; ready = usable by record-walkthrough until expiresAt; expired = the room closed unused, the session ran out, or the site signed it out (signedOutAt) — request again; dropped = forgotten." },
            "pageUrl":       { "type": "string", "description": "The HUMAN's page: show it to the person you work for and ask them to sign in there and hand the session over. It needs their Sudio sign-in; you cannot use it." },
            "requestedAt":   { "type": "string", "format": "date-time" },
            "roomExpiresAt": { "type": "string", "format": "date-time", "description": "When the sign-in room closes if nobody hands over." },
            "readyAt":       { "type": ["string", "null"], "format": "date-time" },
            "expiresAt":     { "type": ["string", "null"], "format": "date-time", "description": "When a ready session stops being usable." },
            "droppedAt":     { "type": ["string", "null"], "format": "date-time" },
            "signedOutAt":   { "type": ["string", "null"], "format": "date-time", "description": "When a rehearsal or recording found the SITE had ended the login (its sign-in page instead of the start page). From then on nothing can use the session, whatever expiresAt said: status reads expired (or dropped once the person drops it). Ask the human to sign in again." }
          }
        }
        """;

    public static void RegisterWith(QueryEndpoint endpoint, IDataReader reader, string siteUrl = "https://sudio.io")
    {
        endpoint.Register(new QueryRegistration(
            Schema: "get-session",
            Version: "1.0",
            Description: "One held session by id. After request-session: show pageUrl to the human, then poll every few seconds until status is ready (they signed in and handed over) — then record-walkthrough with SessionId. expired or dropped = request a new one. A 404 in the first second is the projection catching up.",
            ParametersSchema: $$"""
                {
                  "description": "Read one held session by id.",
                  "parameters": {
                    "type": "object",
                    "required": ["sessionId"],
                    "properties": { "sessionId": { "type": "string", "minLength": 36, "maxLength": 36, "description": "The CorrelationId of request-session." } }
                  },
                  "response": {{SessionResponseSchema}}
                }
                """,
            Execute: async (tenantId, p) =>
            {
                var id = QueryParameters.Get(p, "sessionId")?.Trim().ToLowerInvariant();
                if (id is null || !Guid.TryParse(id, out _)) return QueryResult.Error("INVALID_PARAMETER", "sessionId must be the session's uuid.");
                var (ok, session) = await reader.TryGetSessionAsync(tenantId, id);
                if (!ok) return QueryResult.Error("DATA_ERROR", "The session store could not be read; try again.");
                if (session is null) return QueryResult.Missing("SESSION_NOT_FOUND", $"No session '{id}' for this tenant. If you just requested it, allow a second and retry.");
                return QueryResult.Ok(ToWire(session, DateTime.UtcNow, siteUrl, forHuman: false));
            }));

        endpoint.Register(new QueryRegistration(
            Schema: "list-sessions",
            Version: "1.0",
            Description: "The tenant's held sessions, newest first, with their state. Use it to find a session that is still ready before asking the human to sign in again.",
            ParametersSchema: $$"""
                {
                  "description": "List held sessions, newest first.",
                  "parameters": { "type": "object", "properties": { "limit": { "type": "integer", "minimum": 1, "maximum": 100, "default": 20 } } },
                  "response": { "type": "object", "properties": { "sessions": { "type": "array", "items": {{SessionResponseSchema}} } } }
                }
                """,
            Execute: async (tenantId, p) =>
            {
                var limit = QueryParameters.GetInt(p, "limit", 20, 1, 100);
                var (ok, sessions) = await reader.TryGetSessionsAsync(tenantId, limit);
                if (!ok) return QueryResult.Error("DATA_ERROR", "The session store could not be read; try again.");
                return QueryResult.Ok(new { sessions = sessions.Select(s => ToWire(s, DateTime.UtcNow, siteUrl, forHuman: false)).ToArray() });
            }));
    }

    /// <summary>The room link is for the HUMAN's page only (forHuman, served by the JWT host to the signed-in owner) and only while the room is open; agents never receive it.</summary>
    public static object ToWire(SessionDto s, DateTime nowUtc, string siteUrl, bool forHuman)
    {
        var status = s.EffectiveStatus(nowUtc);
        return new
        {
            id = s.Id,
            projectId = s.ProjectId,
            origin = s.Origin,
            status,
            pageUrl = $"{siteUrl.TrimEnd('/')}/tenants/{s.TenantId}/sessions/{s.Id}",
            roomUrl = forHuman && status == "pending" ? s.RoomUrl : null,
            requestedAt = s.RequestedAt,
            roomExpiresAt = s.RoomExpiresAt,
            readyAt = s.ReadyAt,
            expiresAt = s.ExpiresAt,
            droppedAt = s.DroppedAt,
            signedOutAt = s.SignedOutAt
        };
    }
}
