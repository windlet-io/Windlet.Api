using Contracts;
using Contracts.Model;
using Contracts.Model.Accounting;

namespace Services.Queries;

/// <summary>
/// The read half of sharing by link: the shares of an account and, for each LIVE one, the link — minted at read time from
/// the share's own facts and never stored. Three kinds: a PROJECT opened read-only to a guest (2026-09-15), a PRODUCTION's
/// video (2026-10-01), whose link always plays the production's newest ready render and has no expiry, and a production's
/// STORYBOARD (2026-10-04), whose link always shows its newest ready storyboard, likewise without expiry. The link is the
/// owner's capability (the roomUrl rule): served on the tenant catalogue and the JWT host to the account, never on the
/// platform catalogue, never to a guest.
/// </summary>
public static class SharingQueries
{
    private const string ShareResponseSchema = """
        {
          "type": "object",
          "properties": {
            "id":          { "type": "string", "description": "The share id: the CorrelationId chosen in share-project, share-production or share-storyboard (revoke-share names it)." },
            "kind":        { "type": "string", "enum": ["project", "production", "storyboard"], "description": "project = a whole project opened read-only to a guest; production = one production's video, whose link always plays its newest ready render; storyboard = one production's storyboard, whose link always shows its newest ready storyboard." },
            "projectId":   { "type": "string" },
            "productionId": { "type": ["string", "null"], "description": "A video or storyboard link: the production whose newest ready render, or storyboard, it shows." },
            "label":       { "type": ["string", "null"], "description": "A project share: the owner's own note on who the link is for. DATA; never shown to the guest." },
            "status":      { "type": "string", "enum": ["live", "expired", "revoked", "ended"], "description": "live = the link works; expired = a project share whose time ran out (share again for a new link); revoked = the owner stopped it; ended = a video or storyboard link whose production or project was archived, or that has nothing ready to show (endedReason says which)." },
            "endedReason": { "type": ["string", "null"], "enum": ["archived", "no-render", "no-storyboard", null], "description": "Why a video or storyboard link ended: archived (the production or its project), no-render (a video link with nothing ready to play: render the production again and the same link plays it), or no-storyboard (a storyboard link with no ready storyboard left: design-storyboard again and the same link shows it)." },
            "link":        { "type": ["string", "null"], "format": "uri", "description": "The URL to hand the person — present only while live. A project share: anyone holding it can VIEW the project (read-only, never the account) until expiresAt or revoke-share. A video link: anyone holding it can WATCH the video and any website can embed it, until revoke-share or the production is archived. A storyboard link: anyone holding it can SEE the storyboard — its pictures and its words — and any website can embed it, until revoke-share or the production is archived. Give it only to whoever the person asked you to." },
            "embedUrl":    { "type": ["string", "null"], "format": "uri", "description": "A video or storyboard link while live: the bare player or board, the one page of the site another website may put in an iframe." },
            "embedHtml":   { "type": ["string", "null"], "description": "A video or storyboard link while live: the iframe to paste into a web page, exactly as given." },
            "videoUrl":    { "type": ["string", "null"], "format": "uri", "description": "A video link while live: the file itself (it redirects to a short-lived signed address), for a plain <video src>. Null on every other kind." },
            "sentTo":      { "type": "array", "description": "Where the link was sent by email (send-share), oldest first: each address the mail provider took and when. Empty when never sent.", "items": { "type": "object", "properties": { "email": { "type": "string" }, "at": { "type": "string", "format": "date-time" } } } },
            "lastSendError": { "type": ["string", "null"], "description": "The last send-share the mail provider refused for good (the address and its status); null once a later send is taken." },
            "createdAt":   { "type": "string", "format": "date-time" },
            "expiresAt":   { "type": ["string", "null"], "format": "date-time", "description": "A project share's end; null on a video or storyboard link, which has none." },
            "revokedAt":   { "type": ["string", "null"], "format": "date-time" }
          }
        }
        """;

    public static void RegisterWith(QueryEndpoint endpoint, IDataReader reader, AppSettings settings)
    {
        endpoint.Register(new QueryRegistration(
            Schema: "list-shares",
            Version: "1.0",
            Description: "The share links of this account, newest first, each with its kind, its status and — while live — the link itself. Three kinds: a PROJECT opened read-only to a guest (share-project); a PRODUCTION's video (share-production), whose link always plays the production's newest ready render — render again and every place the link went plays the new cut — and which also carries embedHtml for a web page and videoUrl for the file; and a production's STORYBOARD (share-storyboard), whose link always shows its newest ready storyboard, with embedHtml for a web page. After share-project, share-production or share-storyboard: poll every 5 seconds, never faster, until the new share appears (a miss in the first seconds is the projection catching up), then hand its link to the person you were asked to share with. Filter by projectId, productionId, kind (project | production | storyboard) and status (live | expired | revoked | ended).",
            ParametersSchema: $$"""
                {
                  "description": "List share links, newest first.",
                  "parameters": {
                    "type": "object",
                    "properties": {
                      "projectId":    { "type": ["string", "null"], "maxLength": 64, "description": "Optional: only this project's shares." },
                      "productionId": { "type": ["string", "null"], "maxLength": 64, "description": "Optional: only this production's video and storyboard links." },
                      "kind":         { "type": ["string", "null"], "enum": ["project", "production", "storyboard", null], "description": "Optional: only shares of this kind." },
                      "status":       { "type": ["string", "null"], "enum": ["live", "expired", "revoked", "ended", null], "description": "Optional: only shares in this state. Omit for all." },
                      "limit":        { "type": "integer", "minimum": 1, "maximum": 200, "default": 50 }
                    }
                  },
                  "response": { "type": "object", "properties": { "shares": { "type": "array", "items": {{ShareResponseSchema}} } } }
                }
                """,
            Execute: async (tenantId, p) =>
            {
                var projectId = QueryParameters.Get(p, "projectId")?.Trim().ToLowerInvariant();
                if (projectId is not null && !Guid.TryParse(projectId, out _)) return QueryResult.Error("INVALID_PARAMETER", "projectId must be the project's uuid.");
                var productionId = QueryParameters.Get(p, "productionId")?.Trim().ToLowerInvariant();
                if (productionId is not null && !Guid.TryParse(productionId, out _)) return QueryResult.Error("INVALID_PARAMETER", "productionId must be the production's uuid.");
                var kind = QueryParameters.Get(p, "kind")?.Trim().ToLowerInvariant();
                if (kind is not (null or ShareKinds.Project or ShareKinds.Production or ShareKinds.Storyboard)) return QueryResult.Error("INVALID_PARAMETER", "kind must be project, production or storyboard.");
                var status = QueryParameters.Get(p, "status")?.Trim().ToLowerInvariant();
                if (status is not (null or ShareStatus.Live or ShareStatus.Expired or ShareStatus.Revoked or ShareStatus.Ended)) return QueryResult.Error("INVALID_PARAMETER", "status must be live, expired, revoked or ended.");
                var limit = QueryParameters.GetInt(p, "limit", 50, 1, 200);
                // kind is the store's to filter, before the size (Copilot review, 2026-10-01); a status is DERIVED (expired, ended), so a
                // status filter reads the widest window the query allows and keeps the newest matching rows up to the limit.
                var (ok, shares) = await reader.TryGetSharesAsync(tenantId, projectId, status is null ? limit : 200, productionId, kind);
                if (!ok) return QueryResult.Error("DATA_ERROR", "The share store could not be read; try again.");
                var now = DateTime.UtcNow;
                var wires = new List<ShareWire>();
                foreach (var s in shares)
                {
                    var shaped = await ShapeAsync(s, now, settings, reader);
                    if (shaped is null) return QueryResult.Error("DATA_ERROR", "The studio's documents could not be read; try again.");
                    if (status is null || shaped.Status == status) wires.Add(shaped);
                    if (wires.Count == limit) break;
                }
                return QueryResult.Ok(new { shares = wires.Select(w => w.Body).ToArray() });
            }));

        endpoint.Register(new QueryRegistration(
            Schema: "get-share",
            Version: "1.0",
            Description: "One share link by id (the CorrelationId of share-project, share-production or share-storyboard), with its kind, its status and — while live — the link to hand the person (a video link also carries embedHtml and videoUrl, a storyboard link embedHtml). A 404 in the first seconds after sharing is the projection catching up: retry after 5 seconds.",
            ParametersSchema: $$"""
                {
                  "description": "Read one share by id.",
                  "parameters": {
                    "type": "object",
                    "required": ["shareId"],
                    "properties": { "shareId": { "type": "string", "minLength": 36, "maxLength": 36, "description": "The CorrelationId chosen in share-project, share-production or share-storyboard." } }
                  },
                  "response": {{ShareResponseSchema}}
                }
                """,
            Execute: async (tenantId, p) =>
            {
                var id = QueryParameters.Get(p, "shareId")?.Trim().ToLowerInvariant();
                if (id is null || !Guid.TryParse(id, out _)) return QueryResult.Error("INVALID_PARAMETER", "shareId must be the share's uuid.");
                var (ok, share) = await reader.TryGetShareAsync(tenantId, id);
                if (!ok) return QueryResult.Error("DATA_ERROR", "The share store could not be read; try again.");
                if (share is null) return QueryResult.Missing("SHARE_NOT_FOUND", $"No share '{id}' for this tenant. If you just shared, allow a few seconds and retry.");
                var shaped = await ShapeAsync(share, DateTime.UtcNow, settings, reader);
                return shaped is null ? QueryResult.Error("DATA_ERROR", "The studio's documents could not be read; try again.") : QueryResult.Ok(shaped.Body);
            }));
    }

    private sealed record ShareWire(string Status, object Body);

    /// <summary>Where the link was sent by email (Sudio.Docs#8): each address the mail provider took and when, oldest first; empty when never sent. The owner's own data.</summary>
    private static object[] SentTo(ShareDto s) => s.SentTo.Select(x => new { email = x.Email, at = x.At }).ToArray();

    /// <summary>A project share's guest link exists only while LIVE, on a host that holds the signing secret; it is the same URL every time it is read. Only a PROJECT share has one, said by name.</summary>
    public static string? Link(ShareDto s, DateTime nowUtc, AppSettings settings) =>
        settings.SharingEnabled && s.IsProject && s.IsLive(nowUtc) && s.ExpiresAt is { } expires
            ? $"{settings.SiteUrl.TrimEnd('/')}/g/{GuestAccessToken.Issue(s.TenantId, s.ProjectId, s.Id, expires, settings.SharingSigningSecret)}"
            : null;

    /// <summary>
    /// The wire of one share, by its kind, each named: a video link reads its production, project and newest render, a storyboard
    /// link its production, project and newest storyboard (null when the store did not answer). A kind this host does not know
    /// is served as what it is, with no link at all: it never falls through to a project's guest link.
    /// </summary>
    private static async Task<ShareWire?> ShapeAsync(ShareDto s, DateTime nowUtc, AppSettings settings, IDataReader reader)
    {
        if (s.IsProject) return new ShareWire(s.EffectiveStatus(nowUtc), ToWire(s, nowUtc, settings));
        if (s.IsStoryboard) return await StoryboardWireAsync(s, settings, reader);
        if (!s.IsProduction) return new ShareWire(s.EffectiveStatus(nowUtc), Linkless(s, nowUtc));
        var state = await VideoShares.StateAsync(s, reader);
        if (state is null) return null;
        var live = state.Status == ShareStatus.Live && settings.SharingEnabled && !string.IsNullOrWhiteSpace(s.LinkId);
        var key = live ? VideoLink.KeyFor(s.LinkId!, settings.SharingSigningSecret) : null;
        return new ShareWire(state.Status, new
        {
            id = s.Id,
            kind = ShareKinds.Production,
            projectId = s.ProjectId,
            productionId = s.ProductionId,
            label = (string?)null,
            status = state.Status,
            endedReason = state.EndedReason,
            link = key is null ? null : VideoShares.Link(settings.SiteUrl, key),
            embedUrl = key is null ? null : VideoShares.EmbedUrl(settings.SiteUrl, key),
            embedHtml = key is null ? null : VideoShares.EmbedHtml(VideoShares.EmbedUrl(settings.SiteUrl, key), state.Production?.Name ?? "Video", state.Render?.Width, state.Render?.Height),
            videoUrl = key is null ? null : VideoShares.VideoUrl(settings.SiteUrl, key),
            createdAt = s.CreatedAt,
            expiresAt = (DateTime?)null,
            revokedAt = s.RevokedAt,
            sentTo = SentTo(s),
            lastSendError = s.LastSendError
        });
    }

    /// <summary>A storyboard link (2026-10-04): live while its production and project are active and it has a ready storyboard to show; the link, the embed page and its iframe while live.</summary>
    private static async Task<ShareWire?> StoryboardWireAsync(ShareDto s, AppSettings settings, IDataReader reader)
    {
        var state = await StoryboardShares.StateAsync(s, reader);
        if (state is null) return null;
        var live = state.Status == ShareStatus.Live && settings.SharingEnabled && !string.IsNullOrWhiteSpace(s.LinkId);
        var key = live ? StoryboardLink.KeyFor(s.LinkId!, settings.SharingSigningSecret) : null;
        return new ShareWire(state.Status, new
        {
            id = s.Id,
            kind = ShareKinds.Storyboard,
            projectId = s.ProjectId,
            productionId = s.ProductionId,
            label = (string?)null,
            status = state.Status,
            endedReason = state.EndedReason,
            link = key is null ? null : StoryboardShares.Link(settings.SiteUrl, key),
            embedUrl = key is null ? null : StoryboardShares.EmbedUrl(settings.SiteUrl, key),
            embedHtml = key is null ? null : StoryboardShares.EmbedHtml(StoryboardShares.EmbedUrl(settings.SiteUrl, key), StoryboardShares.TitleOf(state.Storyboard)),
            videoUrl = (string?)null,
            createdAt = s.CreatedAt,
            expiresAt = (DateTime?)null,
            revokedAt = s.RevokedAt,
            sentTo = SentTo(s),
            lastSendError = s.LastSendError
        });
    }

    /// <summary>A share of a kind this host does not know (written by a newer projector): listed as it is, opening nothing.</summary>
    private static object Linkless(ShareDto s, DateTime nowUtc) => new
    {
        id = s.Id,
        kind = s.KindOrProject,
        projectId = s.ProjectId,
        productionId = s.ProductionId,
        label = (string?)null,
        status = s.EffectiveStatus(nowUtc),
        endedReason = (string?)null,
        link = (string?)null,
        embedUrl = (string?)null,
        embedHtml = (string?)null,
        videoUrl = (string?)null,
        createdAt = s.CreatedAt,
        expiresAt = s.ExpiresAt,
        revokedAt = s.RevokedAt,
            sentTo = SentTo(s),
            lastSendError = s.LastSendError
    };

    public static object ToWire(ShareDto s, DateTime nowUtc, AppSettings settings) => new
    {
        id = s.Id,
        kind = ShareKinds.Project,
        projectId = s.ProjectId,
        productionId = (string?)null,
        label = s.Label,
        status = s.EffectiveStatus(nowUtc),
        endedReason = (string?)null,
        link = Link(s, nowUtc, settings),
        embedUrl = (string?)null,
        embedHtml = (string?)null,
        videoUrl = (string?)null,
        createdAt = s.CreatedAt,
        expiresAt = s.ExpiresAt,
        revokedAt = s.RevokedAt,
            sentTo = SentTo(s),
            lastSendError = s.LastSendError
    };
}
