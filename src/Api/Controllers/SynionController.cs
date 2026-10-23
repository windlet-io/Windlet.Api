using Api.Auth;
using CloudEventData;
using Contracts;
using Contracts.Model;
using Contracts.Model.Accounting;
using Contracts.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Services;
using Services.Queries;
using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using System.Text.Json.Nodes;

namespace Api.Controllers;

/// <summary>
/// The user-facing API (JWT from Hanko): what the Synion web UI's colocated proxies call. It serves
/// the account (profile, API keys) and the same studio read models the BEST surface serves — one
/// implementation behind both. Route base: /api/synion.
/// </summary>
[Authorize]
[Route("api/[controller]")]
[ApiController]
public class SynionController(
    IDataReader dataReader,
    ICloudEventsHandler cloudEventsHandler,
    ISchemaProvider schemaProvider,
    IQueryEndpoint queries,
    AppSettings settings,
    CompositionExpectations expectations,
    IBestEnvelopeNormalizer envelopeNormalizer,
    ILogger<SynionController> logger,
    IStoredDocuments? storedDocuments = null) : ControllerBase
{
    private static readonly System.Text.Json.JsonSerializerOptions WebJson = new(System.Text.Json.JsonSerializerDefaults.Web);

    /// <summary>
    /// GET tenants/{tenantId} — the account: the profile (the BEST get-tenant-profile answer), and how the person stands to it
    /// (`standing`: own, owner or member of a shared workspace, Synion.Docs#94), so the page offers only what they may do.
    /// </summary>
    [HttpGet("tenants/{tenantId}")]
    public async Task<IActionResult> GetTenant(string tenantId)
    {
        var result = await queries.ExecuteAsync(tenantId, "get-tenant-profile", new Dictionary<string, string?>());
        if (result.IsNotFound) return NotFound(new { error = result.ErrorMessage });
        if (result.IsError) return StatusCode(StatusCodes.Status502BadGateway, new { error = result.ErrorMessage });
        if (JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(result.Data, WebJson)) is JsonObject profile)
        {
            profile["standing"] = WorkspaceAccess.Standing(User, tenantId);
            return Ok(profile);
        }
        return Ok(result.Data);
    }

    /// <summary>HEAD tenants/{tenantId} — "does this tenant exist yet?" for the UI's onboarding flow.</summary>
    [HttpHead("tenants/{tenantId}")]
    public async Task<IActionResult> TenantExists(string tenantId)
    {
        var (ok, profile) = await dataReader.TryGetUserProfileAsync(tenantId);
        if (!ok) return StatusCode(StatusCodes.Status502BadGateway);
        return profile is null ? NotFound() : NoContent();
    }

    // ── The studio, as the human sees it (the project page): the SAME queries an agent reads ──

    /// <summary>GET tenants/{tenantId}/projects[?status=active|archived&limit=] — list-projects.</summary>
    [HttpGet("tenants/{tenantId}/projects")]
    public async Task<IActionResult> ListProjects(string tenantId, [FromQuery] string? status, [FromQuery] int? limit)
    {
        var p = new Dictionary<string, string?> { ["status"] = status, ["limit"] = limit?.ToString() };
        var result = await queries.ExecuteAsync(tenantId, "list-projects", p);
        if (result.IsError) return StatusCode(StatusCodes.Status502BadGateway, new { error = result.ErrorMessage });
        return Ok(result.Data);
    }

    /// <summary>GET tenants/{tenantId}/projects/{projectId} — get-project.</summary>
    [HttpGet("tenants/{tenantId}/projects/{projectId}")]
    public async Task<IActionResult> GetProject(string tenantId, string projectId)
    {
        var result = await queries.ExecuteAsync(tenantId, "get-project", new Dictionary<string, string?> { ["projectId"] = projectId });
        if (result.IsNotFound) return NotFound(new { error = result.ErrorMessage });
        if (result.IsError) return StatusCode(StatusCodes.Status502BadGateway, new { error = result.ErrorMessage });
        return Ok(result.Data);
    }

    /// <summary>
    /// GET tenants/{tenantId}/projects/{projectId}/assets[?kind=&status=&productionId=&cursor=] — one page of list-assets for a
    /// project (ready assets carry a signed downloadUrl), with total and nextCursor so the page can say how much of
    /// the library it is showing and ask for the rest.
    /// </summary>
    [HttpGet("tenants/{tenantId}/projects/{projectId}/assets")]
    public async Task<IActionResult> ListProjectAssets(string tenantId, string projectId, [FromQuery] string? kind, [FromQuery] string? status, [FromQuery] string? productionId, [FromQuery] string? cursor)
    {
        var p = new Dictionary<string, string?> { ["projectId"] = projectId, ["kind"] = kind, ["status"] = status, ["productionId"] = productionId, ["limit"] = "200", ["cursor"] = cursor };
        var result = await queries.ExecuteAsync(tenantId, "list-assets", p);
        if (result.IsError) return StatusCode(StatusCodes.Status502BadGateway, new { error = result.ErrorMessage });
        return Ok(result.Data);
    }

    /// <summary>
    /// GET tenants/{tenantId}/projects/{projectId}/assets/by-id?assetId= — get-asset for ONE asset, whatever its age.
    /// The list above is the newest 200, and a project's library outgrows that fast (one narration asset per scene, per
    /// take): the dotQuant project had 919 assets newer than its own logo, so the brand kit showed no logo while every
    /// render carried one. Anything a page names by id — the logo, a production's footage, intro or music bed — is read
    /// here instead of hoped for in a page of the newest.
    /// </summary>
    [HttpGet("tenants/{tenantId}/projects/{projectId}/assets/by-id")]
    public async Task<IActionResult> GetProjectAsset(string tenantId, string projectId, [FromQuery] string assetId)
    {
        var result = await queries.ExecuteAsync(tenantId, "get-asset", new Dictionary<string, string?> { ["assetId"] = assetId });
        if (result.IsNotFound) return NotFound(new { error = result.ErrorMessage });
        if (result.IsError) return StatusCode(StatusCodes.Status502BadGateway, new { error = result.ErrorMessage });
        return Ok(result.Data);
    }

    /// <summary>GET tenants/{tenantId}/support — the person's own support thread (the drawer reads it; the same query an agent may read).</summary>
    [HttpGet("tenants/{tenantId}/support")]
    [PersonalAccount]
    public async Task<IActionResult> GetSupportThread(string tenantId, [FromQuery] int? limit)
    {
        var result = await queries.ExecuteAsync(tenantId, "get-support-thread", new Dictionary<string, string?> { ["limit"] = limit?.ToString() });
        if (result.IsError) return StatusCode(StatusCodes.Status502BadGateway, new { error = result.ErrorMessage });
        return Ok(result.Data);
    }

    /// <summary>
    /// GET tenants/{tenantId}/projects/{projectId}/productions: list-productions for one project (the videos inside it).
    /// status=all on purpose: the query leaves archived videos out by default, for an agent listing the work still in
    /// play, but the project page shows them — folded away under the open ones — so the owner can find what they closed.
    /// </summary>
    [HttpGet("tenants/{tenantId}/projects/{projectId}/productions")]
    public async Task<IActionResult> ListProjectProductions(string tenantId, string projectId)
    {
        var result = await queries.ExecuteAsync(tenantId, "list-productions", new Dictionary<string, string?> { ["projectId"] = projectId, ["limit"] = "100", ["status"] = "all" });
        if (result.IsError) return StatusCode(StatusCodes.Status502BadGateway, new { error = result.ErrorMessage });
        return Ok(result.Data);
    }

    /// <summary>GET tenants/{tenantId}/projects/{projectId}/productions/{productionId}: get-production (a production of another project is not found here).</summary>
    [HttpGet("tenants/{tenantId}/projects/{projectId}/productions/{productionId}")]
    public async Task<IActionResult> GetProduction(string tenantId, string projectId, string productionId)
    {
        // The project is checked TYPED on the production read, as the guest surface checks it (Services/GuestSurface.cs), never by
        // reflection on the answer's anonymous object (2026-10-07, Synion.Docs#5).
        var (ok, found) = await dataReader.TryGetProductionAsync(tenantId, productionId.Trim().ToLowerInvariant());
        if (!ok) return StatusCode(StatusCodes.Status502BadGateway, new { error = "The production could not be read right now." });
        if (found is null || !string.Equals(found.ProjectId, projectId, StringComparison.OrdinalIgnoreCase)) return NotFound(new { error = "No such production in this project." });
        var result = await queries.ExecuteAsync(tenantId, "get-production", new Dictionary<string, string?> { ["productionId"] = productionId });
        if (result.IsNotFound) return NotFound(new { error = result.ErrorMessage });
        if (result.IsError) return StatusCode(StatusCodes.Status502BadGateway, new { error = result.ErrorMessage });
        return Ok(result.Data);
    }

    /// <summary>GET tenants/{tenantId}/projects/{projectId}/looks — list-looks for one project: the studio's four and the looks this platform had written for itself (design-look, 2026-09-12).</summary>
    [HttpGet("tenants/{tenantId}/projects/{projectId}/looks")]
    public async Task<IActionResult> ListProjectLooks(string tenantId, string projectId)
    {
        var result = await queries.ExecuteAsync(tenantId, "list-looks", new Dictionary<string, string?> { ["projectId"] = projectId });
        if (result.IsError) return StatusCode(StatusCodes.Status502BadGateway, new { error = result.ErrorMessage });
        return Ok(result.Data);
    }

    /// <summary>
    /// GET tenants/{tenantId}/projects/{projectId}/shares — list-shares for one project: each share's state and, while live, the
    /// link the owner copies (2026-09-15). ?productionId= and ?kind= narrow it: the production page reads its video link (2026-10-01).
    /// </summary>
    [HttpGet("tenants/{tenantId}/projects/{projectId}/shares")]
    public async Task<IActionResult> ListProjectShares(string tenantId, string projectId, [FromQuery] string? productionId = null, [FromQuery] string? kind = null)
    {
        var result = await queries.ExecuteAsync(tenantId, "list-shares", new Dictionary<string, string?> { ["projectId"] = projectId, ["productionId"] = productionId, ["kind"] = kind, ["limit"] = "100" });
        // A filter the query refuses (?kind=video) is the caller's mistake, not the store's (Copilot review, 2026-10-01).
        if (result.IsError && result.ErrorCode == "INVALID_PARAMETER") return BadRequest(new { error = result.ErrorMessage });
        if (result.IsError) return StatusCode(StatusCodes.Status502BadGateway, new { error = result.ErrorMessage });
        return Ok(result.Data);
    }

    // ── Shared workspaces (Synion.Docs#94): the switcher, the members page and the invitations, read as an agent reads them ──

    /// <summary>GET tenants/{tenantId}/workspaces — list-workspaces: the person's own account and the workspaces they are in.</summary>
    [HttpGet("tenants/{tenantId}/workspaces")]
    [PersonalAccount]
    public Task<IActionResult> ListWorkspaces(string tenantId) => WorkspaceRead(tenantId, "list-workspaces");

    /// <summary>GET tenants/{tenantId}/members — list-workspace-members: who is in a workspace and the invitations waiting.</summary>
    [HttpGet("tenants/{tenantId}/members")]
    public Task<IActionResult> ListMembers(string tenantId) => WorkspaceRead(tenantId, "list-workspace-members");

    /// <summary>GET tenants/{tenantId}/invitations — list-invitations: the invitations waiting for the person.</summary>
    [HttpGet("tenants/{tenantId}/invitations")]
    [PersonalAccount]
    public Task<IActionResult> ListInvitations(string tenantId) => WorkspaceRead(tenantId, "list-invitations");

    /// <summary>GET tenants/{tenantId}/changes — list-changes (Synion.Docs#98): the account's history, a project's or a production's, newest first.</summary>
    [HttpGet("tenants/{tenantId}/changes")]
    public Task<IActionResult> ListChanges(string tenantId, [FromQuery] string? projectId, [FromQuery] string? productionId, [FromQuery] int? limit) =>
        WorkspaceRead(tenantId, "list-changes", new Dictionary<string, string?> { ["projectId"] = projectId, ["productionId"] = productionId, ["limit"] = limit?.ToString() });

    /// <summary>GET tenants/{tenantId}/presence — list-presence (Synion.Docs#99): who is on the account's views now, the caller's own marked.</summary>
    [HttpGet("tenants/{tenantId}/presence")]
    public Task<IActionResult> ListPresence(string tenantId, [FromQuery] string? projectId, [FromQuery] string? productionId) =>
        WorkspaceRead(tenantId, "list-presence", new Dictionary<string, string?>
        {
            ["projectId"] = projectId, ["productionId"] = productionId, [QueryEndpoint.CallerParameter] = WorkspaceAccess.PersonOf(User)
        });

    private async Task<IActionResult> WorkspaceRead(string tenantId, string query, Dictionary<string, string?>? parameters = null)
    {
        var result = await queries.ExecuteAsync(tenantId, query, parameters ?? new Dictionary<string, string?>());
        if (result.IsError && result.ErrorCode == "INVALID_PARAMETER") return BadRequest(new { error = result.ErrorMessage });
        if (result.IsError) return StatusCode(StatusCodes.Status502BadGateway, new { error = result.ErrorMessage });
        return Ok(result.Data);
    }

    /// <summary>GET tenants/{tenantId}/projects/{projectId}/scripts — list-scripts for one project.</summary>
    [HttpGet("tenants/{tenantId}/projects/{projectId}/scripts")]
    public async Task<IActionResult> ListProjectScripts(string tenantId, string projectId)
    {
        var result = await queries.ExecuteAsync(tenantId, "list-scripts", new Dictionary<string, string?> { ["projectId"] = projectId, ["limit"] = "100" });
        if (result.IsError) return StatusCode(StatusCodes.Status502BadGateway, new { error = result.ErrorMessage });
        return Ok(result.Data);
    }

    /// <summary>GET tenants/{tenantId}/sessions — the held sessions, newest first (list-sessions), for the human's overview.</summary>
    [HttpGet("tenants/{tenantId}/sessions")]
    public async Task<IActionResult> ListSessions(string tenantId)
    {
        var result = await queries.ExecuteAsync(tenantId, "list-sessions", new Dictionary<string, string?> { ["limit"] = "100" });
        if (result.IsError) return StatusCode(StatusCodes.Status502BadGateway, new { error = result.ErrorMessage });
        return Ok(result.Data);
    }

    /// <summary>GET tenants/{tenantId}/sessions/{sessionId} — the held session for the HUMAN's sign-in room page: state, deadlines and, while the room is open, the room link (never served to agents).</summary>
    [HttpGet("tenants/{tenantId}/sessions/{sessionId}")]
    public async Task<IActionResult> GetSession(string tenantId, string sessionId)
    {
        if (!Guid.TryParse(sessionId, out _)) return NotFound(new { error = "Not a session id." });
        var (ok, session) = await dataReader.TryGetSessionAsync(tenantId, sessionId.ToLowerInvariant());
        if (!ok) return StatusCode(StatusCodes.Status502BadGateway, new { error = "The session store could not be read; try again." });
        if (session is null) return NotFound(new { error = "No such session on this account." });
        return Ok(Services.Queries.SessionQueries.ToWire(session, DateTime.UtcNow, settings.SiteUrl, forHuman: true));
    }

    /// <summary>
    /// GET tenants/{tenantId}/storyboards/{storyboardId} — one storyboard by the CorrelationId of the command that made it, for the
    /// director console's board card (2026-10-21, Sudio.Docs#126): get-asset of asset://storyboard/{id}, its panels with their
    /// signed pictures. The PERSON's page reads it; the director never does (Sudio.Docs#125).
    /// </summary>
    [HttpGet("tenants/{tenantId}/storyboards/{storyboardId}")]
    public async Task<IActionResult> GetStoryboard(string tenantId, string storyboardId)
    {
        if (!Guid.TryParse(storyboardId, out _)) return NotFound(new { error = "Not a storyboard id." });
        var result = await queries.ExecuteAsync(tenantId, "get-asset", new Dictionary<string, string?> { ["assetId"] = $"{Services.Storyboards.AssetPrefix}{storyboardId.ToLowerInvariant()}" });
        if (result.IsNotFound) return NotFound(new { error = result.ErrorMessage });
        if (result.IsError) return StatusCode(StatusCodes.Status502BadGateway, new { error = result.ErrorMessage });
        return Ok(result.Data);
    }

    /// <summary>DELETE tenants/{tenantId}/sessions/{sessionId} — the human forgets a held session (DropSession); 202 either way.</summary>
    [HttpDelete("tenants/{tenantId}/sessions/{sessionId}")]
    public async Task<IActionResult> DropSession(string tenantId, string sessionId)
    {
        if (!Guid.TryParse(sessionId, out _)) return NotFound(new { error = "Not a session id." });
        var ce = new CloudEventRequest
        {
            Id = Guid.NewGuid().ToString(),
            Type = "DropSession",
            Source = new Uri("capturer", UriKind.Relative),
            DataContentType = "application/json",
            DataSchema = new Uri("drop-session/1.0", UriKind.Relative),
            Data = new JsonObject { ["CorrelationId"] = sessionId.ToLowerInvariant(), ["TenantId"] = tenantId }
        };
        await cloudEventsHandler.Process(ce, sender: CommandSenders.From(User));
        logger.LogInformation("Session dropped by its owner for tenant {TenantId}", tenantId);
        return Accepted(new { dropped = true });
    }

    // ── Agent self-onboarding (the activation page) ───────────────────────────

    /// <summary>
    /// GET tenants/{tenantId}/registrations/{userCode} — what the signed-in human is about to approve:
    /// the registration id (needed by approve/deny-registration), the agent label and the expiry.
    /// Only live PENDING registrations resolve; a wrong code is a plain 404.
    /// </summary>
    [HttpGet("tenants/{tenantId}/registrations/{userCode}")]
    [PersonalAccount]
    public async Task<IActionResult> ResolveRegistration(string tenantId, string userCode, [FromServices] WrongCodes wrongCodes)
    {
        // A code names someone else's registration (Synion.Docs#23): five wrong ones in fifteen minutes, and the person waits.
        if (TooManyWrongCodes(tenantId, wrongCodes) is { } refused) return refused;
        if (!Services.UserCode.IsValid(userCode)) return WrongCode(tenantId, wrongCodes);
        var (ok, r) = await dataReader.TryGetPendingRegistrationByUserCodeAsync(Services.UserCode.Normalize(userCode));
        if (!ok) return StatusCode(StatusCodes.Status502BadGateway, new { error = "The registration store could not be read; try again." });
        if (r is null || r.EffectiveStatus(DateTime.UtcNow) != Contracts.Model.Accounting.RegistrationStatus.Pending)
            return WrongCode(tenantId, wrongCodes);
        return Ok(new { registrationId = r.Id, agentLabel = r.AgentLabel, userCode = Services.UserCode.Format(Services.UserCode.Normalize(r.UserCode)), expiresAt = r.ExpiresAt, keyModel = "single-key" });
    }

    /// <summary>The person's decisions on a registration, each checked against the code it carries (Synion.Docs#23).</summary>
    private static readonly HashSet<string> RegistrationDecisions = new(["approve-registration", "deny-registration"], StringComparer.OrdinalIgnoreCase);

    /// <summary>A person with too many wrong codes is refused, and told when to try again (Synion.Docs#23); null when they may try.</summary>
    private IActionResult? TooManyWrongCodes(string person, WrongCodes wrongCodes)
    {
        if (wrongCodes.Wait(person) is not { } wait) return null;
        logger.LogWarning("Activation refused for {TenantId}: {Limit} wrong codes in {Minutes} minutes", person, WrongCodes.Limit, wrongCodes.Window.TotalMinutes);
        Response.Headers.RetryAfter = ((int)Math.Ceiling(wait.TotalSeconds)).ToString();
        return StatusCode(StatusCodes.Status429TooManyRequests,
            new { error = $"Too many wrong codes: {WrongCodes.Limit} in {wrongCodes.Window.TotalMinutes:0} minutes. Wait up to {wrongCodes.Window.TotalMinutes:0} minutes, then try again." });
    }

    /// <summary>A wrong code: counted against the person, and logged as a count, never as the code (Synion.Docs#23).</summary>
    private IActionResult WrongCode(string person, WrongCodes wrongCodes)
    {
        var misses = wrongCodes.Miss(person);
        logger.LogWarning("Wrong activation code from {TenantId}: {Misses} of {Limit} in {Minutes} minutes", person, misses, WrongCodes.Limit, wrongCodes.Window.TotalMinutes);
        return NotFound(new { error = "No pending registration for that code." });
    }

    // ── API keys ──────────────────────────────────────────────────────────────

    /// <summary>
    /// POST tenants/{tenantId}/apikeys — mints a key, records its SHA-256 hash via GenerateApiKey and
    /// returns the plaintext ONCE as a bare string. It is never stored and cannot be recovered.
    /// </summary>
    [HttpPost("tenants/{tenantId}/apikeys")]
    [PersonalAccount]
    public async Task<IActionResult> GenerateApiKey(string tenantId)
    {
        // A closed account takes no key: the Accounting component records none, so a key shown here would never work.
        // The person is still signed in on the site after closing it, so the page is told in words.
        var (read, profile) = await dataReader.TryGetUserProfileAsync(tenantId);
        if (!read) return StatusCode(StatusCodes.Status502BadGateway, new { error = "The account could not be read; try again." });
        if (profile?.ClosedAt is not null) return Conflict(new { error = "This account is closed, so it takes no new key." });

        var key = Convert.ToBase64String(Guid.NewGuid().ToByteArray()).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var hash = AuthConstants.Sha256Hex(key);

        var ce = new CloudEventRequest
        {
            Id = Guid.NewGuid().ToString(),
            Type = "GenerateApiKey",
            Source = new Uri("accounting", UriKind.Relative),
            DataContentType = "application/json",
            DataSchema = new Uri("generate-api-key/1.0", UriKind.Relative),
            Data = new JsonObject { ["Hash"] = hash, ["TenantId"] = tenantId }
        };
        await cloudEventsHandler.Process(ce, sender: CommandSenders.From(User));
        logger.LogInformation("API key generated for tenant {TenantId} (hash recorded, plaintext returned once)", tenantId);
        return Content(key, "text/plain");
    }

    /// <summary>DELETE tenants/{tenantId}/apikeys — drops the current key via RevokeApiKey (idempotent; 202 either way).</summary>
    [HttpDelete("tenants/{tenantId}/apikeys")]
    [PersonalAccount]
    public async Task<IActionResult> RevokeApiKey(string tenantId)
    {
        var ce = new CloudEventRequest
        {
            Id = Guid.NewGuid().ToString(),
            Type = "RevokeApiKey",
            Source = new Uri("accounting", UriKind.Relative),
            DataContentType = "application/json",
            DataSchema = new Uri("revoke-api-key/1.0", UriKind.Relative),
            Data = new JsonObject { ["TenantId"] = tenantId }
        };
        await cloudEventsHandler.Process(ce, sender: CommandSenders.From(User));
        logger.LogInformation("API key revoked for tenant {TenantId}", tenantId);
        return Accepted(new { revoked = true });
    }

    // ── YouTube (2026-09-10): the human connects the channel once; publish-to-youtube then works from the UI and the BEST surface alike ──

    /// <summary>GET tenants/{tenantId}/integrations/youtube/connect-url — where the site sends the person to consent (Google's screen). 409 when the lane is off.</summary>
    [HttpGet("tenants/{tenantId}/integrations/youtube/connect-url")]
    [AccountOwner]
    public IActionResult YouTubeConnectUrl(string tenantId, [FromServices] YouTubeConnector youtube)
    {
        if (!youtube.CanExchange) return Conflict(new { error = "Connecting a channel needs the platform's Google client, which is not configured here." });
        return Ok(new { url = youtube.BuildConsentUrl(tenantId, DateTime.UtcNow) });
    }

    /// <summary>
    /// POST integrations/youtube/callback {code, state, error} — the site relays Google's callback (the signed-in person's session
    /// vouches for it). The state names the tenant and expires in 15 minutes; it must be the caller's. The code becomes a refresh
    /// token, the channel is read, and connect-youtube records both on the account (the token encrypted there). Nothing is stored here.
    /// </summary>
    [HttpPost("integrations/youtube/callback")]
    public async Task<IActionResult> YouTubeCallback([FromBody] YouTubeCallbackBody body, [FromServices] YouTubeConnector youtube, CancellationToken ct)
    {
        var tenant = youtube.TenantOfState(body.State, DateTime.UtcNow);
        if (tenant is null) return BadRequest(new { error = "The connection request expired or was tampered with; start again from the account page." });
        var caller = User.FindFirst("TenantId")?.Value ?? User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub");
        if (!string.IsNullOrWhiteSpace(caller) && !string.Equals(caller, tenant, StringComparison.Ordinal))
        {
            // A shared workspace's channel is connected by its owner, with their own session (Synion.Docs#94).
            var (read, owns) = await WorkspaceAccess.OwnsAsync(dataReader, caller, tenant);
            if (!read) return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "The workspace's members could not be read; try again." });
            if (!owns) return StatusCode(StatusCodes.Status403Forbidden, new { error = "This connection was started by another account." });
        }
        if (!string.IsNullOrWhiteSpace(body.Error)) return BadRequest(new { error = $"Google reported: {body.Error}. Nothing was connected." });
        if (string.IsNullOrWhiteSpace(body.Code)) return BadRequest(new { error = "Google sent no code. Start again from the account page." });

        var (refresh, access, scope, exchangeError) = await youtube.ExchangeCodeAsync(body.Code, ct);
        if (exchangeError is not null) return StatusCode(StatusCodes.Status502BadGateway, new { error = exchangeError });
        var (channelId, channelTitle, channelError) = await youtube.ReadChannelAsync(access!, ct);
        if (channelError is not null) return BadRequest(new { error = channelError });

        var ce = new CloudEventRequest
        {
            Id = Guid.NewGuid().ToString(),
            Type = "ConnectYouTube",
            Source = new Uri("accounting", UriKind.Relative),
            DataContentType = "application/json",
            DataSchema = new Uri("connect-youtube/1.0", UriKind.Relative),
            Data = new JsonObject { ["TenantId"] = tenant, ["ChannelId"] = channelId, ["ChannelTitle"] = channelTitle, ["RefreshToken"] = refresh, ["Scope"] = scope }
        };
        await cloudEventsHandler.Process(ce, sender: CommandSenders.From(User));
        logger.LogInformation("YouTube channel {Channel} connected for tenant {TenantId}", channelId, tenant);
        return Ok(new { tenantId = tenant, channelId, channelTitle });
    }

    public sealed record YouTubeCallbackBody(string? Code, string? State, string? Error);

    /// <summary>GET tenants/{tenantId}/publications[?projectId=&productionId=] — list-publications (renders put on YouTube).</summary>
    [HttpGet("tenants/{tenantId}/publications")]
    public async Task<IActionResult> ListPublications(string tenantId, [FromQuery] string? projectId, [FromQuery] string? productionId)
    {
        var p = new Dictionary<string, string?> { ["projectId"] = projectId, ["productionId"] = productionId, ["limit"] = "100" };
        var result = await queries.ExecuteAsync(tenantId, "list-publications", p);
        if (result.IsError) return StatusCode(StatusCodes.Status502BadGateway, new { error = result.ErrorMessage });
        return Ok(result.Data);
    }

    /// <summary>HEAD tenants/{tenantId}/apikeys — key ping: 204 valid, 401 otherwise (no enumeration oracle).</summary>
    [HttpHead("tenants/{tenantId}/apikeys")]
    [AllowAnonymous]
    public async Task<IActionResult> PingApiKey(string tenantId)
    {
        if (!Request.Headers.TryGetValue(AuthConstants.ApiKeyHeaderName, out var apiKey) || string.IsNullOrWhiteSpace(apiKey))
            return Unauthorized();
        var valid = await dataReader.TryValidateApiKeyAsync(tenantId, AuthConstants.Sha256Hex(apiKey.ToString()));
        return valid ? NoContent() : Unauthorized();
    }

    // ── Commands ──────────────────────────────────────────────────────────────

    [HttpGet("schemas")]
    public IActionResult GetSchemas() => Ok(schemaProvider.GetAvailableSchemas());

    /// <summary>
    /// POST/PUT api/synion — the command lane for the web UI: a CloudEvent of the catalogue that a tenant may send (tenant
    /// scope), plus the one account command the UI's own server sends for the person (onboard-individual); every other
    /// command is refused here as the BEST door refuses it (PersonsDoor, Synion.Docs#73). The caller is a signed-in person (their
    /// session: an account key cannot authenticate here, the route carries no tenant), and the payload tenant must be theirs.
    /// What passes is routed by its schema, as on BEST: the type and the source are the schema's own, never the caller's.
    /// </summary>
    [HttpPost, HttpPut]
    public async Task<IActionResult> Run([FromBody][Required] CloudEventRequest ce, [FromServices] WrongCodes wrongCodes, [FromServices] Api.Auth.IHankoPeople people)
    {
        // A share link is read-only by construction; its scheme is never forwarded to here, and this says so anyway.
        if (User.HasClaim("AuthType", GuestTokenAuthenticationHandler.AuthType))
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "A share link is read-only: it can send no command." });
        var caller = User.FindFirst("TenantId")?.Value ?? User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub");
        var payloadTenant = CloudEventTenant.Extract((object?)ce.Data);
        if (!string.IsNullOrWhiteSpace(payloadTenant) && !string.IsNullOrWhiteSpace(caller)
            && !string.Equals(payloadTenant, caller, StringComparison.Ordinal))
        {
            // A shared workspace the person is a member of (Synion.Docs#94): their Member document, read now.
            var (read, role) = await WorkspaceAccess.RoleAsync(dataReader, caller, payloadTenant);
            if (!read) return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "The workspace's members could not be read; try again." });
            if (role is null) return StatusCode(StatusCodes.Status403Forbidden, new { error = "Command tenant does not match the authenticated user." });
            WorkspaceAccess.Grant(User, payloadTenant, role);
        }

        var (schemaName, _) = BestEnvelopeNormalizer.ParseDataSchema(ce.DataSchema?.ToString());
        // The door's scope gate (2026-10-06, Synion.Docs#73): every caller here is a tenant, so it takes what a tenant credential
        // may send on BEST, and the one account command the UI's own server sends for the person (Services/PersonsDoor.cs).
        if (PersonsDoor.Refusal(schemaName, schemaProvider.GetAvailableSchemas()) is { } notHere)
        {
            logger.LogWarning("Command refused on the person's door: {Schema} from {Caller}", schemaName ?? "<none>", caller ?? "<anonymous>");
            return StatusCode(StatusCodes.Status403Forbidden, new { error = notHere });
        }
        // The command handled is the one whose scope was just checked: the type and the source are the schema's (Copilot's review of #52).
        envelopeNormalizer.Normalize(ce);
        // A decision on a registration names the pending registration its code resolves to (Synion.Docs#23): a wrong code counts
        // against the person as a wrong lookup does, and five in fifteen minutes refuse both until the window moves on.
        // Matched as the door and the normalizer match a schema name, case-blind (Copilot review): "Approve-Registration/1.0" is the same command.
        if (RegistrationDecisions.Contains(schemaName ?? string.Empty))
        {
            var person = caller ?? payloadTenant ?? string.Empty;
            if (TooManyWrongCodes(person, wrongCodes) is { } refused) return refused;
            var code = CloudEventTenant.ExtractString((object?)ce.Data, "UserCode");
            if (code is null || !Services.UserCode.IsValid(code)) return WrongCode(person, wrongCodes);
            var (read, pending) = await dataReader.TryGetPendingRegistrationByUserCodeAsync(Services.UserCode.Normalize(code));
            if (!read) return StatusCode(StatusCodes.Status502BadGateway, new { error = "The registration store could not be read; try again." });
            if (pending is null || pending.EffectiveStatus(DateTime.UtcNow) != RegistrationStatus.Pending
                || !string.Equals(pending.Id, CloudEventTenant.ExtractString((object?)ce.Data, "CorrelationId"), StringComparison.OrdinalIgnoreCase))
                return WrongCode(person, wrongCodes);
        }
        var guard = WalkthroughGuard.Check(schemaName, ce);
        if (guard != null)
            return BadRequest(new { error = guard });

        // An account's email is what invitations to a workspace are matched on (Synion.Docs#94): onboarding takes the one Hanko verified
        // for this session, never the one the payload says.
        if (string.Equals(schemaName, "onboard-individual", StringComparison.OrdinalIgnoreCase)
            && Request.Headers.Authorization.ToString() is { } authorization && authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            && (ce.Data switch { JsonObject o => o, string text => JsonNode.Parse(text) as JsonObject, null => null, var other => JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(other)) as JsonObject }) is { } onboarding)
        {
            var (read, email) = await people.PrimaryEmailAsync(authorization["Bearer ".Length..].Trim(), HttpContext.RequestAborted);
            if (!read) return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "Your sign-in's email could not be read; try again." });
            onboarding["Email"] = email ?? string.Empty;
            ce.Data = onboarding;
        }

        // The account the command acts on: the payload's (a workspace the person is in, or their own), else the person's.
        var tenant = payloadTenant ?? caller ?? string.Empty;
        // A shared workspace (Synion.Docs#94): where the command may be sent (x-workspace), and who acted, as on the BEST surface.
        // With no person behind the call (the Development host lets any caller in) there is nobody to judge: the auth policy is the gate.
        var info = schemaProvider.GetAvailableSchemas().FirstOrDefault(s => string.Equals(s.Name, schemaName, StringComparison.OrdinalIgnoreCase));
        if (caller is not null && WorkspaceGate.Refusal(schemaName ?? string.Empty, info?.Workspace, WorkspaceAccess.Standing(User, tenant), caller) is { } notInWorkspace)
            return StatusCode(StatusCodes.Status403Forbidden, new { error = notInWorkspace });
        if (await WorkspaceEdge.EnrichAsync(schemaName, ce, tenant, caller, dataReader, DateTime.UtcNow) is { } workspaceRefusal)
            return BadRequest(new { error = workspaceRefusal });

        // The same edge enrichment as the BEST surface (a publication carries the account's channel; components never read each other).
        var refusal = await CompositionEnricher.EnrichAsync(schemaName, ce, tenant, dataReader, settings, expectations, storedDocuments);
        if (refusal is not null)
        {
            logger.LogInformation("Command refused at the edge ({Schema}): {Reason}", schemaName, refusal);
            return BadRequest(new { error = refusal });
        }

        try
        {
            // A render that follows waits for what this changes: counted before the bus, so the read cannot already hold the event.
            await expectations.ForwardingAsync(schemaName, ce, tenant, dataReader);
            var result = await cloudEventsHandler.Process(ce, sender: CommandSenders.From(User));
            return Accepted(new { id = result });
        }
        catch (InvalidPayloadException ex)
        {
            expectations.Refused(tenant, ce);
            logger.LogInformation("Invalid payload for '{Type}': {Message}", ce.Type, ex.Message);
            return BadRequest(new { error = ex.Message });
        }
        catch
        {
            expectations.Refused(tenant, ce);
            throw;
        }
    }
}
