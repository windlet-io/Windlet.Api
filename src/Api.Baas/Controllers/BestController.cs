using Api.Baas.Auth;
using Api.Baas.Services;
using CloudEventData;
using Contracts;
using Contracts.Model;
using Contracts.Model.Accounting;
using Contracts.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Services;
using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Api.Baas.Controllers;

/// <summary>
/// BEST-compliant endpoint surface for commands, queries and workflows.
/// Route base: /api/best/tenants/{tenantId}
/// Commands:  GET /commands, GET /commands/{schema}/{version}, POST /commands
/// Queries:   GET /queries, GET /queries/{schema}/{version}, GET /queries/{schema}
/// Workflows: GET /workflows, GET /workflows/{id}
///
/// Adding a query: implement it in Services/Queries and register it in Program.cs — this controller
/// never changes. Adding a command: a schema file in Api/Schemas plus an allow-list entry.
/// </summary>
[Authorize(AuthenticationSchemes = "ApiKey,PlatformApiKey,BestToken," + SessionAuthentication.SchemeName + "," + AdminSessionAuthentication.SchemeName + "," + AdminKeyAuthenticationHandler.SchemeName)]
[Route("api/best/tenants/{tenantId}")]
[ApiController]
public class BestController(
    IQueryEndpoint queryEndpoint,
    IPlatformQueryEndpoint platformQueryEndpoint,
    WrongCodes wrongCodes,
    ICloudEventsHandler cloudEventsHandler,
    ISchemaProvider schemaProvider,
    IBestEnvelopeNormalizer envelopeNormalizer,
    AppSettings settings,
    IDataReader dataReader,
    CompositionExpectations expectations,
    IPresence presence,
    ILogger<BestController> logger,
    IStoredDocuments? storedDocuments = null) : ControllerBase
{
    /// <summary>The BEST spec version this host implements — keep aligned with the newest spec/v* tag. 0.9.12: OAuth
    /// errors on the registration endpoints; 0.9.13: the token answer's credential block; 0.9.14: the sign-in guidance,
    /// carried verbatim (Services.Queries.SignInGuidance); 0.9.15: the name a credential is kept under (the credential
    /// block's mcp entry is named after this host); 0.9.16: the tenants root says where a key belongs (TenantsRootController).</summary>
    public const string BestVersion = "0.9.16";

    // The platform is just one more tenant (BEST discovery): requests to /tenants/{PlatformTenantId} are
    // served the platform-owned / cross-tenant query catalogue. That id is reserved and privileged.
    private bool IsPlatformTenant(string tenantId) =>
        string.Equals(tenantId, settings.PlatformTenantId, StringComparison.OrdinalIgnoreCase);

    private IQueryEndpoint QueriesFor(string tenantId) =>
        IsPlatformTenant(tenantId) ? platformQueryEndpoint : queryEndpoint;

    /// <summary>True when the caller presented the trusted platform credential.</summary>
    private bool IsPlatformCaller => User.HasClaim("AuthType", "PlatformApiKey");

    /// <summary>True when the caller is on the admin lane (Synion.Docs#93): an administrator's own session, or their agent's admin key. A person's side, never the platform's.</summary>
    private bool IsAdminCaller => User.HasClaim("AuthType", AdminSessionAuthentication.SchemeName) || User.HasClaim("AuthType", AdminKeyAuthenticationHandler.SchemeName);

    /// <summary>The administrator the lane is open for.</summary>
    private string? AdminId => User.FindFirst("AdminId")?.Value;

    /// <summary>True when the caller is the administrator THEMSELVES (their session), not their agent's key: a decision on an agent is a person's.</summary>
    private bool IsAdminPerson => User.HasClaim("AuthType", AdminSessionAuthentication.SchemeName);

    /// <summary>The lane this caller reads queries as (<see cref="QueryLanes"/>).</summary>
    private string QueryLane => IsPlatformCaller ? QueryLanes.Platform : IsAdminCaller ? QueryLanes.Admin : QueryLanes.Tenant;

    // ── Commands ──────────────────────────────────────────────────────────────
    // Two independent gates, both deny-by-default:
    //   1. BestToolPolicy allow-list (appsettings + IaC ConfigMap) — which commands this HOST exposes.
    //   2. Per-credential scope from the schema's own `x-scope` — which commands a TENANT key may send.
    //      A command is tenant-sendable only when it declares `x-scope: tenant`; anything else
    //      (including a schema nobody classified) requires the platform credential.
    private IEnumerable<SchemaInfo> VisibleCommands()
    {
        // The registration decisions are never on BEST, so never in its catalogue either, whatever the mode (Synion.Docs#23).
        var schemas = schemaProvider.GetAvailableSchemas().Where(s => !BestToolPolicy.NeverOnBest.Contains(s.Name));
        if (settings.BestToolPolicy.Mode == BestToolPolicyMode.Enforce)
            schemas = schemas.Where(s => settings.BestToolPolicy.IsAllowed(s.Name));
        // The admin lane sends what is declared for it (x-scope: admin) and nothing else; a decision on an agent is the
        // administrator's own, so an agent's admin key lists neither approve nor deny (it would approve its own successor).
        if (IsAdminCaller)
            return schemas.Where(s => s.IsAdminScoped && (IsAdminPerson || !AdminDecisions.Contains(s.Name)));
        if (!IsPlatformCaller)
            schemas = schemas.Where(s => !s.IsPlatformOnly);
        // Public-scope commands belong to no tenant: they live on the anonymous public surface only.
        return schemas.Where(s => !s.IsPublic);
    }

    private string Origin => $"{Request.Scheme}://{Request.Host}";

    /// <summary>
    /// The tenant endpoint answering for itself: the manifest advertises it, so it should not be a 404 (2026-09-11).
    /// Reached only with a working key, which makes it the first thing an agent sees after onboarding.
    /// </summary>
    [HttpGet("")]
    public IActionResult Index(string tenantId) => Ok(new
    {
        service = "io.synion.studio",
        tenantId,
        paths = new
        {
            commands = $"{Origin}/api/best/tenants/{tenantId}/commands",
            queries = $"{Origin}/api/best/tenants/{tenantId}/queries",
            workflows = $"{Origin}/api/best/tenants/{tenantId}/workflows",
            events = $"{Origin}/api/best/tenants/{tenantId}/events/stream"
        },
        start = $"{Origin}/api/best/tenants/{tenantId}/workflows/io.synion.workflows.take-stock",
        note = "New here: take-stock reads what this account already has, then produce-a-tutorial makes a video end to end. Every command is asynchronous — a 201 acknowledges, and the outcome is read through a query."
    });

    [HttpGet("commands")]
    public IActionResult GetCommandCatalogue(string tenantId)
    {
        var baseUrl = $"{Request.Scheme}://{Request.Host}";

        // Entries carry the `workflows` cross-link (0.9.4) where the command participates in a
        // published recipe, and the `impact` annotation (0.9.6) where the schema file declares one.
        // A shared workspace (Synion.Docs#94): the route lists what can be sent ON IT — a person's own account does not list a
        // workspace's commands, nor a workspace a person's own (their key, their agents, their invitations).
        var standing = global::Services.WorkspaceAccess.Standing(User, tenantId);
        var person = global::Services.WorkspaceAccess.PersonOf(User);
        var here = IsPlatformCaller || IsAdminCaller
            ? VisibleCommands()
            : VisibleCommands().Where(s => global::Services.WorkspaceGate.Refusal(s.Name, s.Workspace, standing, person) is null);
        var commands = here.SelectMany(s => s.Versions.Select(v =>
        {
            var entry = new Dictionary<string, object?>
            {
                ["schema"] = s.Name,
                ["version"] = v,
                // BEST 0.9.11: the exact envelope type, so no consumer has to guess it from the schema name.
                ["commandType"] = ServedSchema.CommandType(s.Title, s.Name),
                ["dataschema"] = $"{baseUrl}/api/best/tenants/{tenantId}/commands/{s.Name}/{v}",
                ["description"] = s.Description
            };
            if (BestWorkflowCatalogue.WorkflowsByCommand.TryGetValue(s.Name, out var workflows))
                entry["workflows"] = workflows;
            if (s.Impact is { } impact)
                entry["impact"] = impact;
            return entry;
        })).ToArray();

        return Ok(new { commands });
    }

    [HttpGet("commands/{schema}/{version}")]
    public IActionResult GetCommandSchema(string schema, string version)
    {
        // A command this caller may not send is indistinguishable from a missing one.
        if (!VisibleCommands().Any(s => string.Equals(s.Name, schema, StringComparison.OrdinalIgnoreCase)))
            return NotFound(BestError.From("SCHEMA_NOT_FOUND", NearestCommands.Refusal(schema, VisibleCommands().Select(s => s.Name))));

        try
        {
            var schemaPayload = schemaProvider.GetSchema(schema, version);
            return Content(ServedSchema.Command(schemaPayload, schema, BestWorkflowCatalogue.WorkflowsByCommand), "application/schema+json");
        }
        catch (FileNotFoundException)
        {
            return NotFound(BestError.From("SCHEMA_NOT_FOUND", $"Schema '{schema}/{version}' not found."));
        }
    }

    [HttpPost("commands")]
    [EnableRateLimiting("write")]
    public async Task<IActionResult> SendCommand(string tenantId, [FromBody][Required] CloudEventRequest ce)
    {
        // Read-only token scope (BEST 0.9.8): an exchanged token is URL-safe precisely because it can
        // never submit a command. Never widen this.
        if (User.HasClaim("AuthType", "BestToken") || User.HasClaim("AuthType", "GuestToken"))
            return StatusCode(StatusCodes.Status403Forbidden,
                BestError.From("OPERATION_NOT_ALLOWED",
                    "This access token is read-only (queries, catalogues, events). Send commands with the tenant API key in the X-Api-Key header."));

        // Actor-scoping guard: the PAYLOAD's TenantId must equal the route tenant, so a valid per-tenant
        // key cannot act on another tenant's aggregates by smuggling their id inside the body. Exact
        // (Ordinal) comparison — TenantId becomes index and stream keys downstream. The platform
        // credential acts for any tenant and bypasses; the admin lane's commands name no tenant, and what it may send
        // is decided by its own gate below (Synion.Docs#93).
        if (!IsPlatformCaller && !IsAdminCaller)
        {
            var payloadTenant = CloudEventTenant.Extract((object?)ce.Data);
            if (!string.IsNullOrWhiteSpace(payloadTenant) && !string.Equals(payloadTenant, tenantId, StringComparison.Ordinal))
            {
                logger.LogError("BEST command rejected: payload tenant '{PayloadTenant}' does not match route tenant '{RouteTenant}' (type '{Type}')",
                    payloadTenant, tenantId, ce.Type);
                return StatusCode(StatusCodes.Status403Forbidden,
                    BestError.From("FORBIDDEN", "Command tenant does not match the authenticated tenant."));
            }
        }

        // Edge anti-corruption layer: a conformant envelope (absolute catalogue URI in dataschema, caller
        // identity in source) is rewritten to the internal dialect here.
        var normalized = envelopeNormalizer.Normalize(ce);

        if (normalized.SchemaName is { } publicCandidate
            && schemaProvider.GetAvailableSchemas().Any(s => s.IsPublic && string.Equals(s.Name, publicCandidate, StringComparison.OrdinalIgnoreCase)))
        {
            logger.LogError("BEST command rejected — public-scope command '{Schema}' sent on a tenant route (type '{Type}')", publicCandidate, ce.Type);
            return StatusCode(StatusCodes.Status403Forbidden,
                BestError.From("OPERATION_NOT_ALLOWED", $"Command '{publicCandidate}' is only available on the public onboarding surface (/api/best/tenants/public)."));
        }

        var policyResult = CheckToolPolicy(ce, normalized.SchemaName);
        if (policyResult != null)
            return policyResult;
        // The admin lane's decisions are the administrator's own (Synion.Docs#93, slice 3): who decided is their credential, the code is checked.
        var adminEdge = await AdminLaneEdgeAsync(normalized.SchemaName, ce);
        if (adminEdge is not null)
            return adminEdge;

        // A shared workspace (Synion.Docs#94): where the command may be sent (x-workspace), and who acted, from the credential.
        var workspaceDoor = await WorkspaceDoorAsync(normalized.SchemaName, ce, tenantId);
        if (workspaceDoor is not null)
            return workspaceDoor;

        // Edge policy a static schema cannot express (the brief gate on a recording).
        var guard = WalkthroughGuard.Check(normalized.SchemaName, ce);
        if (guard != null)
        {
            logger.LogInformation("BEST command rejected by the edge guard: {Reason}", guard);
            return BadRequest(BestError.From("INVALID_PAYLOAD", guard));
        }

        // Edge enrichment: a render carries the project's CURRENT composition (components never read each other).
        var refusal = await CompositionEnricher.EnrichAsync(normalized.SchemaName, ce, tenantId, dataReader, settings, expectations, storedDocuments);
        if (refusal is not null)
        {
            logger.LogInformation("BEST command refused at the edge ({Schema}): {Reason}", normalized.SchemaName, refusal.Length > 300 ? refusal[..300] : refusal);
            return BadRequest(BestError.From("INVALID_PAYLOAD", refusal));
        }

        // Exceptions from Process (validation, cap limit, …) are mapped to the BEST error envelope by
        // BestExceptionFilter — no per-action catch needed.
        // A render that follows waits for what this changes: counted before the bus, so the read cannot already hold the event.
        await expectations.ForwardingAsync(normalized.SchemaName, ce, tenantId, dataReader);
        var sender = CommandSenders.From(User, Request.Headers[CommandSender.OnBehalfOfHeader].ToString());
        string result;
        try { result = await cloudEventsHandler.Process(ce, sender: sender); }
        // Refused on its way (its schema, the bus): the board it would have made is not one of the day's (Sudio.Docs#47).
        catch { expectations.Refused(tenantId, ce); throw; }
        // An agent is present on what its command touches (Synion.Docs#99): the credential's own agent only, never a process
        // manager's step sent on its behalf, which would keep it present for as long as the flow runs.
        if (CommandSenders.From(User) is { Kind: CommandSender.Agent } caller && !IsPlatformTenant(tenantId))
            presence.Agent(tenantId, caller.Id, CloudEventTenant.ExtractString((object?)ce.Data, "ProjectId", "projectId"), CloudEventTenant.ExtractString((object?)ce.Data, "ProductionId", "productionId"));

        // BEST 0.9.2: the 201 echoes the effective correlation identifier — the payload CorrelationId,
        // which is the value events carry and ?correlationId= filters by.
        var correlationId = CloudEventTenant.ExtractString((object?)ce.Data, "CorrelationId", "correlationId") ?? result;
        return StatusCode(StatusCodes.Status201Created, new { id = result, correlationId });
    }

    /// <summary>
    /// Applies both command gates: the host allow-list and the per-credential scope. Returns null when
    /// the command may proceed.
    /// </summary>
    private IActionResult? CheckToolPolicy(CloudEventRequest ce, string? schemaName)
    {
        var dataSchema = ce.DataSchema?.ToString();
        var allowedOnHost = schemaName != null && settings.BestToolPolicy.IsAllowed(schemaName);

        // Per-credential scope — NOT subject to LogOnly: the mode exists to roll out list changes without
        // breaking callers, whereas letting a tenant key send a platform command is the thing this gate
        // prevents. An unknown schema is platform-only by the same fail-closed rule the catalogue uses.
        if (schemaName != null && !IsPlatformCaller)
        {
            var info = schemaProvider.GetAvailableSchemas()
                .FirstOrDefault(s => string.Equals(s.Name, schemaName, StringComparison.OrdinalIgnoreCase));
            if (info is { IsPublic: true })
            {
                logger.LogError("BEST command rejected — public-scope command '{Schema}' sent on a tenant route (type '{Type}')", schemaName, ce.Type);
                return StatusCode(StatusCodes.Status403Forbidden,
                    BestError.From("OPERATION_NOT_ALLOWED", $"Command '{schemaName}' is only available on the public onboarding surface (/api/best/tenants/public)."));
            }
            if (IsAdminCaller)
            {
                // The admin lane: only what is declared for an administrator (x-scope: admin); an account's command or the platform's is not theirs.
                if (info is null || !info.IsAdminScoped)
                {
                    logger.LogError("BEST command rejected — '{Schema}' is not on the admin lane (type '{Type}')", schemaName, ce.Type);
                    return StatusCode(StatusCodes.Status403Forbidden,
                        BestError.From("OPERATION_NOT_ALLOWED", $"Command '{schemaName}' is not sent on the admin lane: an administrator answers a support request, approves or refuses their own agent and ends their key; read GET /commands for what the lane offers."));
                }
            }
            else if (info is null || info.IsPlatformOnly)
            {
                // No such command for this caller (2026-10-16, Sudio.Docs#119): one that does not exist and one only the platform sends
                // answer alike, as GET /commands/{schema} does, so a tenant key cannot tell them apart; the nearest it may send are named.
                if (info is not null) logger.LogError("BEST command rejected — platform-scope command '{Schema}' sent with a tenant credential (type '{Type}')", schemaName, ce.Type);
                else logger.LogInformation("BEST command refused — no command '{Schema}' (type '{Type}')", schemaName, ce.Type);
                return NotFound(BestError.From("SCHEMA_NOT_FOUND", NearestCommands.Refusal(schemaName, VisibleCommands().Select(s => s.Name))));
            }
        }

        if (allowedOnHost)
            return null;

        // The registration decisions are refused here even while the list only logs (Synion.Docs#23): an agent would approve itself.
        if (schemaName != null && BestToolPolicy.NeverOnBest.Contains(schemaName))
        {
            logger.LogError("BEST command rejected: '{Schema}' is never sent on BEST (type '{Type}')", schemaName, ce.Type);
            return StatusCode(StatusCodes.Status403Forbidden, BestError.From("OPERATION_NOT_ALLOWED",
                $"Command '{schemaName}' is not sent here: the person approves or denies a registration on the site, and the agent takes its key from the token endpoint."));
        }

        if (settings.BestToolPolicy.Mode == BestToolPolicyMode.LogOnly)
        {
            logger.LogInformation("BEST LogOnly: command '{Type}' (dataschema '{DataSchema}') would be rejected (OPERATION_NOT_ALLOWED)", ce.Type, dataSchema ?? "<none>");
            return null;
        }

        logger.LogError("BEST command rejected by tool policy: '{Type}' (dataschema '{DataSchema}')", ce.Type, dataSchema ?? "<none>");
        return StatusCode(StatusCodes.Status403Forbidden,
            BestError.From("OPERATION_NOT_ALLOWED",
                schemaName == null
                    ? "Command has no dataschema; a dataschema from the command catalogue is required"
                    : $"Command '{schemaName}' is not allowed"));
    }

    // ── Workflows (io.best.agents.workflows) ──────────────────────────────────

    /// <summary>The host's allow-list as a predicate (null = everything, when the policy only logs).</summary>
    private Func<string, bool>? CommandAllowed => settings.BestToolPolicy.Exposes;

    /// <summary>Workflow index: id, name, description per published recipe — never the steps.</summary>
    [HttpGet("workflows")]
    public IActionResult GetWorkflows(string tenantId) =>
        Ok(new { workflows = BestWorkflowCatalogue.BuildIndex(WorkflowSurface.Tenant, CommandAllowed) });

    /// <summary>One full recipe with its ordered steps; 404 for an unknown id.</summary>
    [HttpGet("workflows/{id}")]
    public IActionResult GetWorkflow(string tenantId, string id)
    {
        var baseUrl = $"{Request.Scheme}://{Request.Host}/api/best/tenants/{tenantId}";
        var recipe = BestWorkflowCatalogue.BuildRecipe(id, baseUrl, WorkflowSurface.Tenant, CommandAllowed);
        if (recipe is not null) return Ok(recipe);
        // A recipe step that is a QUERY read as a workflow (2026-10-15, seen on gpt-5-mini: "io.synion.workflows.tutorial-wizard"): the
        // refusal says what it is and where to read it, so the next call is the right one.
        var name = id.Split('.').Last();
        var query = QueriesFor(tenantId).GetCatalogue(tenantId, $"{baseUrl}/queries", QueryLane).FirstOrDefault(q => string.Equals(q.Schema, name, StringComparison.OrdinalIgnoreCase));
        return NotFound(BestError.From("WORKFLOW_NOT_FOUND", query is not null
            ? $"No workflow '{id}': {query.Schema} is a QUERY. Read it with GET {baseUrl}/queries/{query.Schema} (its parameters at {query.DataSchema})."
            : $"No workflow '{id}'. GET /workflows lists the published ids."));
    }

    // ── The admin lane's decisions (Synion.Docs#93, slice 3) ────────────────────
    private static readonly HashSet<string> AdminDecisions = new(["approve-admin-registration", "deny-admin-registration"], StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// approve-admin-registration and deny-admin-registration name the pending request by its id AND the code the agent
    /// showed the administrator: a decision on a request whose code the deciding person was not shown is a wrong code,
    /// counted against them as the activation page counts one (five in fifteen minutes refuse the person for the window).
    /// On the admin lane the decider is the credential: AdminId and AdminEmail are overwritten from it, never taken from
    /// the payload; revoke-admin-key is the administrator's OWN key. The platform credential acts for anybody, as given.
    /// </summary>
    private async Task<IActionResult?> AdminLaneEdgeAsync(string? schemaName, CloudEventRequest ce)
    {
        if (schemaName is null) return null;
        var decision = AdminDecisions.Contains(schemaName);
        var revoke = string.Equals(schemaName, "revoke-admin-key", StringComparison.OrdinalIgnoreCase);
        var answer = string.Equals(schemaName, "submit-support-reply", StringComparison.OrdinalIgnoreCase);
        if (!decision && !revoke && !answer) return null;
        var data = Payload(ce);
        if (data is null) return BadRequest(BestError.From("INVALID_PAYLOAD", "The command carries no data."));
        if (IsAdminCaller)
        {
            if (AdminId is not { Length: > 0 } admin)
                return StatusCode(StatusCodes.Status403Forbidden, BestError.From("FORBIDDEN", "This credential names no administrator."));
            if (answer)
            {
                // An answer is the administrator's own, with their session or their agent's key: the record names them.
                data["AuthorId"] = admin;
                data["AuthorEmail"] = User.FindFirst("AdminEmail")?.Value;
            }
            else
            {
                data["AdminId"] = admin;
                if (string.Equals(schemaName, "approve-admin-registration", StringComparison.OrdinalIgnoreCase))
                    data["AdminEmail"] = User.FindFirst("AdminEmail")?.Value;
                if (revoke) data["CorrelationId"] = admin;
            }
            ce.Data = data;
        }
        if (!decision) return null;
        // An agent does not approve an agent: a key that could approve its own next registration would outlive its revocation.
        if (IsAdminCaller && !IsAdminPerson)
            return StatusCode(StatusCodes.Status403Forbidden,
                BestError.From("OPERATION_NOT_ALLOWED", "An agent does not approve or refuse an agent: the administrator decides on the admin site, signed in as themselves."));
        var person = AdminId ?? "platform";
        if (wrongCodes.Wait(person) is { } wait)
        {
            logger.LogWarning("Admin decision refused for {Person}: {Limit} wrong codes in {Minutes} minutes", person, WrongCodes.Limit, wrongCodes.Window.TotalMinutes);
            Response.Headers.RetryAfter = ((int)Math.Ceiling(wait.TotalSeconds)).ToString();
            return StatusCode(StatusCodes.Status429TooManyRequests,
                BestError.From("RATE_LIMITED", $"Too many wrong codes: {WrongCodes.Limit} in {wrongCodes.Window.TotalMinutes:0} minutes. Wait up to {wrongCodes.Window.TotalMinutes:0} minutes, then try again."));
        }
        var code = CloudEventTenant.ExtractString((object?)ce.Data, "UserCode");
        var registrationId = CloudEventTenant.ExtractString((object?)ce.Data, "CorrelationId");
        // What the schema promises: a missing or malformed field is a 400 that names it. Only a well-formed code that is not
        // the request's counts as a wrong one.
        if (string.IsNullOrWhiteSpace(registrationId))
            return BadRequest(BestError.From("INVALID_PAYLOAD", "CorrelationId is required: the registration id, from list-admin-registrations."));
        if (string.IsNullOrWhiteSpace(code))
            return BadRequest(BestError.From("INVALID_PAYLOAD", "UserCode is required: the code the agent showed the administrator, XXXX-XXXX."));
        if (!global::Services.UserCode.IsValid(code))
            return BadRequest(BestError.From("INVALID_PAYLOAD", "UserCode is not a code: eight symbols of CDFGHJKMNPQRTVWXY34679, as XXXX-XXXX."));
        var (read, pending) = await dataReader.TryGetAdminRegistrationAsync(registrationId);
        if (!read) return StatusCode(StatusCodes.Status503ServiceUnavailable, BestError.From("DATA_ERROR", "The registration store could not be read; try again."));
        if (pending is null || pending.EffectiveStatus(DateTime.UtcNow) != RegistrationStatus.Pending
            || !string.Equals(global::Services.UserCode.Normalize(pending.UserCode), global::Services.UserCode.Normalize(code), StringComparison.Ordinal))
            return WrongAdminCode(person);
        return null;
    }

    private IActionResult WrongAdminCode(string person)
    {
        var misses = wrongCodes.Miss(person);
        logger.LogWarning("Wrong admin activation code from {Person}: {Misses} of {Limit} in {Minutes} minutes", person, misses, WrongCodes.Limit, wrongCodes.Window.TotalMinutes);
        return NotFound(BestError.From("NOT_FOUND", "No pending admin registration for that code. It may have expired - ask the agent to start again - or the code is not the one it showed you."));
    }

    /// <summary>The payload as a JSON object, whatever the host deserialised it as.</summary>
    /// <summary>
    /// The workspace door (2026-10-14, Synion.Docs#94): a command's <c>x-workspace</c> says where it may be sent — the caller's own
    /// account, a workspace they are in, or the workspace's owner only — and the workspace commands carry who acted, written here
    /// from the credential. The platform credential acts for anybody: it is neither gated nor named, only its missing ids are minted.
    /// </summary>
    private async Task<IActionResult?> WorkspaceDoorAsync(string? schemaName, CloudEventRequest ce, string tenantId)
    {
        if (schemaName is null || IsAdminCaller) return null;
        string? person = null;
        if (!IsPlatformCaller)
        {
            var info = schemaProvider.GetAvailableSchemas().FirstOrDefault(s => string.Equals(s.Name, schemaName, StringComparison.OrdinalIgnoreCase));
            person = global::Services.WorkspaceAccess.PersonOf(User);
            if (global::Services.WorkspaceGate.Refusal(schemaName, info?.Workspace, global::Services.WorkspaceAccess.Standing(User, tenantId), person) is { } notHere)
            {
                logger.LogInformation("BEST command refused by the workspace door: {Schema}", schemaName);
                return StatusCode(StatusCodes.Status403Forbidden, BestError.From("OPERATION_NOT_ALLOWED", notHere));
            }
        }
        if (await global::Services.WorkspaceEdge.EnrichAsync(schemaName, ce, tenantId, person, dataReader, DateTime.UtcNow) is { } refusal)
        {
            logger.LogInformation("BEST command refused at the workspace edge: {Schema}", schemaName);
            return BadRequest(BestError.From("INVALID_PAYLOAD", refusal));
        }
        return null;
    }

    private static JsonObject? Payload(CloudEventRequest ce) => ce.Data switch
    {
        JsonObject o => o,
        string s => JsonNode.Parse(s) as JsonObject,
        null => null,
        _ => JsonNode.Parse(JsonSerializer.Serialize(ce.Data)) as JsonObject
    };

    // ── Queries ───────────────────────────────────────────────────────────────

    [HttpGet("queries")]
    public IActionResult GetQueryCatalogue(string tenantId)
    {
        var baseUrl = $"{Request.Scheme}://{Request.Host}/api/best/tenants/{tenantId}/queries";
        var queries = QueriesFor(tenantId).GetCatalogue(tenantId, baseUrl, QueryLane)
            .Select(e => BestWorkflowCatalogue.WorkflowsByQuery.TryGetValue(e.Schema, out var workflows)
                ? new { schema = e.Schema, version = e.Version, description = e.Description, dataschema = e.DataSchema, workflows }
                : (object)e)
            .ToArray();
        return Ok(new { queries });
    }

    [HttpGet("queries/{schema}/{version}")]
    public IActionResult GetQuerySchema(string tenantId, string schema, string version)
    {
        var json = QueriesFor(tenantId).GetSchema(schema, version, QueryLane);
        if (json is null)
            return NotFound(BestError.From("SCHEMA_NOT_FOUND", $"No query schema found for '{schema}/{version}'"));
        return Content(ServedSchema.Query(json, schema, BestWorkflowCatalogue.WorkflowsByQuery), "application/schema+json");
    }

    [HttpGet("queries/{schema}")]
    public async Task<IActionResult> ExecuteQuery(string tenantId, string schema)
    {
        var parameters = Request.Query.ToDictionary(kv => kv.Key, kv => (string?)kv.Value.ToString(), StringComparer.OrdinalIgnoreCase);

        // The authenticated tenant travels as the ExecuteAsync argument, never as a caller-supplied
        // parameter — a query can never be pointed at another tenant's data.
        parameters.Remove("tenantId");
        parameters.Remove("tenant");
        // Who is asking is the credential's, never a parameter (Synion.Docs#99: list-presence marks the caller's own).
        parameters.Remove(QueryEndpoint.CallerParameter);
        if (QueryLane == QueryLanes.Tenant && WorkspaceAccess.PersonOf(User) is { Length: > 0 } caller) parameters[QueryEndpoint.CallerParameter] = caller;

        var result = await QueriesFor(tenantId).ExecuteAsync(tenantId, schema, parameters, QueryLane);
        if (result.IsNotFound) return NotFound(BestError.From(result.ErrorCode!, result.ErrorMessage!));
        if (result.IsError) return BadRequest(BestError.From(result.ErrorCode!, result.ErrorMessage!));
        // An agent is present on what its reads touch (Synion.Docs#99): a read that was answered, never one refused or of nothing.
        if (!IsPlatformTenant(tenantId) && CommandSenders.From(User) is { Kind: CommandSender.Agent } agent)
            presence.Agent(tenantId, agent.Id, parameters.GetValueOrDefault("projectId"), parameters.GetValueOrDefault("productionId"));
        return Ok(result.Data);
    }
}
